using System.Numerics;
using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class CameraSightlineTests
{
    private static CameraSightline CreateStandardSightline() =>
        new(
            eye: new Vector3(0f, 3.6f, 7.0f),
            targetBottom: new Vector3(0f, 0.15f, 0f),
            targetTop: new Vector3(0f, 1.65f, 0f),
            targetRadius: 0.62f,
            cameraClearance: 0.40f);

    [Fact]
    public void TreeBetweenCameraAndCharacterIsBlocking()
    {
        var sightline = CreateStandardSightline();

        // Trunk centered directly along the sightline halfway between camera and player.
        var trunkHit = sightline.TestVerticalFrustum(new Vector3(0f, 0f, 3.5f), 1.45f, 0.15f, 0.08f);
        var canopyHit = sightline.TestVerticalFrustum(new Vector3(0f, 1.0f, 3.5f), 3.10f, 0.86f, 0.12f);

        Assert.Equal(CameraOcclusionHit.Blocking, canopyHit);
        Assert.Equal(CameraOcclusionHit.None, trunkHit);

        // A tree standing on elevated ground directly in front of the player also blocks with its trunk.
        var elevatedTrunk = sightline.TestVerticalFrustum(new Vector3(0f, 1.6f, 3.5f), 1.45f, 0.15f, 0.08f);
        Assert.Equal(CameraOcclusionHit.Blocking, elevatedTrunk);
    }

    [Fact]
    public void TreesBehindCharacterAreNotOccluding()
    {
        var sightline = CreateStandardSightline();

        // Close behind character and far behind character.
        Assert.Equal(CameraOcclusionHit.None,
            sightline.TestVerticalFrustum(new Vector3(0f, 0f, -1.2f), 4.10f, 0.86f, 0.12f));
        Assert.Equal(CameraOcclusionHit.None,
            sightline.TestVerticalFrustum(new Vector3(0f, 0f, -12.0f), 4.10f, 0.86f, 0.12f));
    }

    [Fact]
    public void TreeBehindCameraIsNotOccluding()
    {
        var sightline = CreateStandardSightline();

        Assert.Equal(CameraOcclusionHit.None,
            sightline.TestVerticalFrustum(new Vector3(0f, 0f, 9.0f), 4.10f, 0.86f, 0.12f));
    }

    [Fact]
    public void CameraInsideTreeCanopyReturnsInsideCamera()
    {
        var sightline = CreateStandardSightline();

        // Camera eye is at (0, 3.6, 7.0); a tall pine standing at (0.2, 0.5, 6.8) surrounds the camera eye.
        var hit = sightline.TestVerticalFrustum(new Vector3(0.2f, 1.5f, 6.8f), 3.5f, 0.90f, 0.15f);
        Assert.Equal(CameraOcclusionHit.InsideCamera, hit);
    }

    [Fact]
    public void TreeClearToTheSideIsNotOccluding()
    {
        var sightline = CreateStandardSightline();

        Assert.Equal(CameraOcclusionHit.None,
            sightline.TestVerticalFrustum(new Vector3(2.8f, 0f, 3.5f), 4.10f, 0.86f, 0.12f));
        Assert.Equal(CameraOcclusionHit.None,
            sightline.TestVerticalFrustum(new Vector3(-2.8f, 0f, 3.5f), 4.10f, 0.86f, 0.12f));
    }

    [Fact]
    public void OverhangingCanopyClipsIntoSightlineWhileNarrowTrunkMisses()
    {
        var sightline = CreateStandardSightline();
        var basePos = new Vector3(1.10f, 0f, 3.5f);

        var trunkHit = sightline.TestVerticalFrustum(basePos, 1.45f, 0.15f, 0.08f);
        var canopyHit = sightline.TestVerticalFrustum(basePos + new Vector3(0f, 1.00f, 0f), 3.10f, 0.86f, 0.12f);

        Assert.Equal(CameraOcclusionHit.None, trunkHit);
        Assert.Equal(CameraOcclusionHit.Blocking, canopyHit);
    }

    [Fact]
    public void TreeStrictlyBelowOrAboveSightlineDoesNotOcclude()
    {
        var sightline = CreateStandardSightline();

        // Deep in a trench below the camera-to-character corridor.
        Assert.Equal(CameraOcclusionHit.None,
            sightline.TestVerticalCylinder(new Vector3(0f, -6.0f, 3.5f), 3.5f, 0.85f));

        // Perched high on a cliff above the sightline corridor.
        Assert.Equal(CameraOcclusionHit.None,
            sightline.TestVerticalCylinder(new Vector3(0f, 6.0f, 3.5f), 3.5f, 0.85f));
    }

    [Fact]
    public void SteepNearVerticalCameraPitchHandledCleanly()
    {
        var steep = new CameraSightline(
            eye: new Vector3(0f, 10.0f, 0.02f),
            targetBottom: new Vector3(0f, 0.15f, 0f),
            targetTop: new Vector3(0f, 1.65f, 0f),
            targetRadius: 0.62f,
            cameraClearance: 0.40f);

        Assert.Equal(CameraOcclusionHit.Blocking,
            steep.TestVerticalCylinder(new Vector3(0.3f, 3.0f, 0f), 3.0f, 0.8f));
        Assert.Equal(CameraOcclusionHit.None,
            steep.TestVerticalCylinder(new Vector3(3.0f, 3.0f, 0f), 3.0f, 0.8f));
    }

    [Fact]
    public void HysteresisPaddingExpandsBorderlineHit()
    {
        var sightline = CreateStandardSightline();
        // Compute corridor lateral radius at z = Distance * 0.5 (midpoint).
        var midRadius = 0.5f * (sightline.TargetRadius + sightline.CameraClearance);
        var cylinderRadius = 0.5f;
        // Place just outside the zero-padding boundary, but inside when padding = 0.16f.
        var xOffset = midRadius + cylinderRadius + 0.08f;
        var basePos = new Vector3(xOffset, 1.0f, 3.5f);

        Assert.Equal(CameraOcclusionHit.None, sightline.TestVerticalCylinder(basePos, 3.0f, cylinderRadius, padding: 0f));
        Assert.Equal(CameraOcclusionHit.Blocking, sightline.TestVerticalCylinder(basePos, 3.0f, cylinderRadius, padding: 0.16f));
    }

    [Fact]
    public void ValidatesArgumentsAndDegenerateDistance()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CameraSightline(new Vector3(float.NaN, 0f, 0f), Vector3.Zero, Vector3.UnitY, 0.5f, 0.4f));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CameraSightline(Vector3.UnitZ, Vector3.Zero, Vector3.UnitY, -0.1f, 0.4f));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CameraSightline(Vector3.UnitZ, Vector3.Zero, Vector3.UnitY, 0.5f, -0.1f));

        var degenerate = new CameraSightline(Vector3.UnitY, Vector3.Zero, 2f * Vector3.UnitY, 0.5f, 0.4f);
        Assert.Equal(CameraOcclusionHit.None, degenerate.TestVerticalCylinder(Vector3.Zero, 3f, 1f));

        var valid = CreateStandardSightline();
        Assert.Throws<ArgumentOutOfRangeException>(() => valid.TestVerticalFrustum(Vector3.Zero, -1f, 0.5f, 0.2f));
        Assert.Throws<ArgumentOutOfRangeException>(() => valid.TestVerticalFrustum(Vector3.Zero, 1f, -0.1f, 0.2f));
        Assert.Throws<ArgumentOutOfRangeException>(() => valid.TestVerticalFrustum(Vector3.Zero, 1f, 0.5f, -0.2f));
        Assert.Throws<ArgumentOutOfRangeException>(() => valid.TestVerticalFrustum(Vector3.Zero, 1f, 0.5f, 0.2f, -0.1f));
    }
}
