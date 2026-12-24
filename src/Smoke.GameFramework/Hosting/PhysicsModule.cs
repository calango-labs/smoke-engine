using Smoke.Physics;

namespace Smoke.Hosting;

/// <summary>Queries borrow the world. Dynamics explicitly opt into one integration per fixed tick.</summary>
public static class PhysicsModule
{
    public static GameHostBuilder AddCollisionQueries(this GameHostBuilder builder, ICollisionQueries queries) =>
        builder.UseService(queries).UseService<IRaycastSource>(queries);

    public static GameHostBuilder AddPhysics(this GameHostBuilder builder, PhysicsWorld world) =>
        builder.AddCollisionQueries(world)
            .UseService<IPhysicsReadView>(world)
            .UseService(world)
            .TryAddSubsystem(new PhysicsStepSubsystem());
}

public sealed partial class PhysicsStepSubsystem : GameSubsystem
{
    private PhysicsWorld.PhysicsStepController? _controller;
    public ulong StepCount { get; private set; }
    protected override void OnInitialize()
    {
        var world = Services.GetRequired<PhysicsWorld>();
        if (!ReferenceEquals(world, Services.GetRequired<IPhysicsReadView>()) ||
            !ReferenceEquals(world, Services.GetRequired<ICollisionQueries>()) ||
            !ReferenceEquals(world, Services.GetRequired<IRaycastSource>()))
            throw new InvalidOperationException("Physics stepping and collision queries must use the same world.");
        _controller = world.AcquireStepController();
    }

    protected override void OnShutdown() => _controller?.Dispose();

    protected override void OnFixedUpdate(in FixedStepContext step)
    {
        _controller!.Step(step.StepSecondsF);
        StepCount++;
    }
}
