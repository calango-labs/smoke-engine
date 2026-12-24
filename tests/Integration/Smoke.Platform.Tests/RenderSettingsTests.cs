using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Xunit;
using static Smoke.Graphics.Vulkan.VulkanViewportRenderer;

namespace Smoke.Platform.Tests;

public sealed class RenderSettingsTests
{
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
    public void RefractionRainAndResidualWetnessRequireFullShader()
    {
        Assert.Equal(OpaqueShader.LeanWithoutSSR, MinimumOpaqueShader(false, 0, 0, 0, false));
        Assert.Equal(OpaqueShader.Lean, MinimumOpaqueShader(false, 0, 0, 0, true));
        Assert.Equal(OpaqueShader.Full, MinimumOpaqueShader(true, 0, 0, 0, false));
        Assert.Equal(OpaqueShader.Full, MinimumOpaqueShader(false, 0.5f, 0, 0, false));
        Assert.Equal(OpaqueShader.Full, MinimumOpaqueShader(false, 0, 1, 0, false));
        Assert.Equal(OpaqueShader.Full, MinimumOpaqueShader(false, 0, 0, 0.2f, false));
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
    [InlineData(16, false)]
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
        }
    }
}
