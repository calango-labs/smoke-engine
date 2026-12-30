using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using System.Numerics;
using System.Runtime.InteropServices;
using Xunit;
using static Smoke.Graphics.Vulkan.VulkanViewportRenderer;

namespace Smoke.Platform.Tests;

public sealed class RenderSettingsTests
{
    [Theory]
    [InlineData("viewport.simple.frag.spv", false)]
    [InlineData("viewport.frag.spv", true)]
    public void OnlyFullSceneShaderBindsLightProbeVolume(string resource, bool expected)
    {
        using var stream = typeof(VulkanViewportRenderer).Assembly.GetManifestResourceStream(
            $"Smoke.Graphics.Vulkan.Shaders.{resource}");
        Assert.NotNull(stream);
        using var reader = new BinaryReader(stream);
        Assert.Equal(0x07230203u, reader.ReadUInt32());
        stream.Position = 5 * sizeof(uint); // Skip the SPIR-V header.
        var sceneSet = new HashSet<uint>();
        var probeBinding = new HashSet<uint>();
        while (stream.Position < stream.Length)
        {
            var start = stream.Position;
            var instruction = reader.ReadUInt32();
            var words = instruction >> 16;
            Assert.True(words > 0 && start + words * sizeof(uint) <= stream.Length);
            if ((instruction & 0xffff) == 71 && words == 4) // OpDecorate
            {
                var target = reader.ReadUInt32();
                var decoration = reader.ReadUInt32();
                var value = reader.ReadUInt32();
                if (decoration == 34 && value == 1) // DescriptorSet
                    sceneSet.Add(target);
                if (decoration == 33 && value == 15) // Binding
                    probeBinding.Add(target);
            }
            stream.Position = start + words * sizeof(uint);
        }

        Assert.Equal(expected, sceneSet.Overlaps(probeBinding));
    }

    [Fact]
    public void OpaqueVariantKeepsPbrTexturesAndFallsBackForSpecialMaterials()
    {
        var pbr = new MeshMaterial("metal", 1, 1, 1, 1, 1, 0.6f)
        {
            BaseColorTextureIndex = 0, NormalTextureIndex = 1, EmissiveTextureIndex = 2, OcclusionTextureIndex = 3
        };
        MeshPrimitive[] primitives = [new(0, 3, 0), new(3, 3, 1)];
        OpaqueShader Classify(MeshMaterial other) => ClassifyOpaqueShader([], primitives, [pbr, other]);

        Assert.Equal(OpaqueShader.Lean, Classify(pbr));
        Assert.Equal(OpaqueShader.Lean, Classify(pbr with { AlphaMode = MaterialAlphaMode.Blend }));
        Assert.Equal(OpaqueShader.LeanWithoutSSR, Classify(pbr with { MetallicRoughnessTextureIndex = 4 }));
        Assert.Equal(OpaqueShader.LeanWithoutSSR, Classify(pbr with { Roughness = 0.2f }));
        Assert.Equal(OpaqueShader.Full, Classify(pbr with { AlphaMode = MaterialAlphaMode.Mask }));
        Assert.Equal(OpaqueShader.Full, Classify(pbr with { ShaderPreset = MaterialShaderPreset.Water }));
        Assert.Equal(OpaqueShader.Full, Classify(pbr with { FoliageCard = true }));
        Assert.Equal(OpaqueShader.Full, Classify(pbr with { TerrainSplat = true }));
        Assert.Equal(OpaqueShader.Full, Classify(pbr with { ClearcoatStrength = 1 }));
        Assert.Equal(OpaqueShader.Full, Classify(pbr with { AnisotropyStrength = -1 }));
        Assert.Equal(OpaqueShader.Full, Classify(pbr with { SubsurfaceStrength = 1 }));
        Assert.Equal(OpaqueShader.Full, ClassifyOpaqueShader(
            [new MeshVertex(0, 0, 0, 1, 1, 1, tw: -4)], primitives, [pbr, pbr]));
    }

    [Fact]
    public void SceneFeaturesSelectMinimumOpaqueShader()
    {
        Assert.Equal(OpaqueShader.Full, MinimumOpaqueShader(0, 0, 0, false, lightProbes: true));
        Assert.Equal(OpaqueShader.LeanWithoutSSR, MinimumOpaqueShader(0, 0, 0, false, false));
        Assert.Equal(OpaqueShader.Lean, MinimumOpaqueShader(0, 0, 0, true, false));
        Assert.Equal(OpaqueShader.Full, MinimumOpaqueShader(0.5f, 0, 0, false, false));
        Assert.Equal(OpaqueShader.Full, MinimumOpaqueShader(0, 1, 0, false, false));
        Assert.Equal(OpaqueShader.Full, MinimumOpaqueShader(0, 0, 0.2f, false, false));
    }

