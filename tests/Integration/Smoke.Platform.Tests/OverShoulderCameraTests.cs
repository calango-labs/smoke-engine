using Smoke.Camera;
using Smoke.Combat;
using Smoke.Mathematics;
using Smoke.Physics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class OverShoulderCameraTests
{
    private const float Step = 1f / 60f;
    private const CollisionLayer World = CollisionLayer.WorldStatic;

    private static OverShoulderCameraController Level() => new() { Pitch = 0f };

    private static void Run(OverShoulderCameraController camera, int steps, ICollisionQueries? world = null, float dt = Step)
    {
        for (var i = 0; i < steps; i++)
            camera.Update(dt, Vector3.Zero, world);
    }

    private static float Boom(OverShoulderCameraController camera) =>
        Vector3.Distance(camera.Pose.Position, camera.Pose.Target);

    // Yaw radians produced by 100 units of look input, without keeping the rotation.
    private static float LookResponse(OverShoulderCameraController camera)
    {
        var yaw = camera.Yaw;
        camera.ApplyLookDelta(100f, 0f);
        var response = yaw - camera.Yaw;
        camera.Yaw = yaw;
        return response;
    }

    [Fact]
    public void AimingBlendsWithinBoundsWithoutJumpsAlsoWhenReversed()
    {
        var camera = Level();
        Run(camera, 1);
        var explore = (Boom: Boom(camera), Offset: camera.Pose.Target.X, Fov: camera.Pose.VerticalFovRadians, Look: LookResponse(camera));
        Assert.Equal(3.2f, explore.Boom, 5);
        Assert.Equal(0.45f, explore.Offset, 5);
        Assert.Equal(MathF.PI / 3f, explore.Fov, 5);
        Assert.Equal(0.55f, explore.Look, 5);

        // Smoothstep is steepest at its middle, at 1.5 times the average rate.
        const float MaxShare = 1.5f * Step / 0.2f + 1e-4f;
        var previous = explore;
        void Advance(bool aiming, int steps)
        {
            camera.Aiming = aiming;
            for (var i = 0; i < steps; i++)
            {
                Run(camera, 1);
                var now = (Boom: Boom(camera), Offset: camera.Pose.Target.X, Fov: camera.Pose.VerticalFovRadians, Look: LookResponse(camera));
                Assert.InRange(now.Boom, 1.5f - 1e-5f, 3.2f + 1e-5f);
                Assert.InRange(now.Offset, 0.45f - 1e-5f, 0.6f + 1e-5f);
                Assert.InRange(MathF.Abs(now.Boom - previous.Boom), 0f, 1.7f * MaxShare);
                Assert.InRange(MathF.Abs(now.Offset - previous.Offset), 0f, 0.15f * MaxShare);
                Assert.InRange(MathF.Abs(now.Fov - previous.Fov), 0f, MathF.PI / 9f * MaxShare);
                Assert.InRange(MathF.Abs(now.Look - previous.Look), 0f, 0.275f * MaxShare);
                Assert.True(aiming ? now.Boom <= previous.Boom : now.Boom >= previous.Boom);
                previous = now;
            }
        }

        Advance(aiming: true, 6);
        Assert.InRange(camera.AimBlend, 0.4f, 0.6f);
        Advance(aiming: false, 3);
        Advance(aiming: true, 20);
        Assert.Equal(1f, camera.AimBlend);
        Assert.Equal(1.5f, previous.Boom, 5);
        Assert.Equal(0.6f, previous.Offset, 5);
        Assert.Equal(MathF.PI * 2f / 9f, previous.Fov, 5);
        Assert.Equal(0.275f, previous.Look, 5);
        Advance(aiming: false, 20);
        Assert.Equal(explore, previous);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(144)]
    public void TransitionsAgreeAcrossFrameRates(int rate)
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        world.AddStaticBox(new(20f, 20f, 0.4f), new(0f, 0f, 2f));

        // A sixth of a second is a whole number of frames at 30, 60 and 144 Hz.
        CameraPose Sample(int hertz)
        {
            var camera = Level();
            camera.Update(1f / hertz, Vector3.Zero, world);
            camera.Aiming = true;
            camera.SwapShoulder();
            // Passing no world removes the obstruction, so the boom eases back out.
            camera.AimDistance = 2.8f;
            Run(camera, hertz / 6, world: null, dt: 1f / hertz);
            return camera.Pose;
        }

        var reference = Sample(60);
        var pose = Sample(rate);
        Assert.InRange(Vector3.Distance(reference.Position, reference.Target), 1.7f, 2.8f);
        Assert.InRange(Vector3.Distance(reference.Position, pose.Position), 0f, 1e-4f);
        Assert.InRange(Vector3.Distance(reference.Target, pose.Target), 0f, 1e-4f);
        Assert.Equal(reference.VerticalFovRadians, pose.VerticalFovRadians, 1e-5f);
    }

    [Fact]
    public void WallBehindTheCharacterStopsTheCameraAtOnceAndItEasesBack()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        var camera = Level();
        Run(camera, 1, world);
        Assert.Equal(3.2f, camera.Pose.Position.Z, 5);

        var wall = world.AddStaticBox(new(20f, 20f, 0.4f), new(0f, 0f, 2f));
        Run(camera, 1, world);
        var blocked = camera.Pose.Position;
        Assert.InRange(blocked.Z, 1.55f, 1.6f + 1e-3f);
        for (var i = 0; i < 300; i++)
        {
            Run(camera, 1, world);
            Assert.Equal(blocked, camera.Pose.Position);
        }

        world.RemoveStatic(wall);
        Run(camera, 1, world);
        Assert.InRange(camera.Pose.Position.Z, blocked.Z, 2f);
        var previous = camera.Pose.Position.Z;
        for (var i = 0; i < 180; i++)
        {
            Run(camera, 1, world);
            Assert.InRange(camera.Pose.Position.Z, previous, 3.2f + 1e-5f);
            previous = camera.Pose.Position.Z;
        }
        Assert.Equal(3.2f, previous, 4);
    }

    [Fact]
    public void CameraStaysInsideASmallRoomWhileTurningAimingAndSwapping()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        world.AddStaticBox(new(0.4f, 8f, 4f), new(1.2f, 0f, 0f));
        world.AddStaticBox(new(0.4f, 8f, 4f), new(-1.2f, 0f, 0f));
        world.AddStaticBox(new(4f, 8f, 0.4f), new(0f, 0f, 1.2f));
        world.AddStaticBox(new(4f, 8f, 0.4f), new(0f, 0f, -1.2f));
        var camera = Level();
        // Inner faces are at 1 and the camera keeps its 0.2 radius from them.
        const float Limit = 0.8f + 2e-3f;

        for (var i = 0; i < 720; i++)
        {
            camera.Yaw = i * MathF.Tau / 360f;
            camera.Aiming = i % 90 < 45;
            if (i % 70 == 0)
                camera.SwapShoulder();
            Run(camera, 1, world);
            var eye = camera.Pose.Position;
            Assert.InRange(eye.X, -Limit, Limit);
            Assert.InRange(eye.Z, -Limit, Limit);
        }
    }

    [Fact]
    public void ShoulderSwapWhileAimingStopsAtAWallOnOneSide()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        world.AddStaticBox(new(0.4f, 8f, 20f), new(-0.55f, 0f, 0f));
        var camera = Level();
        camera.Aiming = true;
        Run(camera, 30, world);
        Assert.Equal(0.6f, camera.Pose.Position.X, 4);

        camera.SwapShoulder();
        var previous = camera.Pose.Position;
        for (var i = 0; i < 120; i++)
        {
            Run(camera, 1, world);
            var eye = camera.Pose.Position;
            Assert.InRange(eye.X, -0.15f - 2e-3f, previous.X);
            Assert.InRange(Vector3.Distance(eye, previous), 0f, 0.25f);
            Assert.Equal(1.5f, eye.Z, 4);
            previous = eye;
        }
        Assert.True(camera.IsLeftShoulder);
        Assert.InRange(previous.X, -0.152f, -0.13f);

        camera.SwapShoulder();
        Run(camera, 120, world);
        Assert.Equal(0.6f, camera.Pose.Position.X, 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MuzzleShotConvergesOnTheCrosshairAndStopsAtNearCover(bool leftShoulder)
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        world.AddStaticBox(new(20f, 20f, 1f), new(0f, 0f, -10.5f));
        var camera = Level();
        camera.Aiming = true;
        if (leftShoulder)
            camera.SwapShoulder();
        Run(camera, 120, world);
        var side = leftShoulder ? -1f : 1f;
        Assert.Equal(0.6f * side, camera.Pose.Position.X, 4);
        var muzzle = new Vector3(0.2f * side, 1.2f, -0.3f);

        ConvergedAim Aim() => ThirdPersonAim.ConvergeOnCrosshair(camera.Pose.Position, camera.Pose.Forward, muzzle,
            50f, world, null, World, 0.5f);

        var aim = Aim();
        Assert.True(aim.AimHit);
        Assert.InRange(Vector3.Distance(aim.AimPoint, new(0.6f * side, 1.55f, -10f)), 0f, 1e-3f);
        Assert.True(world.Raycast(muzzle, aim.Direction, 50f, World, out var clear));
        Assert.InRange(Vector3.Distance(clear.Position, aim.AimPoint), 0f, 1e-3f);

        // Low cover under the crosshair ray but across the muzzle line.
        world.AddStaticBox(new(4f, 1.4f, 0.2f), new(0f, 0.7f, -0.8f));
        Run(camera, 1, world);
        aim = Aim();
        Assert.Equal(-10f, aim.AimPoint.Z, 3);
        Assert.True(world.Raycast(muzzle, aim.Direction, 50f, World, out var cover));
        Assert.Equal(-0.7f, cover.Position.Z, 3);
    }

    [Fact]
    public void SteadyStateUpdatesDoNotAllocate()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        world.AddStaticBox(new(20f, 20f, 0.4f), new(0f, 0f, 2f));
        world.AddStaticBox(new(0.4f, 8f, 20f), new(-0.55f, 0f, 0f));
        var camera = Level();

        float Frames(int count)
        {
            var sum = 0f;
            for (var i = 0; i < count; i++)
            {
                camera.Aiming = i % 100 < 50;
                if (i % 130 == 0)
                    camera.SwapShoulder();
                camera.ApplyLookDelta(i % 2 == 0 ? 3f : -3f, 0f);
                camera.Update(Step, Vector3.Zero, world);
                sum += camera.GetCamera().Eye.Z;
            }
            return sum;
        }

        Frames(1000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var total = Frames(5000);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.True(float.IsFinite(total));
    }

    [Fact]
    public void ResetReturnsToExploringWithoutEasing()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        var camera = Level();
        var unprimed = camera.GetCamera();
        world.AddStaticBox(new(20f, 20f, 0.4f), new(0f, 0f, 2f));
        camera.Aiming = true;
        camera.SwapShoulder();
        for (var i = 0; i < 60; i++)
            camera.Update(Step, new(50f, 0f, 0f), world);
        var last = camera.GetCamera();

        camera.Reset();
        // A frame drawn before the next update keeps the last view instead of jumping to the world origin.
        Assert.Equal(last, camera.GetCamera());
        Assert.False(camera.Aiming);
        Assert.False(camera.IsLeftShoulder);
        Run(camera, 1);
        Assert.Equal(unprimed, camera.GetCamera());
    }

    private sealed class DefaultView : Game
    {
        public FollowCameraController View => Camera;
        protected override void Update(float deltaTime) { }
    }

    private sealed class ShooterView : Game
    {
        public OverShoulderCameraController Aim { get; } = new() { Aiming = true };
        public override Camera3D GetViewCamera() => Aim.GetCamera();
        protected override void Update(float deltaTime) => Aim.Update(deltaTime, Vector3.Zero);
    }

    [Fact]
    public void GameSubmitsTheUnchangedDefaultCameraOrTheOverride()
    {
        var renderer = new ApplicationWindowTests.NullViewportRenderer();
        var defaults = new DefaultView();
        using (var window = new GameWindow(defaults))
        {
            window.Initialize(renderer);
            window.Update(renderer, drawable: true);
            Assert.Equal((0f, -0.35f, 7f), (defaults.View.Yaw, defaults.View.Pitch, defaults.View.Distance));
            Assert.Equal(defaults.View.GetCamera(), renderer.SubmittedCamera);
            Assert.Equal(defaults.View.GetCamera(), defaults.GetViewCamera());
            Assert.InRange(Vector3.Distance(renderer.SubmittedCamera.Eye,
                new(0f, 7f * MathF.Sin(0.35f), 7f * MathF.Cos(0.35f))), 0f, 1e-5f);
        }

        var shooter = new ShooterView();
        using var shooterWindow = new GameWindow(shooter);
        shooterWindow.Initialize(renderer);
        for (var i = 0; i < 60; i++)
            shooterWindow.Step(1d / 60, Vector3.Zero);
        shooterWindow.Update(renderer, drawable: true);
        Assert.Equal(shooter.Aim.GetCamera(), renderer.SubmittedCamera);
        Assert.Equal(MathF.PI * 2f / 9f, renderer.SubmittedCamera.VerticalFovRadians, 1e-5f);
    }
}
