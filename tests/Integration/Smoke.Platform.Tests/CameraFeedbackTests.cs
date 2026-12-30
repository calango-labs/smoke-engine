using Smoke.Camera;
using Smoke.Hosting;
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
