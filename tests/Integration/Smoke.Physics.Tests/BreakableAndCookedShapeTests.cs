using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class BreakableAndCookedShapeTests
{
    [Fact]
    public void BreakableConstraintHoldsUnderMildForceAndBreaksWhenThresholdExceeded()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        var floor = world.AddStaticBox(new Vector3(20f, 1f, 20f), new Vector3(0f, -0.5f, 0f));
        Assert.True(floor.IsValid);

        var bodyA = world.AddDynamicBox(Vector3.One, new Vector3(0f, 2f, 0f), mass: 100f);
        var bodyB = world.AddDynamicBox(Vector3.One, new Vector3(1.2f, 2f, 0f), mass: 10f);
        var constraint = world.AddBallSocketConstraint(
            bodyA,
            bodyB,
            new Vector3(0.6f, 0f, 0f),
            new Vector3(-0.6f, 0f, 0f),
            new JointSpringSettings(6f, 0.5f));

        world.RegisterBreakableConstraint(
            constraint,
            bodyA,
            bodyB,
            new Vector3(0.6f, 0f, 0f),
            new Vector3(-0.6f, 0f, 0f),
            breakDistance: 0.35f,
            breakRelativeSpeed: 6f);

        Span<PhysicsConstraintId> broken = stackalloc PhysicsConstraintId[4];
        for (var i = 0; i < 20; i++)
        {
            world.Step(1f / 60f);
            Assert.Equal(0, world.EvaluateBreakableConstraints(broken));
        }
        Assert.Equal(1, world.BreakableConstraintCount);

        // Apply strong separation velocity to exceed breakRelativeSpeed
        world.SetBodyVelocity(bodyB, new Vector3(25f, 0f, 0f), Vector3.Zero);
        world.Step(1f / 60f);
        var brokenCount = world.EvaluateBreakableConstraints(broken);

        Assert.Equal(1, brokenCount);
        Assert.Equal(constraint, broken[0]);
        Assert.Equal(0, world.BreakableConstraintCount);
        Assert.Throws<ArgumentException>(() => world.RemoveConstraint(constraint));
    }

    [Fact]
    public void BreakableConstraintEvaluationAllocatesZeroBytesInSteadyState()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        var bodyA = world.AddDynamicBox(Vector3.One, new Vector3(-2f, 0f, 0f), mass: 5f);
        var bodyB = world.AddDynamicBox(Vector3.One, new Vector3(2f, 0f, 0f), mass: 5f);
        var constraint = world.AddBallSocketConstraint(bodyA, bodyB, new Vector3(2f, 0f, 0f), new Vector3(-2f, 0f, 0f));
        world.RegisterBreakableConstraint(constraint, bodyA, bodyB, new Vector3(2f, 0f, 0f), new Vector3(-2f, 0f, 0f), 1.0f, 100f);

        Span<PhysicsConstraintId> broken = stackalloc PhysicsConstraintId[4];
        for (var i = 0; i < 10; i++)
        {
            world.Step(1f / 60f);
            _ = world.EvaluateBreakableConstraints(broken);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
            _ = world.EvaluateBreakableConstraints(broken);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void CookedCollisionShapeRoundTripsAndSupportsCompoundStaticCollisions()
    {
        ReadOnlySpan<CookedChildShape> children =
        [
            new CookedChildShape(CookedShapeKind.Box, new Vector3(0f, 0.5f, 0f), Quaternion.Identity, new Vector3(6f, 1f, 6f)),
            new CookedChildShape(CookedShapeKind.Capsule, new Vector3(2.5f, 1.5f, 0f), Quaternion.Identity, new Vector3(0.4f, 1.0f, 0f)),
            new CookedChildShape(CookedShapeKind.Sphere, new Vector3(-2.5f, 1.25f, 0f), Quaternion.Identity, new Vector3(0.5f, 0f, 0f))
        ];
        var original = CookedCollisionShape.CreateCompound(children);

        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            original.Write(writer);

        ms.Position = 0;
        CookedCollisionShape loaded;
        using (var reader = new BinaryReader(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            loaded = CookedCollisionShape.Read(reader);

        Assert.Equal(CookedShapeKind.Compound, loaded.Kind);
        Assert.Equal(3, loaded.Children.Length);
        Assert.Equal(new Vector3(6f, 1f, 6f), loaded.Children[0].Dimensions);

        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        var staticCompound = world.AddCookedStatic(loaded, Vector3.Zero, Quaternion.Identity);
        Assert.True(staticCompound.IsValid);

        var ball = world.AddDynamicSphere(0.5f, new Vector3(0f, 4f, 0f), mass: 2f);
        for (var i = 0; i < 120; i++)
            world.Step(1f / 60f);

        var state = world.GetBodyState(ball);
        // Box top is at Y = 0.5 + 0.5 = 1.0; ball radius = 0.5 -> rests around Y = 1.5
        Assert.InRange(state.Position.Y, 1.35f, 1.65f);

        world.RemoveStatic(staticCompound);
    }
}
