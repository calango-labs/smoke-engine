using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

/// <summary>Characters with contact proxies that ride moving platforms near each other and near other bodies.</summary>
public sealed class CharacterSharedPlatformTests
{
    private const float StepSeconds = 1f / 60;
    private const float ProxyRadius = 0.35f;
    private static readonly CharacterControllerSettings s_settings = new() { EnableCharacterContacts = true };

    /// <summary>
    /// Characters see each other where they are on the platform, so its motion changes nothing between them: every
    /// scenario must end each step in the same local places as on a platform that does not move.
    /// </summary>
    [Theory]
    [InlineData("stand")]
    [InlineData("push")]
    [InlineData("pass")]
    [InlineData("follow")]
    [InlineData("crowd")]
    public void RidersMeetAsOnAStillPlatform(string scenario)
    {
        (Vector3 Velocity, float Spin)[] motions =
            [(new(4, 0, 0), 0), (new(-10, 0, 3), 0), (new(0, 3, 0), 0), (new(0, -4, 0), 0), (default, 2.5f), (new(3, 1, 0), -0.9f)];
        foreach (var reversed in new[] { false, true })
        {
            var expected = Ride(scenario, default, 0, reversed);
            foreach (var (velocity, spin) in motions)
            {
                var actual = Ride(scenario, velocity, spin, reversed);
                for (var i = 0; i < expected.Length; i++)
                    Assert.True(Vector3.Distance(expected[i], actual[i]) < 2e-3f,
                        $"{velocity} {spin} reversed {reversed}, sample {i}: expected {expected[i]}, got {actual[i]}");
            }
        }
    }

