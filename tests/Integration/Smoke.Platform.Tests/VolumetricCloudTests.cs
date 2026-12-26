using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class VolumetricCloudTests
{
    [Fact]
    public void CloudHistorySurvivesGradualCoverageChangesButResetsWhenCloudsOrLightSourcesAppearOrDisappear()
    {
        var layer = new VolumetricCloudSettings { Coverage = 0.42f };
        var history = new VulkanVolumetricCloudPass.HistoryState(layer, 0, 0);

        Assert.Equal(history, new VulkanVolumetricCloudPass.HistoryState(layer with { Coverage = 0.43f }, 0, 0));
        Assert.NotEqual(history, new VulkanVolumetricCloudPass.HistoryState(layer with { Coverage = 0 }, 0, 0));
        Assert.NotEqual(history, new VulkanVolumetricCloudPass.HistoryState(layer with { Density = 0 }, 0, 0));
        Assert.NotEqual(history, new VulkanVolumetricCloudPass.HistoryState(layer, 1, 0));
        Assert.NotEqual(history, new VulkanVolumetricCloudPass.HistoryState(layer, 0, 1));
    }

    [Fact]
    public void NoiseRequiresVectorCurlAndFullHeightProfileButAcceptsScalarDensity()
    {
        var plane = new CloudNoiseTexture(1, 1, 1, 1, new byte[1]);
        var volume = new CloudNoiseTexture(1, 1, 2, 1, new byte[2]);
        var curl = new CloudNoiseTexture(1, 1, 2, 4, new byte[8]);
        var profile = new CloudNoiseTexture(1, 1, 1, 4, new byte[4]);
        var noise = new VolumetricCloudNoise(plane, volume, volume, volume, curl, plane, profile);

        noise.Validate();
        Assert.Throws<ArgumentException>("Curl", (noise with { Curl = volume }).Validate);
        Assert.Throws<ArgumentException>("HeightGradient", (noise with { HeightGradient = plane }).Validate);
    }
}
