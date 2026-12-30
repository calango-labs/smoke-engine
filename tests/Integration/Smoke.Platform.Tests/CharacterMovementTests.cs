using Smoke.Animation;
using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Physics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class CharacterMovementTests(ITestOutputHelper output)
{
    [Fact]
    public void GroundInputPreservesAnalogRadiusAndLimitsDiagonals()
    {
        var turn = MathF.PI / 2;
        Assert.True(Vector2.Distance(new(-.4f, 0), Camera3D.ProjectGroundMovement(new(0, .4f), turn)) < 1e-6f);
        Assert.Equal(1, Camera3D.ProjectGroundMovement(Vector2.One, turn).Length(), 5);
    }

    [Fact]
    public void RootDeltaIsAppliedOnceAndCanBeRefusedByCollision()
    {
        var skeleton = new Skeleton(["root"], [-1], [JointTransform.Identity], [Matrix4x4.Identity]);
        var track = new AnimationTrack(0, AnimationPath.Translation, AnimationInterpolation.Linear,
            [0, 1], [Vector4.Zero, new(0, 0, 2, 0)]);
        var clip = new AnimationClip("stride", 1, [track]);
        var delta = RootMotionExtractor.SampleDelta(skeleton, clip, 0, 0, .5f, false, [], []);
        Assert.Equal(Vector3.UnitZ, delta.TranslationDelta);
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        world.AddStaticBox(new(3, 3, .2f), new(0, 1, 1.7f));
        using var body = new CharacterController(world, new(), default);
        Assert.True(body.TryMoveAlong(body.State.Position + delta.TranslationDelta, .5f));
        Assert.False(body.TryMoveAlong(body.State.Position + delta.TranslationDelta, .5f));
        Assert.Equal(Vector3.UnitZ, body.State.Position);
    }

    [Fact]
    public void WarmPathsAllocateNoManagedMemory()
    {
        using var builder = new GameHostBuilder();
        using var host = builder.Build();
        host.Initialize();
        Measure("Empty", () => host.StepFrame(1d / 60));

        using var world = new PhysicsWorld(new(0, -10, 0), workerThreadCount: 1);
        world.AddStaticBox(new(10, 1, 10), new(0, -.5f, 0));
        using var body = new CharacterController(world, new() { EnableCharacterContacts = true }, default);
        Measure("Resize and step", () =>
        {
            body.TrySetHeight(body.Height == 1.1f ? 1.8f : 1.1f);
            body.Step(default, 1f / 60);
        });

        void Measure(string label, Action action)
        {
            const int count = 10000;
            for (int i = 0; i < 20000; i++) action();
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < count; i++) action();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
            output.WriteLine($"{label} {bytes} B, {elapsed.TotalMilliseconds:F3} ms per {count}");
            Assert.Equal(0, bytes);
        }
    }
}