    [Fact]
    public void OpaqueSceneSnapshotRequiresVisibleWaterWhenOnlySwellRefractionIsEnabled()
    {
        Assert.False(NeedsOpaqueSceneSnapshot(swellRefraction: true, visibleWater: false, false, false, false, false));
        Assert.True(NeedsOpaqueSceneSnapshot(swellRefraction: true, visibleWater: true, false, false, false, false));
        Assert.False(NeedsOpaqueSceneSnapshot(swellRefraction: false, visibleWater: true, false, false, false, false));
        Assert.True(NeedsOpaqueSceneSnapshot(false, false, hasOpaqueSceneCustomShader: true, false, false, false));
        Assert.True(NeedsOpaqueSceneSnapshot(false, false, false, gpuParticlesNeedOpaqueDepth: true, false, false));
        Assert.True(NeedsOpaqueSceneSnapshot(false, false, false, false, hasSoftParticles: true, false));
        Assert.True(NeedsOpaqueSceneSnapshot(false, false, false, false, false, visibleTransmission: true));

        MeshPrimitive[] primitives = [new(0, 3, 0)];
        Assert.False(HasAnyWaterMaterial(primitives, [MeshMaterial.PreviewDefault]));
        Assert.True(HasAnyWaterMaterial(primitives, [MeshMaterial.PreviewDefault with { ShaderPreset = MaterialShaderPreset.Water }]));
    }

    [Fact]
    public void LowDynamicRangeSuspendsTemporalAAWithoutChangingGamePreferences()
    {
        using var renderer = new VulkanViewportRenderer(0, 0);
        IRenderSettings settings = renderer;
        Assert.True(settings.SpecularLightingEnabled);
        Assert.True(settings.DepthPrePassEnabled);
        settings.DepthPrePassEnabled = false;
        Assert.False(renderer.DepthPrePassEnabled);
        Assert.True(renderer.TemporalAARequested);
        Assert.Equal(Format.R16G16B16A16Sfloat, renderer.SelectHdrFormat());

        settings.HdrEnabled = false;
        settings.SpecularLightingEnabled = false;
        Assert.False(renderer.TemporalAARequested);
        Assert.True(settings.TemporalAntiAliasingEnabled);
        Assert.Equal(Format.R8G8B8A8Unorm, renderer.SelectHdrFormat());

        settings.HdrEnabled = true;
        Assert.True(renderer.TemporalAARequested);
        Assert.False(renderer.SpecularLightingEnabled);
        settings.TemporalAntiAliasingEnabled = false;
        settings.HdrEnabled = false;
        settings.HdrEnabled = true;
        Assert.False(renderer.TemporalAARequested);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(8, true)]
    [InlineData(16, true)]
    [InlineData(17, true)]
    [InlineData(256, true)]
    public void LocalLightLookupIsIndependentOfSpecularLighting(int count, bool clustered)
    {
        foreach (var specular in new[] { false, true })
        {
            var parameters = VulkanViewportRenderer.LocalLightParameters(count, 2.5f, specular);
            Assert.Equal((float)count, parameters.X);
            Assert.Equal(2.5f, parameters.Y);
            Assert.Equal(clustered ? 1f : 0f, parameters.Z);
            Assert.Equal(specular ? 1f : 0f, parameters.W);

            var simpleParams = VulkanViewportRenderer.LocalLightParameters(count, 2.5f, specular, allSimplePoints: true);
            Assert.Equal((clustered ? 1f : 0f) + 2f, simpleParams.Z);
            Assert.Equal(specular ? 1f : 0f, simpleParams.W);
        }
    }

    [Fact]
    public void LocalLightAndClusterGridSsboLayoutsMatchStd430()
    {
        Assert.Equal(32, Marshal.SizeOf<GpuPointLight>());
        Assert.Equal(0, (int)Marshal.OffsetOf<GpuPointLight>(nameof(GpuPointLight.PosRangeSq)));
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuPointLight>(nameof(GpuPointLight.ColorInvRangeSq)));

        Assert.Equal(96, Marshal.SizeOf<GpuLocalLight>());
        Assert.Equal(0, (int)Marshal.OffsetOf<LocalLightSsbo>(nameof(LocalLightSsbo.SpotShadowMatrices)));
        Assert.Equal(512, (int)Marshal.OffsetOf<LocalLightSsbo>(nameof(LocalLightSsbo.SpotShadowAtlasRects)));
        Assert.Equal(640, (int)Marshal.OffsetOf<LocalLightSsbo>(nameof(LocalLightSsbo.PointLights)));
        Assert.Equal(640 + 256 * 32, (int)Marshal.OffsetOf<LocalLightSsbo>(nameof(LocalLightSsbo.Lights)));
        Assert.Equal(640 + 256 * 32 + 256 * 96, Marshal.SizeOf<LocalLightSsbo>());

