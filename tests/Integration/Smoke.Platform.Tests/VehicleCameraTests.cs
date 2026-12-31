using Smoke.Camera;
using Smoke.Mathematics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class VehicleCameraTests
{
    [Fact]
    public void DefaultFramingMatchesTheFixedStreetTuningExactly()
    {
        var anchor = new Vector3(12.5f, -3f, 940f);
        for (var speed = -60f; speed <= 120f; speed += 0.37f)
        {
            var forward = new Vector3(MathF.Sin(speed), 0.4f, MathF.Cos(speed));
            var t = Math.Clamp(MathF.Abs(speed) / 25f, 0f, 1f);
            var eased = t * t * (3f - 2f * t);
            var heading = new Vector3(forward.X, 0f, forward.Z);
            heading /= heading.Length();
            var expected = new ChaseCameraFraming(
                anchor + Vector3.UnitY * 2.2f + heading * (1.0f + (2.5f - 1.0f) * eased),
                7.0f + (8.6f - 7.0f) * eased,
                2f * 0.5449974f + 0.10f * eased);

            Assert.Equal(expected, VehicleChaseCamera.Frame(anchor, forward, speed));
            Assert.Equal(expected, VehicleChaseCamera.Frame(anchor, forward, speed, ChaseCameraSettings.Default));
        }
    }

    [Fact]
    public void RacingSettingsStretchTheSpeedEffect()
    {
        var racing = ChaseCameraSettings.Default with
        {
            FullFramingSpeedMetersPerSecond = 90f, FastDistanceMeters = 10f, FastFovGainRadians = 0.3f
        };

        var mid = VehicleChaseCamera.Frame(default, -Vector3.UnitZ, 25f, racing);
        var fast = VehicleChaseCamera.Frame(default, -Vector3.UnitZ, 80f, racing);
        var full = VehicleChaseCamera.Frame(default, -Vector3.UnitZ, 200f, racing);

        Assert.True(mid.Distance < fast.Distance && fast.Distance < full.Distance);
        Assert.Equal(10f, full.Distance, 4);
        Assert.Equal(VehicleChaseCamera.BaseVerticalFovRadians + 0.3f, full.VerticalFovRadians, 4);
    }

    [Fact]
    public void FollowSettingsChangeWhenTheCameraSwings()
    {
        var state = default(ChaseFollowState);
        Assert.True(VehicleChaseCamera.ResolveFollow(0f, 2f, 0.1f, ref state).Follow);
        var slow = ChaseCameraSettings.Default with { ForwardFollowSpeedMetersPerSecond = 5f, ForwardSmoothSeconds = 0.1f };
        var target = VehicleChaseCamera.ResolveFollow(0f, 2f, 0.1f, ref state, slow);
        Assert.False(target.Follow);
        Assert.Equal(0.1f, target.SmoothSeconds);
    }

    [Fact]
    public void ChaseCameraOnLevelGroundMatchesTheOrbitCamera()
    {
        var framing = VehicleChaseCamera.Frame(new Vector3(3f, 1f, 2f), -Vector3.UnitZ, 10f);
        var camera = VehicleChaseCamera.CreateCamera(in framing, -Vector3.UnitZ, Vector3.UnitY);
        var orbit = Camera3D.CreateOrbit(framing.Pivot, 0f, VehicleChaseCamera.DefaultPitchRadians, framing.Distance);
        Assert.True(Vector3.Distance(orbit.Eye, camera.Eye) < 1e-5f);
        Assert.Equal(orbit.Target, camera.Target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CamerasFollowAFullLoopWithoutFlipping(bool lookBack)
    {
        var state = default(MountedCameraState);
        Vector3 previousMounted = default, previousChase = default;
        for (var step = 0; step <= 720; step++)
        {
            var loop = Quaternion.CreateFromAxisAngle(Vector3.UnitX, step / 720f * MathF.Tau);
            var forward = Vector3.Transform(-Vector3.UnitZ, loop);
            var up = Vector3.Transform(Vector3.UnitY, loop);
            var position = new Vector3(0f, 20f, 0f) - up * 20f;

            var orientation = VehicleMountedCamera.Damp(ref state, loop, 0.08f, 1f / 60f);
            var mounted = VehicleMountedCamera.Create(position, orientation, new Vector3(0f, 1.2f, -0.4f),
                lookBack: lookBack);
            mounted.ComputeBasis(out _, out var mountedUp, out var mountedForward);
            var framing = VehicleChaseCamera.Frame(position, forward, 40f, up: up);
            var chase = VehicleChaseCamera.CreateCamera(in framing, forward, up);
            chase.ComputeBasis(out _, out var chaseUp, out _);

            // Damping trails the loop by a few degrees; the rigid chase camera does not.
            Assert.True(Vector3.Dot(mountedUp, up) > 0.9f, $"mounted up at step {step}");
            Assert.True(Vector3.Dot(mountedForward, lookBack ? -forward : forward) > 0.9f, $"mounted view at step {step}");
            Assert.True(Vector3.Dot(chaseUp, up) > 0.9f, $"chase up at step {step}");
            Assert.True(Vector3.Dot(chase.Eye - position, up) > 0f, $"chase eye under the road at step {step}");
            if (step > 0)
            {
                Assert.True(Vector3.Dot(mountedUp, previousMounted) > 0.999f, $"mounted flip at step {step}");
                Assert.True(Vector3.Dot(chaseUp, previousChase) > 0.999f, $"chase flip at step {step}");
            }

            previousMounted = mountedUp;
            previousChase = chaseUp;
        }
    }

    [Fact]
    public void MountedCameraIsRigidInVehicleSpaceAndSnapsOnTheFirstFrame()
    {
        var roll = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI * 0.5f);
        var camera = VehicleMountedCamera.Create(new Vector3(100f, 0f, 0f), roll, new Vector3(0f, 1f, 0f));
        Assert.True(Vector3.Distance(camera.Eye, new Vector3(99f, 0f, 0f)) < 1e-4f);
        Assert.True(Vector3.Distance(camera.Up, -Vector3.UnitX) < 1e-5f);

        var state = default(MountedCameraState);
        Assert.Equal(roll, VehicleMountedCamera.Damp(ref state, roll, 1f, 0.016f));
        var next = VehicleMountedCamera.Damp(ref state, Quaternion.Identity, 1f, 0.016f);
        Assert.True(Quaternion.Dot(next, roll) > Quaternion.Dot(next, Quaternion.Identity));
        Assert.Equal(Quaternion.Identity, VehicleMountedCamera.Damp(ref state, Quaternion.Identity, 0f, 0.016f));
    }
}
