using System.Collections.Concurrent;
using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class ContinuousCollisionTests
{
    private const float StepSeconds = 1f / 60f;
    private const int StartCount = 12;
    private static readonly float[] s_sizes = [0.05f, 0.1f, 0.3f];
    private static readonly float[] s_speeds = [10f, 30f, 60f, 100f, 140f, 200f, 400f];
    private static readonly float[] s_thicknesses = [0.01f, 0.05f, 0.1f, 0.3f];

    public enum BodyShape { Sphere, Box, Capsule }

    public enum WallShape { Box, Mesh }

    [Theory]
    [InlineData(BodyShape.Sphere, WallShape.Box, false)]
    [InlineData(BodyShape.Box, WallShape.Box, false)]
    [InlineData(BodyShape.Capsule, WallShape.Box, false)]
    [InlineData(BodyShape.Box, WallShape.Box, true)]
    [InlineData(BodyShape.Capsule, WallShape.Box, true)]
    [InlineData(BodyShape.Sphere, WallShape.Mesh, false)]
    [InlineData(BodyShape.Box, WallShape.Mesh, false)]
    [InlineData(BodyShape.Capsule, WallShape.Mesh, false)]
    public void FastBodiesDoNotCrossThinWalls(BodyShape shape, WallShape wall, bool tilted)
    {
        var shots = from size in s_sizes
                    from speed in s_speeds
                    from thickness in s_thicknesses
                    from start in Enumerable.Range(0, StartCount)
                    select new Shot(shape, wall, tilted, size, speed, thickness, start);
        var crossed = new ConcurrentBag<Shot>();
        Parallel.ForEach(shots, shot =>
        {
            if (Crosses(shot))
                crossed.Add(shot);
        });

        Assert.Empty(crossed);
    }

    [Fact]
    public void FastBodyPassingBesideAnObstacleKeepsItsVelocity()
    {
        for (var start = 0; start < StartCount; start++)
        {
            using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
            world.AddStaticBox(Vector3.One, Vector3.Zero);
            var body = world.AddDynamicSphere(0.05f, new Vector3(-3f - start * 0.15f, 0.65f, 0f), 1f, continuousCollision: true);
            var velocity = new Vector3(100f, 0f, 0f);
            world.SetLinearVelocity(body, velocity);

            for (var step = 0; step < 8; step++)
                world.Step(StepSeconds);

            Assert.Equal(velocity, world.GetBodyState(body).LinearVelocity);
        }
    }

    private static bool Crosses(Shot shot)
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        var wallSize = new Vector3(shot.Thickness, 6f, 6f);
        if (shot.Wall == WallShape.Box)
            world.AddStaticBox(wallSize, Vector3.Zero);
        else
            AddMeshBox(world, wallSize);

        // Each start shifts the body by a fraction of its displacement per step, so steps end at different distances.
        var distance = 1.5f + shot.Size + shot.Speed * StepSeconds * shot.Start / StartCount;
        var position = new Vector3(-distance, 0.03f, 0.02f);
        var orientation = shot.Tilted
            ? Quaternion.Normalize(new Quaternion(0.2f * shot.Start, 0.3f, 0.1f, 1f))
            : Quaternion.Identity;
        var body = shot.Shape switch
        {
            BodyShape.Sphere => world.AddDynamicSphere(shot.Size * 0.5f, position, 1f, continuousCollision: true),
            BodyShape.Box => world.AddDynamicBox(new Vector3(shot.Size), position, orientation, 1f, continuousCollision: true),
            _ => world.AddDynamicCapsule(shot.Size * 0.5f, shot.Size, position, orientation, 1f, continuousCollision: true),
        };
        world.SetLinearVelocity(body, new Vector3(shot.Speed, 0f, 0f));

        var steps = (int)(distance / (shot.Speed * StepSeconds)) + 12;
        for (var step = 0; step < steps; step++)
        {
            world.Step(StepSeconds);
            if (world.GetBodyState(body).Position.X > 0f)
                return true;
        }

        return false;
    }

    private static void AddMeshBox(PhysicsWorld world, Vector3 size)
    {
        var half = size * 0.5f;
        var vertices = new Vector3[8];
        for (var i = 0; i < vertices.Length; i++)
        {
            vertices[i] = new Vector3(
                (i & 1) == 0 ? -half.X : half.X,
                (i & 2) == 0 ? -half.Y : half.Y,
                (i & 4) == 0 ? -half.Z : half.Z);
        }

        uint[] indices =
        [
            0, 4, 2, 2, 4, 6, 1, 3, 5, 3, 7, 5, 0, 1, 4, 1, 5, 4,
            2, 6, 3, 3, 6, 7, 0, 2, 1, 1, 2, 3, 4, 5, 6, 5, 7, 6,
        ];
        world.AddStaticMesh(vertices, indices, Vector3.Zero, Quaternion.Identity);
    }

    private sealed record Shot(BodyShape Shape, WallShape Wall, bool Tilted, float Size, float Speed, float Thickness, int Start);
}
