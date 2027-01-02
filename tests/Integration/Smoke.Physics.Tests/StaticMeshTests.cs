using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class StaticMeshTests
{
    private const float Dt = 1f / 60f;
    private const uint Road = 1;
    private const uint Verge = 2;

    private static PhysicsWorld CreateWorld(int workers = 1) => new(new Vector3(0f, -9.81f, 0f), workerThreadCount: workers);

    /// <summary>A level quad facing +Y, wound as an engine render mesh.</summary>
    private static (Vector3[] Vertices, uint[] Indices) Quad(float halfWidth, float minZ, float maxZ) =>
        ([new(-halfWidth, 0f, maxZ), new(halfWidth, 0f, maxZ), new(halfWidth, 0f, minZ), new(-halfWidth, 0f, minZ)],
         [0, 1, 2, 0, 2, 3]);

    private static PhysicsStaticId AddQuad(PhysicsWorld world, float halfWidth, float minZ, float maxZ,
        Vector3 position = default, Quaternion? orientation = null, uint surfaceTag = 0)
    {
        var (vertices, indices) = Quad(halfWidth, minZ, maxZ);
        return world.AddStaticMesh(vertices, indices, position, orientation ?? Quaternion.Identity, surfaceTag: surfaceTag);
    }

    /// <summary>A vertical loop of radius <paramref name="radius"/> around the X axis, solid on the inside.</summary>
    private static (Vector3[] Vertices, uint[] Indices) Loop(float radius, int segments)
    {
        var vertices = new Vector3[(segments + 1) * 2];
        var indices = new uint[segments * 6];
        for (var i = 0; i <= segments; i++)
        {
            var angle = MathF.Tau * i / segments;
            var point = new Vector3(0f, -MathF.Cos(angle) * radius, -MathF.Sin(angle) * radius);
            vertices[i * 2] = point - 2f * Vector3.UnitX;
            vertices[i * 2 + 1] = point + 2f * Vector3.UnitX;
        }
        for (var i = 0; i < segments; i++)
        {
            var v = (uint)(i * 2);
            new[] { v, v + 1, v + 3, v, v + 3, v + 2 }.CopyTo(indices, i * 6);
        }
        return (vertices, indices);
    }

    [Fact]
    public void RaycastReportsBankedNormalAndTagFromTheFrontOnly()
    {
        using var world = CreateWorld();
        var bank = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.6f);
        var position = new Vector3(3f, 2f, -4f);
        AddQuad(world, 4f, -4f, 4f, position, bank, Road);
        var normal = Vector3.Transform(Vector3.UnitY, bank);

        Assert.True(world.Raycast(position + 5f * normal, -normal, 10f, out var hit));
        Assert.Equal(5f, hit.Distance, 3);
        Assert.True(Vector3.Distance(normal, hit.Normal) < 1e-4f, $"normal {hit.Normal}");
        Assert.Equal(Road, hit.SurfaceTag);
        // One-sided: the underside lets rays through.
        Assert.False(world.Raycast(position - 5f * normal, normal, 10f, out _));
    }

    [Fact]
    public void LoopCollidesOnItsInsideIncludingTheOverhang()
    {
        using var world = CreateWorld();
        var (vertices, indices) = Loop(5f, 64);
        world.AddStaticMesh(vertices, indices, Vector3.Zero, Quaternion.Identity);

        for (var i = 0; i < 16; i++)
        {
            var angle = MathF.Tau * (i + 0.3f) / 16;
            var direction = new Vector3(0f, -MathF.Cos(angle), -MathF.Sin(angle));
            Assert.True(world.Raycast(Vector3.Zero, direction, 10f, out var hit));
            Assert.InRange(hit.Distance, 4.95f, 5.001f);
            Assert.True(Vector3.Dot(hit.Normal, direction) < -0.99f);
            Assert.Equal(1f, hit.Normal.Length(), 4);
        }
        // From outside the near wall is a back face, so the ray reaches the inside of the far wall.
        Assert.True(world.Raycast(new Vector3(0f, 0f, 8f), -Vector3.UnitZ, 20f, out var through));
        Assert.InRange(through.Position.Z, -5.001f, -4.95f);
    }

    [Fact]
    public void BodiesRestOnMeshAndSweepsAndOverlapsUseItsPose()
    {
        using var world = CreateWorld();
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        // Rotated a quarter turn, the 2 m by 20 m strip runs along X.
        AddQuad(world, 1f, -10f, 10f, new Vector3(0f, 1f, 0f), turn);
        var body = world.AddDynamicBox(new Vector3(1f), new Vector3(8f, 3f, 0f), 10f);
        for (var i = 0; i < 180; i++)
            world.Step(Dt);
        Assert.InRange(world.GetBodyState(body).Position.Y, 1.45f, 1.55f);
        world.RemoveBody(body);

        Assert.True(world.SweepSphere(new Vector3(-8f, 3f, 0f), 0.5f, new Vector3(0f, -4f, 0f), CollisionLayer.All, out var fraction));
        Assert.Equal(1.5f / 4f, fraction, 2);
        Assert.False(world.SweepSphere(new Vector3(0f, 3f, 8f), 0.5f, new Vector3(0f, -4f, 0f), CollisionLayer.All, out _));
        Assert.True(world.CheckSphereOverlap(new Vector3(-8f, 1.2f, 0f), 0.5f));
        Assert.True(world.CheckBoxOverlap(new Vector3(8f, 1f, 0f), new Vector3(0.5f), Quaternion.Identity));
        Assert.False(world.CheckCapsuleOverlap(new Vector3(0f, 1f, 8f), 0.3f, 0.5f));

        var visitor = new TriangleCollector();
        world.VisitColliderGeometry(visitor, new Vector3(9f, 1f, 0f), 1f, 1f);
        Assert.NotEmpty(visitor.Points);
        Assert.All(visitor.Points, p =>
        {
            Assert.Equal(10f, MathF.Abs(p.X), 3);
            Assert.Equal(1f, p.Y, 3);
            Assert.Equal(1f, MathF.Abs(p.Z), 3);
        });
    }

    [Fact]
    public void SweepHitReportsTag()
    {
        using var world = CreateWorld();
        AddQuad(world, 5f, -5f, 5f, surfaceTag: Verge);
        Assert.True(world.SweepSphere(new Vector3(0f, 2f, 0f), 0.5f, new Vector3(0f, -4f, 0f), CollisionLayer.All,
            ignoredCharacter: null, out var hit));
        Assert.Equal(Verge, hit.SurfaceTag);
    }

    [Fact]
    public void TagsFollowStaticLifetimeAndUntaggedHitsReportZero()
    {
        using var world = CreateWorld();
        var box = world.AddStaticBox(new Vector3(2f), Vector3.Zero);
        var other = world.AddStaticBox(new Vector3(2f), new Vector3(5f, 0f, 0f));
        uint TagAt(float x)
        {
            Assert.True(world.Raycast(new Vector3(x, 5f, 0f), -Vector3.UnitY, 10f, out var hit));
            return hit.SurfaceTag;
        }

        Assert.Equal(0u, TagAt(0f));
        world.SetStaticSurfaceTag(box, Road);
        Assert.Equal(Road, TagAt(0f));
        Assert.Equal(0u, TagAt(5f));
        world.SetStaticSurfaceTag(other, Verge);
        world.SetStaticSurfaceTag(box, 0);
        Assert.Equal(0u, TagAt(0f));
        Assert.Equal(Verge, TagAt(5f));

        world.RemoveStatic(other);
        Assert.Throws<ArgumentException>(() => world.SetStaticSurfaceTag(other, Road));
        world.AddStaticBox(new Vector3(2f), new Vector3(5f, 0f, 0f));
        Assert.Equal(0u, TagAt(5f));

        world.AddDynamicBox(new Vector3(1f), new Vector3(0f, 3f, 0f), 1f);
        Assert.Equal(0u, TagAt(0f));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void BatchMatchesSingleRaycastsWithoutAllocating(int workers)
    {
        using var world = CreateWorld(workers);
        AddQuad(world, 10f, -10f, 0f, surfaceTag: Road);
        AddQuad(world, 10f, 0f, 10f);
        var rays = new PhysicsWorld.RayInput[600];
        for (var i = 0; i < rays.Length; i++)
            rays[i] = new(new Vector3(0.1f, 2f, -12f + i * 0.04f), -Vector3.UnitY, 5f, CollisionLayer.All);
        var hits = new PhysicsRayHit[rays.Length];
        var mask = new bool[rays.Length];
        world.RaycastBatch(rays, hits, mask);

        for (var i = 0; i < rays.Length; i++)
        {
            var found = world.Raycast(rays[i].Origin, rays[i].Direction, 5f, CollisionLayer.All, out var single);
            Assert.Equal(found, mask[i]);
            Assert.Equal(single, hits[i]);
        }
        Assert.Contains(hits, h => h.SurfaceTag == Road);

        for (var i = 0; i < 3; i++)
            world.RaycastBatch(rays, hits, mask);
        // On a busy machine something allocates once on this thread. A cast that allocates does so in every round.
        var allocated = long.MaxValue;
        for (var round = 0; round < 3 && allocated > 0; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++)
            {
                world.RaycastBatch(rays, hits, mask);
                world.Raycast(new Vector3(0f, 2f, -5f), -Vector3.UnitY, 5f, out _);
            }
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void InvalidInputThrowsAndDegenerateTrianglesAreDropped()
    {
        using var world = CreateWorld();
        var (vertices, indices) = Quad(1f, -1f, 1f);
        void Add(Vector3[] v, uint[] i) => world.AddStaticMesh(v, i, Vector3.Zero, Quaternion.Identity);

        Assert.Throws<ArgumentException>(() => Add(vertices, []));
        Assert.Throws<ArgumentException>(() => Add(vertices, [0, 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Add(vertices, [0, 1, 4]));
        Assert.Throws<ArgumentException>(() => Add([.. vertices, new Vector3(float.NaN, 0f, 0f)], indices));
        Assert.Throws<ArgumentException>(() => Add(vertices, [0, 0, 1]));
        Assert.Throws<ArgumentException>(() => world.AddStaticMesh(vertices, indices, Vector3.Zero, default));
        Assert.False(world.Raycast(new Vector3(0f, 2f, 0f), -Vector3.UnitY, 5f, out _));

        Add(vertices, [0, 0, 1, .. indices]);
        Assert.True(world.Raycast(new Vector3(0.3f, 2f, 0.1f), -Vector3.UnitY, 5f, out var hit));
        Assert.Equal(Vector3.UnitY, hit.Normal);
    }

    [Fact]
    public void RepeatedAddAndRemoveReusesPoolMemory()
    {
        using var world = CreateWorld();
        var (vertices, indices) = Loop(5f, 2000);
        void Cycle() => world.RemoveStatic(world.AddStaticMesh(vertices, indices, Vector3.Zero, Quaternion.Identity));

        for (var i = 0; i < 4; i++)
            Cycle();
        var bytes = world.ShapePoolBytes;
        for (var i = 0; i < 500; i++)
            Cycle();
        Assert.Equal(bytes, world.ShapePoolBytes);
    }

    [Fact]
    public void VehicleDrivesAcrossTaggedSurfaces()
    {
        using var world = CreateWorld();
        AddQuad(world, 6f, 0f, 30f, surfaceTag: Road);
        AddQuad(world, 6f, -60f, 0f, surfaceTag: Verge);
        using var vehicle = new VehicleController(world, new Vector3(0f, 1.2f, 8f), Quaternion.Identity);
        void Drive(float throttle)
        {
            vehicle.ApplyForces(new VehicleInput(throttle, 0f), Dt);
            world.Step(Dt);
            vehicle.RefreshState();
        }

        for (var i = 0; i < 60; i++)
            Drive(0f);
        Assert.Equal(VehicleController.WheelCount, vehicle.State.GroundedWheelCount);
        for (var wheel = 0; wheel < VehicleController.WheelCount; wheel++)
            Assert.Equal(Road, vehicle.State.Wheels[wheel].SurfaceTag);

        var crossedSeamGrounded = true;
        for (var i = 0; i < 600 && vehicle.State.Position.Z > -10f; i++)
        {
            Drive(0.6f);
            crossedSeamGrounded &= vehicle.State.GroundedWheelCount == VehicleController.WheelCount;
        }
        Assert.True(crossedSeamGrounded);
        Assert.True(vehicle.State.Position.Z <= -10f);
        for (var wheel = 0; wheel < VehicleController.WheelCount; wheel++)
            Assert.Equal(Verge, vehicle.State.Wheels[wheel].SurfaceTag);
    }

    private sealed class TriangleCollector : IColliderGeometryVisitor
    {
        public List<Vector3> Points { get; } = [];
        public void Box(Vector3 center, Quaternion orientation, Vector3 halfSize, bool isStatic, bool isTrigger) { }
        public void Capsule(Vector3 center, Quaternion orientation, float radius, float halfLength, bool isCharacter) { }
        public void Sphere(Vector3 center, float radius) { }
        public void TerrainTriangle(Vector3 a, Vector3 b, Vector3 c) => Points.AddRange([a, b, c]);
    }
}
