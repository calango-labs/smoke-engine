using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class LightProbeVolumeTests
{
    [Fact]
    public void SphericalHarmonicsConstantAndSkyProjectionMatchExpectedIrradiance()
    {
        var color = new Vector3(0.45f, 0.72f, 0.91f);
        var constant = SphericalHarmonicsL2.FromConstant(color);

        Vector3[] directions =
        [
            Vector3.UnitX, -Vector3.UnitX,
            Vector3.UnitY, -Vector3.UnitY,
            Vector3.UnitZ, -Vector3.UnitZ,
            Vector3.Normalize(new Vector3(1f, 2f, -3f))
        ];

        foreach (var n in directions)
        {
            var evaluated = constant.Evaluate(n);
            Assert.Equal(color.X, evaluated.X, 4);
            Assert.Equal(color.Y, evaluated.Y, 4);
            Assert.Equal(color.Z, evaluated.Z, 4);
        }

        // Projecting a constant environment via all three baker entry points reproduces the constant color.
        var fromFunc = LightProbeBaker.ProjectEnvironment(_ => color);
        var equirect = new Vector3[32 * 16];
        Array.Fill(equirect, color);
        var fromEquirect = LightProbeBaker.ProjectEquirectangular(equirect, 32, 16);
        var cubemap = new Vector3[6 * 8 * 8];
        Array.Fill(cubemap, color);
        var fromCubemap = LightProbeBaker.ProjectCubemap(cubemap, 8);

        foreach (var n in directions)
        {
            AssertVectorClose(color, fromFunc.Evaluate(n), 2e-2f);
            AssertVectorClose(color, fromEquirect.Evaluate(n), 2e-2f);
            AssertVectorClose(color, fromCubemap.Evaluate(n), 2e-2f);
        }

        // FromSkyIrradiance matches SkyIrradiance.Compute + Evaluate identically.
        var atmosphere = CreateTestAtmosphere();
        var light = DirectionalLight.Default;
        Span<Vector3> rawSky = stackalloc Vector3[SkyIrradiance.CoefficientCount];
        SkyIrradiance.Compute(atmosphere, in light, rawSky);
        var skySh = SphericalHarmonicsL2.FromSkyIrradiance(atmosphere, in light);

        foreach (var n in directions)
            AssertVectorClose(SkyIrradiance.Evaluate(rawSky, n), skySh.Evaluate(n), 1e-5f);
    }

    [Fact]
    public void SphericalHarmonicsDirectionalProjectionPeaksTowardLight()
    {
        var sunDir = Vector3.Normalize(new Vector3(0.3f, 0.9f, -0.2f));
        var sh = SphericalHarmonicsL2.Zero.AddDirectionalImpulse(sunDir, new Vector3(4f, 3f, 2f));

        var toward = sh.Evaluate(sunDir);
        var perpendicular = sh.Evaluate(Vector3.Normalize(Vector3.Cross(sunDir, Vector3.UnitX)));
        var opposite = sh.Evaluate(-sunDir);

        Assert.True(toward.X > perpendicular.X * 1.5f);
        Assert.True(toward.X > opposite.X * 3f);
        Assert.True(opposite.X >= 0f && opposite.Y >= 0f && opposite.Z >= 0f);
    }

    [Fact]
    public void LightProbeVolumeTrilinearInterpolationClampingAndWeights()
    {
        var c000 = new Vector3(0f, 0f, 0f);
        var c100 = new Vector3(1f, 0f, 0f);
        var c010 = new Vector3(0f, 1f, 0f);
        var c110 = new Vector3(1f, 1f, 0f);
        var c001 = new Vector3(0f, 0f, 1f);
        var c101 = new Vector3(1f, 0f, 1f);
        var c011 = new Vector3(0f, 1f, 1f);
        var c111 = new Vector3(1f, 1f, 1f);

        SphericalHarmonicsL2[] probes =
        [
            SphericalHarmonicsL2.FromConstant(c000),
            SphericalHarmonicsL2.FromConstant(c100),
            SphericalHarmonicsL2.FromConstant(c010),
            SphericalHarmonicsL2.FromConstant(c110),
            SphericalHarmonicsL2.FromConstant(c001),
            SphericalHarmonicsL2.FromConstant(c101),
            SphericalHarmonicsL2.FromConstant(c011),
            SphericalHarmonicsL2.FromConstant(c111)
        ];

        var volume = new LightProbeVolume(
            new Vector3(0f, 0f, 0f),
            new Vector3(10f, 10f, 10f),
            2, 2, 2,
            probes,
            intensity: 1f,
            blendDistance: 2f);

        // Exact corners.
        AssertVectorClose(c000, volume.EvaluateIrradiance(new Vector3(0f, 0f, 0f), Vector3.UnitY), 1e-4f);
        AssertVectorClose(c111, volume.EvaluateIrradiance(new Vector3(10f, 10f, 10f), Vector3.UnitY), 1e-4f);

        // Exact center = average of all 8 corners = (0.5, 0.5, 0.5).
        AssertVectorClose(new Vector3(0.5f, 0.5f, 0.5f), volume.EvaluateIrradiance(new Vector3(5f, 5f, 5f), Vector3.UnitY), 1e-4f);

        // Arbitrary interior point (2, 7, 3) => uvw = (0.2, 0.7, 0.3).
        AssertVectorClose(new Vector3(0.2f, 0.7f, 0.3f), volume.EvaluateIrradiance(new Vector3(2f, 7f, 3f), Vector3.UnitY), 1e-4f);

        // Boundary clamping: outside points clamp to the nearest boundary face/corner.
        AssertVectorClose(c000, volume.EvaluateIrradiance(new Vector3(-5f, -3f, -2f), Vector3.UnitY), 1e-4f);
        AssertVectorClose(c111, volume.EvaluateIrradiance(new Vector3(20f, 15f, 12f), Vector3.UnitY), 1e-4f);

        // Box blend weight: 0 outside, 0.5 at 1m inside (blendDistance = 2), 1.0 deep inside.
        Assert.Equal(0f, volume.ComputeWeight(new Vector3(-1f, 5f, 5f)), 4);
        Assert.Equal(0f, volume.ComputeWeight(new Vector3(0f, 5f, 5f)), 4);
        Assert.Equal(0.5f, volume.ComputeWeight(new Vector3(1f, 5f, 5f)), 4);
        Assert.Equal(1f, volume.ComputeWeight(new Vector3(5f, 5f, 5f)), 4);
        Assert.False(volume.TrySample(new Vector3(-1f, 5f, 5f), Vector3.UnitY, out _, out var outsideWeight));
        Assert.Equal(0f, outsideWeight);

        // Hard boundary (blendDistance = 0) gives 1 inside and 0 outside.
        var hardVolume = new LightProbeVolume(Vector3.Zero, new Vector3(4f, 4f, 4f), 1, 1, 1,
            [SphericalHarmonicsL2.FromConstant(new Vector3(0.8f, 0.6f, 0.4f))], intensity: 1f, blendDistance: 0f);
        Assert.Equal(1f, hardVolume.ComputeWeight(new Vector3(0f, 0f, 0f)), 4);
        Assert.Equal(0f, hardVolume.ComputeWeight(new Vector3(-0.01f, 2f, 2f)), 4);
        AssertVectorClose(new Vector3(0.8f, 0.6f, 0.4f), hardVolume.EvaluateIrradiance(new Vector3(2f, 2f, 2f), Vector3.UnitX), 1e-4f);
    }

    [Fact]
    public void MultiVolumeBlendingAndEvaluationAreAllocationFree()
    {
        var warm = new LightProbeVolume(
            new Vector3(0f, 0f, 0f), new Vector3(10f, 10f, 10f), 1, 1, 1,
            [SphericalHarmonicsL2.FromConstant(new Vector3(1f, 0.4f, 0.1f))],
            intensity: 1f, blendDistance: 2f);
        var cool = new LightProbeVolume(
            new Vector3(6f, 0f, 0f), new Vector3(16f, 10f, 10f), 1, 1, 1,
            [SphericalHarmonicsL2.FromConstant(new Vector3(0.1f, 0.4f, 1f))],
            intensity: 1f, blendDistance: 2f);

        LightProbeVolume[] volumes = [warm, cool];
        var fallback = new Vector3(0.2f, 0.2f, 0.2f);

        // Outside both volumes returns fallback.
        AssertVectorClose(fallback, LightProbeVolume.EvaluateBlended(volumes, new Vector3(-5f, 5f, 5f), Vector3.UnitY, fallback), 1e-4f);

        // Inside overlap midpoint (x = 8, 2m from both inner edges -> both weight = 1.0) averages warm and cool.
        var overlap = LightProbeVolume.EvaluateBlended(volumes, new Vector3(8f, 5f, 5f), Vector3.UnitY, fallback);
        AssertVectorClose(new Vector3(0.55f, 0.4f, 0.55f), overlap, 1e-4f);

        // Warmup then measure allocations on steady-state evaluation.
        _ = warm.EvaluateIrradiance(new Vector3(5f, 5f, 5f), Vector3.UnitY);
        _ = LightProbeVolume.EvaluateBlended(volumes, new Vector3(8f, 5f, 5f), Vector3.UnitY, fallback);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var acc = Vector3.Zero;
        for (var i = 0; i < 64; i++)
        {
            acc += warm.EvaluateIrradiance(new Vector3(3f, 4f, 5f), Vector3.UnitY);
            acc += LightProbeVolume.EvaluateBlended(volumes, new Vector3(8f, 5f, 5f), Vector3.UnitX, fallback);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(acc.LengthSquared() > 0f);
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void BakerProjectsSkyLocalLightsAndOcclusion()
    {
        var atmosphere = CreateTestAtmosphere();
        var sun = DirectionalLight.Default;
        var redLamp = LocalLight.Point(new Vector3(1f, 2f, 0f), new Vector3(1f, 0.1f, 0.05f), intensity: 12f, range: 12f);

        var unoccluded = LightProbeBaker.BakeFromSkyAndLocalLights(
            new Vector3(0f, 0f, -4f),
            new Vector3(10f, 4f, 4f),
            3, 3, 3,
            atmosphere,
            in sun,
            [redLamp]);

        // Probe near the red lamp (x=0, y=2, z=0) is much redder on normals facing +X than a distant probe (x=10).
        var nearLamp = unoccluded.EvaluateIrradiance(new Vector3(0f, 2f, 0f), Vector3.UnitX);
        var farFromLamp = unoccluded.EvaluateIrradiance(new Vector3(10f, 2f, 0f), Vector3.UnitX);
        Assert.True(nearLamp.X > farFromLamp.X + 0.25f);

        // Occluding upper hemisphere rays (+Y) dims upward-facing irradiance.
        var occluded = LightProbeBaker.BakeFromSkyAndLocalLights(
            new Vector3(0f, 0f, -4f),
            new Vector3(10f, 4f, 4f),
            2, 2, 2,
            atmosphere,
            in sun,
            [redLamp],
            isOccluded: (_, dir, _) => dir.Y > 0f);

        var openUp = unoccluded.EvaluateIrradiance(new Vector3(10f, 2f, 0f), Vector3.UnitY);
        var roofedUp = occluded.EvaluateIrradiance(new Vector3(10f, 2f, 0f), Vector3.UnitY);
        Assert.True(roofedUp.Y < openUp.Y * 0.5f);
    }

    [Fact]
    public void VolumeValidationAndVulkanRendererPayForPlayContract()
    {
        var single = new[] { SphericalHarmonicsL2.FromConstant(Vector3.One) };

        Assert.Throws<ArgumentOutOfRangeException>(() => new LightProbeVolume(new Vector3(float.NaN, 0f, 0f), Vector3.One, 1, 1, 1, single));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LightProbeVolume(Vector3.Zero, Vector3.One, 0, 1, 1, single));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LightProbeVolume(Vector3.Zero, Vector3.One, 1, 1, 1, single, intensity: -1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LightProbeVolume(Vector3.Zero, Vector3.One, 1, 1, 1, single, blendDistance: -0.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LightProbeVolume(Vector3.Zero, Vector3.One, 17, 17, 17, Array.Empty<SphericalHarmonicsL2>()));
        Assert.Throws<ArgumentException>(() => new LightProbeVolume(Vector3.Zero, Vector3.One, 2, 1, 1, single));

        // Pay-for-play: VulkanViewportRenderer allocates no light-probe storage until a volume is supplied.
        using var renderer = new VulkanViewportRenderer(0, 0);
        Assert.False(renderer.HasLightProbeVolumeAllocation);

        renderer.SetLightProbeVolume(null);
        Assert.False(renderer.HasLightProbeVolumeAllocation);

        var volume = new LightProbeVolume(Vector3.Zero, new Vector3(8f, 4f, 8f), 2, 1, 2,
            [single[0], single[0], single[0], single[0]]);
        renderer.SetLightProbeVolume(volume);
        Assert.True(renderer.HasLightProbeVolumeAllocation);

        renderer.SetLightProbeVolume(null);
        Assert.True(renderer.HasLightProbeVolumeAllocation);
    }

    private static ViewportAtmosphere CreateTestAtmosphere() => new(
        horizonColor: new Vector3(0.42f, 0.36f, 0.28f),
        zenithColor: new Vector3(0.10f, 0.20f, 0.42f),
        fogStart: 12f,
        fogEnd: 60f,
        skyAmbientColor: new Vector3(0.30f, 0.36f, 0.48f),
        groundAmbientColor: new Vector3(0.14f, 0.12f, 0.10f));

    private static void AssertVectorClose(Vector3 expected, Vector3 actual, float tolerance)
    {
        Assert.True(MathF.Abs(expected.X - actual.X) <= tolerance, $"X mismatch: expected {expected.X}, got {actual.X}");
        Assert.True(MathF.Abs(expected.Y - actual.Y) <= tolerance, $"Y mismatch: expected {expected.Y}, got {actual.Y}");
        Assert.True(MathF.Abs(expected.Z - actual.Z) <= tolerance, $"Z mismatch: expected {expected.Z}, got {actual.Z}");
    }
}
