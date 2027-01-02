using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class ColliderGeometryTests
{
    [Fact]
    public void SnapshotUsesLiveOrientedShapesAndDoesNotAllocate()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.6f);
        var box = world.AddStaticBox(new Vector3(2f, 4f, 6f), Vector3.Zero, rotation);
        using var character = new CharacterController(world, new CharacterControllerSettings
        {
            Radius = 0.35f,
            Height = 1.8f,
            EnableCharacterContacts = true
        }, Vector3.Zero);
        character.Teleport(new Vector3(1f, 2f, 3f));
        var visitor = new Visitor();
        world.VisitColliderGeometry(visitor, Vector3.Zero, 10f, 10f);

        var startBytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            world.VisitColliderGeometry(visitor, Vector3.Zero, 10f, 10f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - startBytes);
        Assert.Equal(1001, visitor.Boxes);
        Assert.Equal(new Vector3(1f, 2f, 3f), visitor.HalfSize);
        Assert.True(MathF.Abs(Quaternion.Dot(rotation, visitor.Orientation)) > 0.99999f);
        Assert.Equal(new Vector3(1f, 2.9f, 3f), visitor.CapsuleCenter);
        Assert.Equal(0.35f, visitor.Radius);
        Assert.Equal(0.55f, visitor.HalfLength, 5);

        world.RemoveStatic(box);
        world.VisitColliderGeometry(visitor, Vector3.Zero, 10f, 10f);
        Assert.Equal(1001, visitor.Boxes);
    }

    [Fact]
    public void CompoundBodiesShowEachPart()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        world.AddDynamicCompoundBox([(Vector3.One, new(-1f, 0f, 0f), 1f), (Vector3.One, new(1f, 0f, 0f), 1f)], Vector3.Zero, Quaternion.Identity);
        var visitor = new Visitor();
        world.VisitColliderGeometry(visitor, Vector3.Zero, 10f, 10f);
        Assert.Equal(2, visitor.Boxes);
    }

    private sealed class Contacts : IContactVisitor
    {
        public readonly List<(Vector3 Point, Vector3 Normal, float Depth)> All = new(64);
        public void Contact(Vector3 point, Vector3 normal, float depth) => All.Add((point, normal, depth));
    }

    [Fact]
    public void ContactsAreReadOncePerPairWithoutAllocating()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new(20f, 1f, 20f), new(0f, -0.5f, 0f));
        world.AddDynamicBox(Vector3.One, new(0f, 0.5f, 0f), 10f);
        world.AddDynamicBox(Vector3.One, new(0f, 1.5f, 0f), 10f);
        for (var i = 0; i < 30; i++)
            world.Step(1f / 60f);

        var contacts = new Contacts();
        world.VisitContacts(contacts, Vector3.Zero, 10f);
        Assert.Equal(8, contacts.All.Count);
        Assert.Equal(4, contacts.All.Count(static c => MathF.Abs(c.Point.Y) < 0.05f));
        Assert.Equal(4, contacts.All.Count(static c => MathF.Abs(c.Point.Y - 1f) < 0.05f));
        Assert.All(contacts.All, static c => Assert.InRange(MathF.Abs(c.Normal.Y), 0.99f, 1.01f));
        Assert.All(contacts.All, static c => Assert.InRange(MathF.Abs(c.Point.X), 0.4f, 0.6f));

        contacts.All.Clear();
        world.VisitContacts(contacts, new(100f, 0f, 0f), 10f);
        Assert.Empty(contacts.All);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            contacts.All.Clear();
            world.VisitContacts(contacts, Vector3.Zero, 10f);
        }
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

        // Bodies at rest keep their contacts.
        for (var i = 0; i < 300; i++)
            world.Step(1f / 60f);
        contacts.All.Clear();
        world.VisitContacts(contacts, Vector3.Zero, 10f);
        Assert.Equal(8, contacts.All.Count);
    }

    [Fact]
    public void ReadingContactsLeavesTheVehicleEventsForTheGame()
    {
        Assert.Equal(Crash(read: false), Crash(read: true));

        static (int Events, float Speed, Vector3 Position) Crash(bool read)
        {
            using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
            world.AddStaticBox(new(100f, 1f, 100f), new(0f, -0.5f, 0f));
            world.AddStaticBox(new(6f, 2f, 1f), new(0f, 1f, -8f));
            using var vehicle = new VehicleController(world, new(0f, 0.9f, 0f), Quaternion.Identity);
            vehicle.EnableContactTracking();
            var seen = new Contacts();
            var contacts = new VehicleContact[24];
            var count = 0;
            var fastest = 0f;
            for (var i = 0; i < 180; i++)
            {
                vehicle.ApplyForces(new VehicleInput(1f, 0f), 1f / 60f);
                world.Step(1f / 60f);
                vehicle.RefreshState();
                if (read)
                    world.VisitContacts(seen, Vector3.Zero, 20f);
                var drained = vehicle.DrainContacts(contacts);
                count += drained;
                for (var j = 0; j < drained; j++)
                    fastest = MathF.Max(fastest, contacts[j].ClosingSpeed);
            }
            Assert.Equal(read, seen.All.Count > 0);
            Assert.True(count > 0);
            return (count, fastest, vehicle.State.Position);
        }
    }

    [Fact]
    public void GroundedJumpAgainstTallWallKeepsCapsuleOnApproachSide()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        world.AddStaticBox(new Vector3(10f, 1f, 10f), new Vector3(0f, -0.5f, 0f));
        world.AddStaticBox(new Vector3(6f, 3f, 0.4f), new Vector3(0f, 1.5f, 0f));
        using var character = new CharacterController(world, new CharacterControllerSettings { JumpSpeed = 3.4f },
            new Vector3(0f, 0f, 0.65f));
        const float dt = 1f / 60f;
        var walk = new CharacterInput(new Vector2(0f, -4f), false);
        for (var i = 0; i < 10; i++)
            character.Step(in walk, dt);
        Assert.True(character.State.IsGrounded);
        var jump = new CharacterInput(walk.HorizontalVelocity, true);
        character.Step(in jump, dt);
        Assert.False(character.State.IsGrounded);

        var nearest = float.PositiveInfinity;
        var apex = 0f;
        var startBytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 90; i++)
        {
            var feet = character.Step(in walk, dt).Position;
            nearest = MathF.Min(nearest, feet.Z);
            apex = MathF.Max(apex, feet.Y);
        }
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - startBytes);
        Assert.True(character.State.IsGrounded);
        Assert.True(apex > 0.45f);
        Assert.True(nearest >= 0.2f + character.Settings.Radius - 0.01f);
    }

    private sealed class Visitor : IColliderGeometryVisitor
    {
        public int Boxes;
        public Vector3 HalfSize;
        public Quaternion Orientation;
        public Vector3 CapsuleCenter;
        public float Radius;
        public float HalfLength;

        public void Box(Vector3 center, Quaternion orientation, Vector3 halfSize, bool isStatic, bool isTrigger)
        {
            Boxes++;
            HalfSize = halfSize;
            Orientation = orientation;
        }

        public void Capsule(Vector3 center, Quaternion orientation, float radius, float halfLength, bool isCharacter)
        {
            CapsuleCenter = center;
            Radius = radius;
            HalfLength = halfLength;
        }

        public void Sphere(Vector3 center, float radius) { }
        public void TerrainTriangle(Vector3 a, Vector3 b, Vector3 c) { }
    }
}
