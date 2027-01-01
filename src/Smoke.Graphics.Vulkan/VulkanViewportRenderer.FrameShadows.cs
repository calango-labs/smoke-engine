using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    /// <summary>How many shadow casters one frame submits. The selected indices stay in the renderer's reused buffers.</summary>
    private struct FrameShadowCasters
    {
        public int Primary;
        public int Packed;
        public int Skinned;
        public int LocalSkinned;
    }

    private void WriteAtmosphereUniforms(in ViewportAtmosphere atmo, in SceneConstants sceneConstants, Vector3 worldEye,
        ref ViewportRainCloud rainCloud, ref SceneUniforms uniforms)
    {
        uniforms.FogColor = new Vector4(atmo.HorizonColor, atmo.SunGlowIntensity);
        // w: 0 without an atmosphere, otherwise 1 plus the aerial haze.
        uniforms.FogDistances = new Vector4(atmo.FogStart, atmo.FogEnd, 1f / sceneConstants.ModelScale, 1f + AerialHaze);
        uniforms.LightColor.W = atmo.ToneMappingEnabled ? atmo.Exposure : 0f;
        var heightFogBaseScene = (atmo.HeightFogBase - sceneConstants.ModelCenter.Y) * sceneConstants.ModelScale;
        uniforms.SkyAmbient = new Vector4(atmo.SkyAmbientColor, atmo.HasHemisphereAmbient ? 1f : 0f);
        uniforms.GroundAmbient = new Vector4(atmo.GroundAmbientColor, heightFogBaseScene);
        uniforms.AtmosphereParams = new Vector4(atmo.HeightFogDensity, atmo.MicroBumpStrength,
            atmo.VignetteIntensity, atmo.DangerPulse);
        uniforms.CloudShadow = new Vector4(Math.Clamp(CloudShadowStrength, 0f, 1f), CloudShadowDrift.X, CloudShadowDrift.Y,
            atmo.CloudCoverage);
        // The sky reads a set cloud shadow map as the sign that the volumetric layer draws the clouds: it then leaves out its
        // painted clouds, and the rain falls from the floor of the layer.
        var rainCellBase = _rainCellCloudBaseAltitude;
        FillCloudShadowUniforms(worldEye, ref uniforms.CloudShadowMap, ref rainCloud, ref rainCellBase);
        if (rainCloud is { IsActive: true } rain)
        {
            uniforms.RainRegion = new Vector4(rain.Center.X, rain.Center.Y, rain.Radii.X, rain.Radii.Y);
            uniforms.RainWeather = new Vector4(rain.Intensity, rain.BaseAltitude, rain.HazeLuminance, TerrainReliefMeters);
        }
        if (_rainCellCount > 0)
        {
            uniforms.RainCellMeta = new Vector4(
                _rainCellCount,
                rainCellBase - worldEye.Y,
                _rainCellHazeLuminance,
                rainCellBase);
            for (var c = 0; c < _rainCellCount; c++)
                uniforms.RainCells[c] = _rainCells[c];
        }
        if (SkyIrradianceEnabled && atmo.HasHemisphereAmbient)
        {
            Span<Vector3> sky = stackalloc Vector3[SkyIrradiance.CoefficientCount];
            var skyLight = Light;
            SkyIrradiance.Compute(atmo, in skyLight, sky);
            for (var k = 0; k < SkyIrradiance.CoefficientCount; k++)
                uniforms.SkySh[k] = new Vector4(sky[k], 0f);
        }
    }

    /// <summary>Selects the casters of every cascade to redraw and of every local shadow light.</summary>
    private FrameShadowCasters SelectFrameShadowCasters(ReadOnlySpan<ViewportMeshInstance> instances, int primaryCandidateCount,
        int activeCascades, int localShadowCount)
    {
        var instancingEnabled = GpuInstancingEnabled;
        var instanced = instancingEnabled && _meshInstances is not null;
        var casters = default(FrameShadowCasters);
        if (activeCascades != 0 || localShadowCount != 0)
        {
            var dirtyMask = _activeShadowDirtyMask;
            var primaryCandidates = _primaryShadowCandidates.AsSpan(0, primaryCandidateCount);
            if (activeCascades != 0)
            {
                for (var cascade = 0; cascade < activeCascades; cascade++)
                {
                    if ((dirtyMask & (1u << cascade)) == 0u)
                    {
                        _primaryCasterCounts[cascade] = 0;
                        continue;
                    }
                    var count = SelectShadowCasters(instances, in _meshBounds, _meshInstances is null ? null : _lightVolumes[cascade],
                        primaryCandidates, GetPrimaryCascadeCasters(cascade), _primaryInstanceBounds);
                    _primaryCasterCounts[cascade] = count;
                    casters.Primary += count;
                    if (instanced)
                        casters.Packed += count;
                }
            }
            for (var cascade = activeCascades; cascade < MaxShadowCascades; cascade++)
                _primaryCasterCounts[cascade] = 0;

            if (localShadowCount != 0)
            {
                EnsurePrimaryLocalShadowCasterCapacity(instances.Length);
                for (var slot = 0; slot < localShadowCount; slot++)
                {
                    var count = SelectShadowCasters(instances, in _meshBounds, _meshInstances is null ? null : _localLightVolumes[slot],
                        primaryCandidates, GetPrimaryLocalCascadeCasters(slot), _primaryInstanceBounds);
                    _localShadowCasterCounts[slot] = count;
                    casters.Primary += count;
                    if (instanced)
                        casters.Packed += count;
                }
            }
            for (var slot = localShadowCount; slot < LocalShadowAtlasLayout.MaxShadowLights; slot++)
                _localShadowCasterCounts[slot] = 0;

            var batchCasters = 0;
            foreach (var batch in _meshBatches.Values)
            {
                var batchRadius = (batch.Bounds.Max - batch.Bounds.Min).Length() * 0.5f;
                var batchTotal = 0;
                var casterCandidates = batch.ShadowCandidates.AsSpan(0, batch.ShadowCandidateCount);
                for (var cascade = 0; cascade < activeCascades; cascade++)
                {
                    if ((dirtyMask & (1u << cascade)) == 0u || (cascade > 0 && batchRadius < 0.75f))
                    {
                        batch.CasterCounts[cascade] = 0;
                        continue;
                    }
                    ref readonly var volume = ref _lightVolumes[cascade];
                    if (batch.SelectionReuse.TryReuseCasters(cascade, in volume, out var count))
                    {
                        _reusedBatchSelections++;
                    }
                    else
                    {
                        count = SelectShadowCasters(batch.Instances, in batch.Bounds, volume,
                            casterCandidates, batch.GetCascadeCasters(cascade), batch.TransformedBounds, batch.SimdBounds);
                        batch.SelectionReuse.StoreCasters(cascade, in volume, count);
                    }
                    batch.CasterCounts[cascade] = count;
                    batchTotal += count;
                }
                for (var cascade = activeCascades; cascade < MaxShadowCascades; cascade++)
                    batch.CasterCounts[cascade] = 0;
                batch.CasterCount = batchTotal;
                batchCasters += batchTotal;

                var batchLocalTotal = 0;
                for (var slot = 0; slot < localShadowCount; slot++)
                {
                    var count = SelectShadowCasters(batch.Instances, in batch.Bounds, _localLightVolumes[slot],
                        casterCandidates, batch.GetLocalCascadeCasters(slot), batch.TransformedBounds, batch.SimdBounds);
                    batch.LocalShadowCasterCounts[slot] = count;
                    batchLocalTotal += count;
                }
                for (var slot = localShadowCount; slot < LocalShadowAtlasLayout.MaxShadowLights; slot++)
                    batch.LocalShadowCasterCounts[slot] = 0;
                batch.LocalCasterCount = batchLocalTotal;
                batchCasters += batchLocalTotal;
            }
            if (instancingEnabled)
                casters.Packed += batchCasters;
            casters.Skinned = activeCascades != 0 ? SelectSkinnedCasters(_lightVolumes.AsSpan(0, activeCascades), dirtyMask) : 0;
            casters.LocalSkinned = localShadowCount != 0 ? SelectSkinnedLocalCasters(_localLightVolumes.AsSpan(0, localShadowCount)) : 0;
        }
        else
        {
            _primaryCasterCounts.AsSpan().Clear();
            _localShadowCasterCounts.AsSpan().Clear();
            foreach (var batch in _meshBatches.Values)
            {
                batch.CasterCount = 0;
                batch.CasterCounts.AsSpan().Clear();
                batch.LocalCasterCount = 0;
                batch.LocalShadowCasterCounts.AsSpan().Clear();
            }
            ClearSkinnedCasters();
        }
        return casters;
    }
}
