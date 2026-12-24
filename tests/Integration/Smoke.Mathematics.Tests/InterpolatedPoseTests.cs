using Smoke.Core;
using System.Numerics;
using Xunit;

namespace Smoke.Mathematics.Tests;

/// <summary>Presentation blending of position and orientation between the last two fixed steps.</summary>
public sealed class InterpolatedPoseTests
{
    private const float MaxStep = 1f;

    private static Quaternion Yaw(float radians) => Quaternion.CreateFromAxisAngle(Vector3.UnitY, radians);

    [Fact]
    public void BlendsPositionAndOrientationByAlpha()
    {
        var view = new InterpolatedPose(Vector3.Zero, Yaw(0f));
        view.Advance(new Vector3(0.2f, 0f, 0f), Yaw(0.4f));

        var (position, orientation) = view.Sample(view.CurrentPosition, view.CurrentOrientation, 0.5, MaxStep);

        Assert.Equal(0.1f, position.X, 5);
        Assert.True(Quaternion.Dot(orientation, Yaw(0.2f)) > 0.99999f);
    }

    [Fact]
    public void SnapsWhenTheOrientationChangedOutsideTheSteps()
    {
        var view = new InterpolatedPose(Vector3.Zero, Yaw(0f));
        view.Advance(new Vector3(0.1f, 0f, 0f), Yaw(0.1f));
        var turned = Yaw(2f);

        var (position, orientation) = view.Sample(view.CurrentPosition, turned, 0.5, MaxStep);

        Assert.Equal(view.CurrentPosition, position);
        Assert.Equal(turned, orientation);
    }

    [Fact]
    public void SnapsWhenAStepJumpsFartherThanTheLimit()
    {
        var view = new InterpolatedPose(Vector3.Zero, Yaw(0f));
        var migrated = new Vector3(250f, 0f, 0f);
        view.Advance(migrated, Yaw(0f));

        Assert.Equal(migrated, view.Sample(migrated, Yaw(0f), 0.3, MaxStep).Position);
    }

    [Fact]
    public void ReturnsTheSimulatedPoseAtAlphaOne()
    {
        var view = new InterpolatedPose(Vector3.Zero, Yaw(0f));
        view.Advance(new Vector3(0.1f, 0f, 0.1f), Yaw(0.3f));

        var (position, orientation) = view.Sample(view.CurrentPosition, view.CurrentOrientation, 1.0, MaxStep);

        Assert.Equal(view.CurrentPosition, position);
        Assert.True(Quaternion.Dot(orientation, view.CurrentOrientation) > 0.99999f);
    }
}