    [Theory]
    [InlineData(4, -3, false)]
    [InlineData(4, -3, true)]
    [InlineData(4, 1, false)]
    [InlineData(4, 1, true)]
    [InlineData(1, 4, true)]
    public void RidersOfDifferentPlatformsBlockEachOther(float speedA, float speedB, bool reversed)
    {
        using var world = CreateWorld();
        // Two lanes side by side. The capsules overlap across their border.
        var laneA = world.AddKinematicBox(new(80, 1, 4), new(0, -0.5f, -2), Quaternion.Identity);
        var laneB = world.AddKinematicBox(new(80, 1, 4), new(0, -0.5f, 2), Quaternion.Identity);
        using var a = new CharacterController(world, s_settings, new(-1.5f, 0, -0.1f));
        using var b = new CharacterController(world, s_settings, new(speedB > speedA ? -3 : 1.5f, 0, 0.1f));
        var closest = float.MaxValue;
        for (var step = 1; step <= 120; step++)
        {
            world.DriveKinematicBody(laneA, new(speedA * step * StepSeconds, -0.5f, -2), Quaternion.Identity, StepSeconds);
            world.DriveKinematicBody(laneB, new(speedB * step * StepSeconds, -0.5f, 2), Quaternion.Identity, StepSeconds);
            StepBoth(a, b, default, default, reversed);
            world.Step(StepSeconds);
            closest = MathF.Min(closest, Distance(a, b));
        }

        AssertMetWithoutOverlap(closest);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(-10, false)]
    [InlineData(-10, true)]
    public void CharacterBesideThePlatformBlocksARider(float speed, bool reversed)
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(80, 1, 4), new(0, -0.5f, -2), Quaternion.Identity);
        world.AddStaticBox(new(80, 1, 4), new(0, -0.5f, 2));
        using var rider = new CharacterController(world, s_settings, new(0, 0, -0.02f));
        using var other = new CharacterController(world, s_settings, new(MathF.Sign(speed) * 2, 0, 0.02f));
        var place = other.State.Position;
        var closest = float.MaxValue;
        for (var step = 1; step <= 60; step++)
        {
            world.DriveKinematicBody(platform, new(speed * step * StepSeconds, -0.5f, -2), Quaternion.Identity, StepSeconds);
            StepBoth(rider, other, default, default, reversed);
            world.Step(StepSeconds);
            closest = MathF.Min(closest, Distance(rider, other));
        }

        AssertMetWithoutOverlap(closest);
        AssertNear(place, other.State.Position, 1e-3f);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(10, false)]
    [InlineData(10, true)]
    public void RiderHeldByAWallHoldsTheOneBehind(float speed, bool reversed)
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(80, 1, 8), new(0, -0.5f, 0), Quaternion.Identity);
        world.AddStaticBox(new(1, 4, 20), new(2.5f, 2, 0));
        using var front = new CharacterController(world, s_settings, new(1, 0, 0));
        using var behind = new CharacterController(world, s_settings, new(0.25f, 0, 0));
        var closest = float.MaxValue;
        for (var step = 1; step <= 60; step++)
        {
            world.DriveKinematicBody(platform, new(speed * step * StepSeconds, -0.5f, 0), Quaternion.Identity, StepSeconds);
            StepBoth(front, behind, default, default, reversed);
            world.Step(StepSeconds);
            closest = MathF.Min(closest, Distance(front, behind));
            Assert.True(front.State.Position.X < 1.66f, $"step {step}: {front.State}");
        }

        AssertMetWithoutOverlap(closest);
    }

    /// <summary>A character that its owner does not step stays behind, and must not be passed as if the platform took it along.</summary>
    [Theory]
    [InlineData(4)]
    [InlineData(-4)]
    public void CharacterThatIsNotSteppedBlocksARider(float speed)
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(80, 1, 8), new(0, -0.5f, 0), Quaternion.Identity);
        using var paused = new CharacterController(world, s_settings, new(MathF.Sign(speed) * 2, 0, 0));
        using var rider = new CharacterController(world, s_settings, default);
        paused.Step(default, StepSeconds);
        rider.Step(default, StepSeconds);
        world.Step(StepSeconds);
        var closest = float.MaxValue;
        for (var step = 1; step <= 60; step++)
        {
            world.DriveKinematicBody(platform, new(speed * step * StepSeconds, -0.5f, 0), Quaternion.Identity, StepSeconds);
            rider.Step(default, StepSeconds);
            world.Step(StepSeconds);
            closest = MathF.Min(closest, Distance(rider, paused));
        }

        AssertMetWithoutOverlap(closest);
    }

    /// <summary>A rider passes the one ahead only for motion that the one ahead really makes.</summary>
    [Fact]
    public void RiderDoesNotFollowOneThatStaysBehind()
    {
        // The platform drops away from under the one ahead, which therefore does not move along with it.
        Meet(new(0, 0, -0.01f), time => new(10 * time, -0.5f - 40 * time, 2));
        // The platform of the one ahead rises and holds it against the ceiling.
        Meet(new(0.11f, 0, -0.36f), time => new(0.2f * time, MathF.Min(-0.5f + 3 * time, -0.2f), 2), speed: 0.2f, steps: 120);
        // The one ahead moved to firm ground after its step.
        Meet(new(0, 0, -0.01f), time => new(10 * time, -0.5f, 2), teleport: true);

        static void Meet(Vector3 place, Func<float, Vector3> laneAhead, float speed = 10, int steps = 1, bool teleport = false)
        {
            using var world = CreateWorld();
            var lane = world.AddKinematicBox(new(80, 1, 4), new(0, -0.5f, -2), Quaternion.Identity);
            var ahead = world.AddKinematicBox(new(80, 1, 4), new(0, -0.5f, 2), Quaternion.Identity);
            using var rider = new CharacterController(world, s_settings, place);
            using var other = new CharacterController(world, s_settings, new(0.71f, 0, 0.01f));
            world.AddStaticBox(new(80, 1, 20), new(0, 2.5f, 0));
            StepBoth(rider, other, default, default, reversed: false);
            world.Step(StepSeconds);
            var closest = float.MaxValue;
            for (var step = 1; step <= steps; step++)
            {
                world.DriveKinematicBody(lane, new(speed * step * StepSeconds, -0.5f, -2), Quaternion.Identity, StepSeconds);
                world.DriveKinematicBody(ahead, laneAhead(step * StepSeconds), Quaternion.Identity, StepSeconds);
                if (teleport)
                {
                    other.Step(default, StepSeconds);
                    other.Teleport(new(0.71f, 0.01f, 0.01f));
                }

                rider.Step(default, StepSeconds);
                if (!teleport)
                    other.Step(default, StepSeconds);
                world.Step(StepSeconds);
                closest = MathF.Min(closest, Distance(rider, other));
            }

            AssertMetWithoutOverlap(closest);
            Assert.Equal(steps > 1, other.IsCrushed);
        }
    }

    [Fact]
    public void AskingWhereANeighbourGoesDoesNotMoveIt()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(80, 1, 8), new(0, -0.5f, 0), Quaternion.Identity);
        using var rider = new CharacterController(world, s_settings, default);
        using var other = new CharacterController(world, s_settings, new(0.71f, 0, 0));
        StepBoth(rider, other, default, default, reversed: false);
        world.Step(StepSeconds);
        var state = other.State;
        world.DriveKinematicBody(platform, new(0.1f, -0.5f, 0), Quaternion.Identity, StepSeconds);
        rider.Step(default, StepSeconds);
        AssertNear(new(0.1f, 0, 0), rider.State.Position, 1e-4f);
        Assert.Equal(state, other.State);
        Assert.True(other.TrySetHeight(1.2f));
        AssertNear(state.Position, ProxyFeet(world, other), 1e-6f);
    }

    [Theory]
    [InlineData(1f, 1)]
    [InlineData(0.5f, 1)]
    [InlineData(0.5f, 2)]
    [InlineData(2f, 1)]
    public void ProxyWaitsForTheWorldStepAndEndsAtTheCharacter(float worldScale, int worldSteps)
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(80, 1, 8), new(0, -0.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, default);
        for (var step = 1; step <= 20; step++)
        {
            var current = world.GetBodyState(platform).Position;
            world.DriveKinematicBody(platform, current + new Vector3(0.1f, 0, 0), Quaternion.Identity, StepSeconds);
            character.Step(default, StepSeconds);
            AssertNear(new(current.X, 0, 0), ProxyFeet(world, character), 1e-5f);
            for (var i = 0; i < worldSteps; i++)
            {
                world.Step(StepSeconds * worldScale);
                AssertNear(character.State.Position, ProxyFeet(world, character), 1e-6f);
            }
        }
    }

    [Fact]
    public void WorldMaySkipOrPrecedeTheCharacterStep()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(80, 1, 8), new(0, -0.5f, 0), Quaternion.Identity);
        using var a = new CharacterController(world, s_settings, default);
        using var b = new CharacterController(world, s_settings, new(0.75f, 0, 0));
        for (var step = 1; step <= 60; step++)
        {
            world.DriveKinematicBody(platform, new(step * 0.1f, -0.5f, 0), Quaternion.Identity, StepSeconds);
            if (step % 3 == 0)
                world.Step(StepSeconds);
            StepBoth(a, b, default, default, reversed: false);
            if (step % 5 == 0)
                StepBoth(a, b, default, default, reversed: true);
            if (step % 3 != 0)
                world.Step(StepSeconds);
            Assert.True(Distance(a, b) > 0.699f, $"step {step}: {a.State} {b.State}");
        }

        world.Step(StepSeconds);
        AssertProxyStays(world, a);
        AssertProxyStays(world, b);
    }

    [Theory]
    [InlineData("jump")]
    [InlineData("teleport")]
    [InlineData("free")]
    [InlineData("hold")]
    [InlineData("disable")]
    [InlineData("remove")]
    [InlineData("height")]
    [InlineData("stop")]
    public void LeavingThePlatformLeavesNothingInTheProxy(string how)
    {
        // Between the character's step and the world's, and after both.
        foreach (var midStep in new[] { false, true })
        {
            using var world = CreateWorld();
            var platform = world.AddKinematicBox(new(80, 1, 8), new(0, -0.5f, 0), Quaternion.Identity);
            using var character = new CharacterController(world, s_settings, default);
            for (var step = 1; step <= 10; step++)
            {
                world.DriveKinematicBody(platform, new(step * 0.1f, -0.5f, 0), Quaternion.Identity, StepSeconds);
                character.Step(default, StepSeconds);
                if (step < 10 || !midStep)
                    world.Step(StepSeconds);
            }

            var placed = false;
            switch (how)
            {
                case "jump":
                    character.Step(new(default, Jump: true), StepSeconds);
                    break;
                case "teleport":
                    character.Teleport(new(3, 2, 1));
                    placed = true;
                    break;
                case "free":
                    character.StepFree(new(0, 1, 0), StepSeconds);
                    placed = true;
                    break;
                case "hold":
                    character.StepFree(default, StepSeconds);
                    placed = true;
                    break;
                case "disable":
                    character.SetContactProxyEnabled(false);
                    break;
                case "remove":
                    world.RemoveBody(platform);
                    break;
                case "height":
                    var feet = ProxyFeet(world, character);
                    Assert.True(character.TrySetHeight(1.2f));
                    AssertNear(feet, ProxyFeet(world, character), 1e-6f);
                    break;
            }

            if (placed)
            {
                AssertNear(character.State.Position, ProxyFeet(world, character), 1e-6f);
                Assert.True(character.TrySetHeight(1.2f));
                AssertNear(character.State.Position, ProxyFeet(world, character), 1e-6f);
            }

            world.Step(StepSeconds);
            AssertProxyStays(world, character);
            if (how == "disable")
            {
                character.SetContactProxyEnabled(true);
                AssertProxyStays(world, character);
            }
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(-10)]
    public void BallHitsARiderAsOnAStillPlatform(float speed)
    {
        var (expectedBall, expectedCharacter) = Throw(0);
        var (ball, character) = Throw(speed);
        AssertNear(expectedBall, ball, 0.02f);
        AssertNear(expectedCharacter, character, 0.01f);

        static (Vector3 Ball, Vector3 Character) Throw(float speed)
        {
            using var world = CreateWorld();
            var platform = world.AddKinematicBox(new(60, 1, 12), new(0, -0.5f, 0), Quaternion.Identity);
            using var character = new CharacterController(world, s_settings, default);
            var ball = world.AddDynamicSphere(0.2f, new(0, 0.9f, 4), 10);
            world.DriveKinematicBody(platform, new(0, -0.5f, 0), Quaternion.Identity, StepSeconds);
            character.Step(default, StepSeconds);
            world.SetBodyVelocity(ball, new(speed, 1.5f, -6), default);
            var x = 0f;
            for (var step = 0; step < 90; step++)
            {
                x += speed * StepSeconds;
                world.DriveKinematicBody(platform, new(x, -0.5f, 0), Quaternion.Identity, StepSeconds);
                character.Step(default, StepSeconds);
                world.Step(StepSeconds);
            }

            return (world.GetBodyState(ball).Position - new Vector3(x, 0, 0), character.State.Position - new Vector3(x, 0, 0));
        }
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(10, false)]
    public void BoxRidingBehindDoesNotPushTheCharacter(float speed, bool resize)
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(60, 1, 12), new(0, -0.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, default);
        var box = world.AddDynamicBox(new(0.8f), new(-0.745f, 0.4f, 0), 20);
        world.SetBodyVelocity(box, new(speed, 0, 0), default);
        for (var step = 1; step <= 120; step++)
        {
            world.DriveKinematicBody(platform, new(step * speed * StepSeconds, -0.5f, 0), Quaternion.Identity, StepSeconds);
            character.Step(default, StepSeconds);
            if (resize)
                Assert.True(character.TrySetHeight(1.6f + step % 2 * 0.1f));
            world.Step(StepSeconds);
            Assert.Equal(step * speed * StepSeconds, character.State.Position.X, 0.01f);
        }
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.000005f)] // Reproduces loss of support with AVX disabled.
    public void SeveralRidersDoNotAllocate(float phase)
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(20, 1, 20), new(0, -0.5f, 0), Quaternion.Identity);
        var riders = CreateRiders(world, Places("crowd"));
        Run(0, 500);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run(500, 2_500);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        foreach (var rider in riders)
        {
            Assert.Equal(platform, rider.SupportBody);
            rider.Dispose();
        }

        void Run(int from, int to)
        {
            for (var step = from; step < to; step++)
            {
                var time = step * StepSeconds + phase;
                world.DriveKinematicBody(platform, new(3 * MathF.Sin(time), -0.5f + MathF.Sin(time * 0.5f), 0), Yaw(time), StepSeconds);
                foreach (var rider in riders)
                    rider.Step(new(-0.2f * new Vector2(rider.State.Position.X, rider.State.Position.Z)), StepSeconds);
                world.Step(StepSeconds);
            }
        }
    }

    private static Vector3[] Places(string scenario) => scenario switch
    {
        "pass" => [new(-1, 0, 0), new(1, 0, 0.72f)],
        "follow" => [new(-0.8f, 0, 0), new(0, 0, 0)],
        // One character with a ring of six touching it.
        "crowd" => [default, .. Enumerable.Range(0, 6).Select(i => Vector3.Transform(new Vector3(0.701f, 0, 0), Yaw(i * MathF.PI / 3)))],
        _ => [new(-0.351f, 0, 0), new(0.351f, 0, 0)],
    };

    private static Vector2[] Walks(string scenario) => scenario switch
    {
        "push" => [new(1.5f, 0), new(-1.5f, 0)],
        "pass" => [new(1.5f, 0), new(-1.5f, 0)],
        "follow" => [new(2, 0), new(1, 0)],
        "crowd" => new Vector2[7],
        _ => new Vector2[2],
    };

    private static CharacterController[] CreateRiders(PhysicsWorld world, Vector3[] places) =>
        Array.ConvertAll(places, place => new CharacterController(world, s_settings, place));

    /// <summary>Returns every rider's place on the platform after every tenth step.</summary>
    private static Vector3[] Ride(string scenario, Vector3 velocity, float spin, bool reversed)
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(16, 1, 16), new(0, -0.5f, 0), Quaternion.Identity);
        var riders = CreateRiders(world, Places(scenario));
        var walks = Walks(scenario);
        var places = new List<Vector3>();
        foreach (var rider in riders)
            rider.Step(default, StepSeconds);
        world.Step(StepSeconds);
        for (var step = 1; step <= 120; step++)
        {
            var turned = world.GetBodyState(platform).Orientation;
            world.DriveKinematicBody(platform, new Vector3(0, -0.5f, 0) + velocity * (step * StepSeconds), Yaw(spin * step * StepSeconds), StepSeconds);
            for (var i = 0; i < riders.Length; i++)
            {
                var rider = reversed ? riders.Length - 1 - i : i;
                var walk = Vector3.Transform(new(walks[rider].X, 0, walks[rider].Y), turned);
                riders[rider].Step(new(new(walk.X, walk.Z)), StepSeconds);
            }

            world.Step(StepSeconds);
            var pose = world.GetBodyState(platform);
            foreach (var rider in riders)
            {
                Assert.True(rider.State.IsGrounded, $"step {step}: {rider.State}");
                foreach (var other in riders)
                    Assert.True(rider == other || Distance(rider, other) > 0.699f, $"step {step}: {rider.State} {other.State}");
                if (step % 10 == 0)
                    places.Add(Vector3.Transform(rider.State.Position - pose.Position, Quaternion.Conjugate(pose.Orientation)));
            }
        }

        foreach (var rider in riders)
            rider.Dispose();
        return [.. places];
    }

    private static PhysicsWorld CreateWorld() => new(new(0, -9.81f, 0), workerThreadCount: 1);

    private static Quaternion Yaw(float radians) => Quaternion.CreateFromAxisAngle(Vector3.UnitY, radians);

    private static void StepBoth(CharacterController a, CharacterController b, CharacterInput inputA, CharacterInput inputB, bool reversed)
    {
        if (reversed)
            b.Step(inputB, StepSeconds);
        a.Step(inputA, StepSeconds);
        if (!reversed)
            b.Step(inputB, StepSeconds);
    }

    private static float Distance(CharacterController a, CharacterController b)
    {
        var offset = a.State.Position - b.State.Position;
        return new Vector2(offset.X, offset.Z).Length();
    }

    private static void AssertMetWithoutOverlap(float closest) =>
        Assert.True(closest is > 2 * ProxyRadius - 0.005f and < 2 * ProxyRadius + 0.02f, $"closest distance {closest} m");

    private static void AssertProxyStays(PhysicsWorld world, CharacterController character)
    {
        for (var i = 0; i < 3; i++)
        {
            AssertNear(character.State.Position, ProxyFeet(world, character), 1e-6f);
            world.Step(StepSeconds);
        }
    }

    private static Vector3 ProxyFeet(PhysicsWorld world, CharacterController character)
    {
        var finder = new ProxyFinder();
        world.VisitColliderGeometry(finder, character.State.Position, 5, 1);
        var center = character.State.Position + new Vector3(0, character.Height * 0.5f, 0);
        return finder.Centers.MinBy(found => Vector3.Distance(found, center)) - center + character.State.Position;
    }

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual}");

    private sealed class ProxyFinder : IColliderGeometryVisitor
    {
        public List<Vector3> Centers { get; } = [];

        public void Capsule(Vector3 center, Quaternion orientation, float radius, float halfLength, bool isCharacter)
        {
            if (isCharacter)
                Centers.Add(center);
        }

        public void Box(Vector3 center, Quaternion orientation, Vector3 halfSize, bool isStatic, bool isTrigger) { }
        public void Sphere(Vector3 center, float radius) { }
        public void TerrainTriangle(Vector3 a, Vector3 b, Vector3 c) { }
    }
}