        Assert.Equal(16, Marshal.SizeOf<ClusterGridInfo>());
        Assert.Equal(8, Marshal.SizeOf<ClusterCell>());
        Assert.Equal(0, (int)Marshal.OffsetOf<ClusterGridSsbo>(nameof(ClusterGridSsbo.ViewMatrix)));
        Assert.Equal(64, (int)Marshal.OffsetOf<ClusterGridSsbo>(nameof(ClusterGridSsbo.DepthParams)));
        Assert.Equal(80, (int)Marshal.OffsetOf<ClusterGridSsbo>(nameof(ClusterGridSsbo.GridInfo)));
        Assert.Equal(96, (int)Marshal.OffsetOf<ClusterGridSsbo>(nameof(ClusterGridSsbo.Cells)));
        Assert.Equal(96 + ClusteredLightGrid.ClusterCount * 8, (int)Marshal.OffsetOf<ClusterGridSsbo>(nameof(ClusterGridSsbo.Indices)));
    }

    [Fact]
    public void ClusteredLightGridHandlesEdgeCasesAndZeroAllocations()
    {
        var grid = new ClusteredLightGrid();
        var view = Matrix4x4.CreateLookAt(new Vector3(0, 18, 38), Vector3.Zero, Vector3.UnitY);
        var focal = 1f / MathF.Tan(MathF.PI / 6f);
        var aspect = 1280f / 720f;

        // 0 lights
        grid.Assign([], Vector3.Zero, 1f, in view, 0.1f, 500f, focal, aspect);
        Assert.Equal(0, grid.ActiveLightCount);
        Assert.Equal(0, grid.TotalIndexEntries);

        // Out of frustum / behind camera
        LocalLight[] outside =
        [
            LocalLight.Point(new Vector3(0, 18, 200), Vector3.One, 1f, 5f),
            LocalLight.Point(new Vector3(500, 0, 0), Vector3.One, 1f, 5f)
        ];
        grid.Assign(outside, Vector3.Zero, 1f, in view, 0.1f, 500f, focal, aspect);
        Assert.Equal(2, grid.ActiveLightCount);
        Assert.Equal(0, grid.TotalIndexEntries);

        // Near plane straddle, far plane straddle, large overlapping sphere, and visible origin light
        LocalLight[] edgeLights =
        [
            LocalLight.Point(new Vector3(0, 18, 37.9f), Vector3.One, 1f, 5f),
            LocalLight.Point(new Vector3(0, 0, -450f), Vector3.One, 1f, 60f),
            LocalLight.Point(new Vector3(0, 4, 0), Vector3.One, 4f, 14f),
            LocalLight.Point(new Vector3(0, 4, 0), Vector3.One, 4f, 100f)
        ];
        grid.Assign(edgeLights, Vector3.Zero, 1f, in view, 0.1f, 500f, focal, aspect);
        Assert.Equal(4, grid.ActiveLightCount);
        Assert.True(grid.TotalIndexEntries > 0);
        for (int c = 0; c < ClusteredLightGrid.ClusterCount; c++)
        {
            Assert.True(grid.CellOffsets[c] + grid.CellCounts[c] <= (uint)grid.TotalIndexEntries);
        }

        // 256 overlapping lights: must never overflow MaxClusterLightIndices
        var many = new LocalLight[ClusteredLightGrid.MaxLights];
        for (int i = 0; i < many.Length; i++)
        {
            float a = i * (MathF.Tau / many.Length);
            many[i] = LocalLight.Point(new Vector3(MathF.Cos(a) * 10f, 2f, MathF.Sin(a) * 10f), Vector3.One, 1f, 80f);
        }
        grid.Assign(many, Vector3.Zero, 1f, in view, 0.1f, 500f, focal, aspect);
        Assert.Equal(ClusteredLightGrid.MaxLights, grid.ActiveLightCount);
        Assert.True(grid.TotalIndexEntries <= ClusteredLightGrid.MaxClusterLightIndices);

        // Zero allocations in steady state
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
            grid.Assign(edgeLights, Vector3.Zero, 1f, in view, 0.1f, 500f, focal, aspect);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void OptionalFeatureBackingArraysAreAllocatedLazily()
    {
        using var renderer = new VulkanViewportRenderer(0, 0);
        Assert.False(renderer.HasWaterRippleAllocation);
        Assert.False(renderer.HasRainOcclusionAllocation);
        Assert.False(renderer.HasDeformationLatticeAllocation);
        Assert.False(renderer.HasFsrUpscaleAllocation);
        Assert.False(renderer.HasMipStreamingAllocation);

        renderer.SetWaterRipples([], Vector2.Zero);
        renderer.SetRainOcclusion([], Vector3.Zero);
        renderer.ClearDeformationLattice(1);
        renderer.MipStreaming = TextureMipStreamingSettings.Disabled;
        Assert.False(renderer.HasWaterRippleAllocation);
        Assert.False(renderer.HasRainOcclusionAllocation);
        Assert.False(renderer.HasDeformationLatticeAllocation);
        Assert.False(renderer.HasFsrUpscaleAllocation);
        Assert.False(renderer.HasMipStreamingAllocation);

        renderer.SetWaterRipples(new uint[WaterRippleLayout.CellCount], Vector2.Zero);
        Assert.True(renderer.HasWaterRippleAllocation);

        renderer.SetRainOcclusion(new float[RainOcclusionLayout.CellCount], Vector3.Zero);
        Assert.True(renderer.HasRainOcclusionAllocation);

        renderer.SetDeformationLattice(1, default);
        Assert.True(renderer.HasDeformationLatticeAllocation);

        renderer.MipStreaming = TextureMipStreamingSettings.Default;
        Assert.True(renderer.HasMipStreamingAllocation);
    }
}
