using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class RenderSettingsTests
{
    [Fact]
    public void LowDynamicRangeSuspendsTemporalAAWithoutChangingGamePreferences()
    {
        using var renderer = new VulkanViewportRenderer(0, 0);
        IRenderSettings settings = renderer;
        Assert.True(settings.SpecularLightingEnabled);
        Assert.False(settings.DepthPrePassEnabled);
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
    [InlineData(3, true)]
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
