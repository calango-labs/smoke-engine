using Smoke.Graphics.Abstractions;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class VolumetricCloudTests
{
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
