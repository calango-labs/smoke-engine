using Xunit;

namespace Smoke.Platform.Tests;

public sealed class OrbitLookTests
{
    private static readonly OrbitLook Look = new(RadiansPerPixel: 0.0055f, MinPitch: 0.08f, MaxPitch: 1.35f);

    [Fact]
    public void CaptureNeedsInteractivePlayFocusAndNoMenu()
    {
        Assert.True(OrbitLook.ShouldCapture(mouseLook: true, windowFocused: true, menuOpen: false));
        Assert.False(OrbitLook.ShouldCapture(mouseLook: false, windowFocused: true, menuOpen: false));
        Assert.False(OrbitLook.ShouldCapture(mouseLook: true, windowFocused: false, menuOpen: false));
        Assert.False(OrbitLook.ShouldCapture(mouseLook: true, windowFocused: true, menuOpen: true));
    }

    [Fact]
    public void MovementOrbitsWithoutAnyButton()
    {
        var (yaw, pitch) = Look.Apply(0f, 0.5f, 100f, 0f, 1f, invertY: false);
        Assert.Equal(-100f * Look.RadiansPerPixel, yaw, 5);
        Assert.Equal(0.5f, pitch);

        (yaw, pitch) = Look.Apply(0f, 0.5f, 0f, 10f, 2f, invertY: false);
        Assert.Equal(0f, yaw);
        Assert.Equal(0.5f - 10f * Look.RadiansPerPixel * 2f, pitch, 5);
    }

    [Fact]
    public void InvertYFlipsPitchOnly()
    {
        var normal = Look.Apply(0f, 0.5f, 5f, 20f, 1f, invertY: false);
        var inverted = Look.Apply(0f, 0.5f, 5f, 20f, 1f, invertY: true);
        Assert.Equal(normal.Yaw, inverted.Yaw);
        Assert.Equal(0.5f - 20f * Look.RadiansPerPixel, normal.Pitch, 5);
        Assert.Equal(0.5f + 20f * Look.RadiansPerPixel, inverted.Pitch, 5);
    }

    [Fact]
    public void PitchIsClampedAndNonFiniteDeltasAreIgnored()
    {
        Assert.Equal(Look.MinPitch, Look.Apply(0f, 0.2f, 0f, 10_000f, 1f, false).Pitch);
        Assert.Equal(Look.MaxPitch, Look.Apply(0f, 1f, 0f, -10_000f, 1f, false).Pitch);
        Assert.Equal((1f, 0.7f), Look.Apply(1f, 0.7f, float.NaN, 3f, 1f, false));
    }
}
