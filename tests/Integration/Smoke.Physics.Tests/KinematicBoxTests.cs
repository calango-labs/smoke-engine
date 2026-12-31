using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class KinematicBoxTests
{
    private const float StepSeconds = 1f / 60;

    [Fact]
    public void DrivenBoxReachesEachTargetAndIgnoresGravityAndContacts()
    {
        using var world = new PhysicsWorld(new(0, -9.81f, 0), workerThreadCount: 1);
        var start = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.3f);
        var box = world.AddKinematicBox(new(4, 1, 4), new(0, 5, 0), start);
        world.AddDynamicBox(Vector3.One, new(0, 6, 0), 500);
        Assert.True(world.IsBodyKinematic(box));
        Assert.Equal(new PhysicsBodyState(new(0, 5, 0), start, Vector3.Zero, Vector3.Zero), world.GetBodyState(box));
        for (var step = 1; step <= 120; step++)
        {
            var position = new Vector3(step * 0.02f, 5 + step * 0.01f, 0);
            var orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.3f + step * 0.01f);
            world.DriveKinematicBody(box, position, orientation, StepSeconds);
            world.Step(StepSeconds);
            var state = world.GetBodyState(box);
            Assert.True(Vector3.Distance(position, state.Position) < 1e-4f, $"step {step}: {state}");
            Assert.True(MathF.Abs(Quaternion.Dot(orientation, state.Orientation)) > 0.99999f, $"step {step}: {state}");
        }
    }

    [Fact]
    public void SlowlyDrivenBoxNeverStallsAndWakesAfterResting()
    {
        using var world = new PhysicsWorld(new(0, -9.81f, 0), workerThreadCount: 1);
        var box = world.AddKinematicBox(Vector3.One, Vector3.Zero, Quaternion.Identity);
        for (var step = 0; step < 200; step++)
            world.Step(StepSeconds);
        for (var step = 1; step <= 300; step++)
        {
            world.DriveKinematicBody(box, new(step * 0.0005f, 0, 0), Quaternion.Identity, StepSeconds);
            world.Step(StepSeconds);
            Assert.Equal(step * 0.0005f, world.GetBodyState(box).Position.X, 1e-5f);
        }
    }

    [Fact]
    public void FilterDefaultsToMovingGeometryAndCanBeReplaced()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        world.AddKinematicBox(Vector3.One, Vector3.Zero, Quaternion.Identity);
        world.AddKinematicBox(Vector3.One, new(10, 0, 0), Quaternion.Identity, CollisionFilter.DefaultStatic);
        Assert.True(Hits(0, CollisionLayer.WorldDynamic));
        Assert.False(Hits(0, CollisionLayer.WorldStatic));
        Assert.True(Hits(10, CollisionLayer.WorldStatic));

        bool Hits(float x, CollisionLayer layers) => world.Raycast(new(x, 5, 0), -Vector3.UnitY, 10, layers, out _);
    }

    [Fact]
    public void InvalidArgumentsAreRejected()
    {
        var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => world.AddKinematicBox(new(1, 0, 1), Vector3.Zero, Quaternion.Identity));
        Assert.Throws<ArgumentException>(() => world.AddKinematicBox(Vector3.One, new(float.NaN, 0, 0), Quaternion.Identity));
        Assert.Throws<ArgumentException>(() => world.AddKinematicBox(Vector3.One, Vector3.Zero, default));
        world.Dispose();
        Assert.Throws<ObjectDisposedException>(() => world.AddKinematicBox(Vector3.One, Vector3.Zero, Quaternion.Identity));
    }
}
