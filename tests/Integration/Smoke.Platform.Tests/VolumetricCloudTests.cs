using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class VolumetricCloudTests
{
    [Fact]
    public void SunlightHistoryAcceptsGradualMotionAndRejectsLightingCuts()
    {
        var sun = new DirectionalLight(Vector3.UnitY, Vector3.One);
        var drift = new DirectionalLight(new Vector3(.01f, 1, 0), Vector3.One, .98f);
        var sunset = new DirectionalLight(Vector3.UnitX, Vector3.One);
        var night = new DirectionalLight(Vector3.UnitY, Vector3.One, 0);
        var warm = new DirectionalLight(Vector3.UnitY, new Vector3(1, .5f, .2f));

        Assert.True(VulkanVolumetricCloudPass.CompatibleSun(sun.DirectionToLight, sun.Color, drift));
        Assert.False(VulkanVolumetricCloudPass.CompatibleSun(sun.DirectionToLight, sun.Color, sunset));
        Assert.False(VulkanVolumetricCloudPass.CompatibleSun(sun.DirectionToLight, sun.Color, night));
        Assert.False(VulkanVolumetricCloudPass.CompatibleSun(sun.DirectionToLight, sun.Color, warm));
    }

    [Fact]
    public void ReprojectionUsesTheShortestWindDisplacementAcrossTheVolumeSeam()
    {
        var layer = new VolumetricCloudSettings { LargeNoiseScale = 100 };
        var controller = new CloudWindController();
        var speed = new VolumetricCloudDrift(default, new(1, -1, 0), default, default, default);
        var before = controller.Advance(layer, speed, 49);
        var after = controller.Advance(layer, speed, 2);
        var motion = VulkanVolumetricCloudPass.MassMotion(after.Large, before.Large, layer.LargeNoiseScale);
        Assert.Equal(new Vector3(2, -2, 0), motion);
    }

    [Fact]
    public void UpperCloudsRequireASeparateAltitudeAndValidLocalCurvature()
    {
        var layer = new VolumetricCloudSettings { PlanetRadius = 6_371_000, HighClouds = new(7000, .7f, .4f) };
        layer.Validate();
        Assert.Throws<ArgumentOutOfRangeException>((layer with { HighClouds = new(layer.Ceiling, .5f, 1) }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>((layer with { HighClouds = new(8000, 2, 1) }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>((layer with { HighClouds = new(8000, .5f, -1) }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>((layer with { PlanetRadius = 100 }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>((layer with { MaxStepDistance = float.MaxValue }).Validate);

        var history = new VulkanVolumetricCloudPass.HistoryState(layer, 0, 0);
        Assert.NotEqual(history, new VulkanVolumetricCloudPass.HistoryState(layer with { HighClouds = null }, 0, 0));
        Assert.NotEqual(history, new VulkanVolumetricCloudPass.HistoryState(layer with { PlanetRadius = 0 }, 0, 0));
    }

    [Fact]
    public void GeneratedWeatherIsRepeatableAndSurvivesAssetPacking()
    {
        var first = CloudField.Generate(73, .4f, TestContext.Current.CancellationToken);
        first.Validate();
        var second = CloudField.Generate(73, .4f, TestContext.Current.CancellationToken);
        var packed = Smoke.Assets.VolumetricCloudNoiseFile.Encode(first);
        var restored = Smoke.Assets.VolumetricCloudNoiseFile.Decode(packed);
        for (int i = 0; i < VolumetricCloudNoise.TextureCount; i++)
        {
            Assert.True(first[i].Texels.Span.SequenceEqual(second[i].Texels.Span));
            Assert.True(first[i].Texels.Span.SequenceEqual(restored[i].Texels.Span));
        }
        var profile = first.HeightGradient.Texels.Span;
        Assert.Equal(0, profile[0]);
        Assert.Equal(255, profile[102 * 4]);
        Assert.Equal(0, profile[^4]);
        Assert.False(first.ExtraLarge.Texels.Span.SequenceEqual(CloudField.Generate(74, cancellationToken: TestContext.Current.CancellationToken).ExtraLarge.Texels.Span));
    }

    [Fact]
    public void FieldGenerationHonoursCancellationAndRejectsInvalidPeaks()
    {
        Assert.Throws<OperationCanceledException>(() => CloudField.Generate(5, cancellationToken: new CancellationToken(true)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CloudField.Generate(5, 1, TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentOutOfRangeException>(() => CloudField.Generate(5, float.NaN, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void WindWrapsEachVolumeIndependentlyInThreeDimensions()
    {
        var layer = new VolumetricCloudSettings { SmallNoiseScale = 10 };
        var wind = new CloudWindController();
        var speed = new VolumetricCloudDrift(default, Vector3.UnitY, -Vector3.UnitZ, new(6, -6, 1), default);
        var offset = wind.Advance(layer, speed, 2);
        Assert.Equal(new Vector3(2, -2, 2), offset.Small);
        Assert.Equal(2 * Vector3.UnitY, offset.Large);
        Assert.Equal(-2 * Vector3.UnitZ, offset.Medium);
        Assert.Equal(offset, wind.Advance(layer, speed, 0));
    }

    [Fact]
    public void QualityTiersPreserveCloudShapeAndHorizon()
    {
        var settings = new VolumetricCloudSettings();
        foreach (var quality in Enum.GetValues<VolumetricCloudQuality>())
        {
            var tier = settings.WithQuality(quality);
            tier.Validate();
            Assert.Equal(settings.Coverage, tier.Coverage);
            Assert.Equal(settings.Density, tier.Density);
            Assert.Equal(settings.MediumNoiseScale, tier.MediumNoiseScale);
            Assert.Equal(settings.SmallNoiseScale, tier.SmallNoiseScale);
            Assert.Equal(settings.OcclusionColor, tier.OcclusionColor);
            Assert.Equal(settings.MaxStepCount * settings.MaxStepDistance, tier.MaxStepCount * tier.MaxStepDistance);
        }
    }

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
