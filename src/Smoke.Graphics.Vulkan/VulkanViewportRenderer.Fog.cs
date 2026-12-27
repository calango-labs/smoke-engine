using Smoke.Graphics.Abstractions;
using Silk.NET.Vulkan;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer : IVolumetricFogRenderer
{
    private VulkanVolumetricFogPass _fogPass = null!;

    partial void InitializeFog() => _fogPass = new VulkanVolumetricFogPass(this, MaxFramesInFlight);
    partial void RecordFogVolume() => _fogPass.RecordVolume(_commandBuffer);
    partial void RecordFogComposite() => _fogPass.RecordComposite(_commandBuffer);
    partial void DestroyFogPipelines() => _fogPass.DestroyPipelines();
    partial void DestroyFog() => _fogPass.DestroyAll();

    /// <inheritdoc/>
    public VolumetricFogSettings? VolumetricFog
    {
        get;
        set
        {
            value?.Validate();
            field = value;
        }
    }

    partial void SetFogSceneBuffers()
    {
        var scene = new DescriptorBufferInfo[MaxFramesInFlight];
        var lights = new DescriptorBufferInfo[MaxFramesInFlight];
        for (var slot = 0; slot < MaxFramesInFlight; slot++)
        {
            scene[slot] = _sceneUniformRing.GetBufferInfo(slot);
            lights[slot] = new DescriptorBufferInfo
            {
                Buffer = _localLightSsboRing.GetBuffer(slot).Handle,
                Offset = 0,
                Range = (ulong)sizeof(LocalLightSsbo)
            };
        }
        _fogPass.SetSceneBuffers(scene, lights);
    }

    partial void PrepareVolumetricFog(int slot, Vector3 eye, Vector3 worldEye, float modelScale, Vector4 projection, ref bool active)
    {
        if (VolumetricFog is not { } settings || _loadingFrame)
        {
            _fogPass.ResetHistory();
            return;
        }
        // The same basis viewport.vert builds.
        var forward = Vector3.Normalize(-eye);
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var up = Vector3.Cross(right, forward);
        var camera = new VulkanAtmosphereCamera(
            worldEye, new Vector4(right, projection.X), new Vector4(up, projection.Y), forward);
        var cloudShadow = new DescriptorImageInfo(_iblResources.BrdfLutSampler, _defaultTextures.WhiteLinearView, ImageLayout.ShaderReadOnlyOptimal);
        GetCloudShadowDescriptor(ref cloudShadow);
        var inputs = new VulkanVolumetricFogPass.Inputs(
            _shadowMap.ArrayView, cloudShadow.ImageView, cloudShadow.Sampler, cloudShadow.ImageLayout, _sceneDepthSampledView, _localShadowAtlas.View);
        _fogPass.Prepare(slot, in settings, in camera, eye, modelScale, projection, in inputs, _hdrFormat, _msaaSamples);
        active = true;
    }
}
