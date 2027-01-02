using Smoke.Camera;
using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Physics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class CameraFeedbackTests
{
    private sealed class TestCamera : ThirdPersonCameraBase
    {
        public float Reach { get; private set; } = 4;

        public void Step(float clearance, float dt) =>
            Reach = UpdateBoomReach(Reach, clearance, 8, dt);
    }

    [Fact]
    public void ShakeMovesAndTurnsTheCameraInItsOwnAxes()
    {
        // Looks along +X, so its right is +Z.
        var camera = new Camera3D(new(1f, 2f, 3f), new(5f, 2f, 3f), Vector3.UnitY, 1f, 0.1f, 100f);
        Assert.Equal(camera, default(CameraShakeOffset).Apply(camera));
        var moved = new CameraShakeOffset(new(0.1f, 0.2f, 0.3f), 0f, 0f, 0f).Apply(camera);
        Assert.True(Vector3.Distance(moved.Eye, new(1.3f, 2.2f, 3.1f)) < 1e-5f);
        Assert.True(Vector3.Distance(moved.Target - moved.Eye, new(4f, 0f, 0f)) < 1e-5f);
        Assert.True(Forward(new(default, 0.1f, 0f, 0f)).Y > 0.05f);
        Assert.True(Forward(new(default, 0f, 0.1f, 0f)).Z < -0.05f);
        new CameraShakeOffset(default, 0f, 0f, 0.1f).Apply(camera).ComputeBasis(out _, out var up, out var ahead);
        Assert.True(up.Z > 0.05f && Vector3.Distance(ahead, Vector3.UnitX) < 1e-5f);

        Vector3 Forward(CameraShakeOffset shake)
        {
            shake.Apply(camera).ComputeBasis(out _, out _, out var forward);
            return forward;
        }
    }

    [Fact]
    public void ObstructionShortensBoomImmediatelyAndExtensionDoesNotOvershoot()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        world.AddStaticBox(new(2, 2, .4f), new(0, 0, 2));
        var camera = new TestCamera();
        var offset = Vector3.UnitZ * camera.Reach;
        Assert.True(world.SweepSphere(default, .15f, offset, CollisionLayer.All, out var fraction));
        camera.Step(fraction * offset.Length(), 0);
        Assert.InRange(camera.Reach, 1.63f, 1.66f);

        for (int i = 0; i < 120; i++)
        {
            var previous = camera.Reach;
            camera.Step(4, 1f / 60);
            Assert.InRange(camera.Reach, previous, 4);
        }
        Assert.Equal(4, camera.Reach, 4);
        camera.ApplyZoomDelta(-100);
        Assert.Equal(camera.MinDistance, camera.Distance);
        camera.ApplyLookDelta(0, 1000);
        Assert.Equal(camera.MaxPitch, camera.Pitch);
    }

    [Fact]
    public void CameraImpulsesAccumulateAndDecayAfterBufferGrowth()
    {
        var bus = new GameEventBus();
        bus.Reserve<CameraImpulseEvent>(1);
        bus.Publish(new CameraImpulseEvent(.3f, .2f));
        Assert.False(bus.TryPublish(new CameraImpulseEvent(.3f, 1)));
        bus.Publish(new CameraImpulseEvent(.3f, .4f));
        var shake = new CameraTrauma { DecayRate = 2 };
        foreach (var pulse in bus.Read<CameraImpulseEvent>())
            shake.AddTrauma(pulse.Intensity);

        Assert.Equal(.6f, shake.Trauma, 5);
        shake.Step(.31f);
        Assert.Equal(0, shake.Trauma);
    }
}
