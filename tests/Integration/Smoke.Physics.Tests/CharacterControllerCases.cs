using System.Numerics;

namespace Smoke.Physics.Tests;

internal static class CharacterControllerCases
{
    private const float StepSeconds = 1f / 60;
    private const float Radius = 0.4f;

    private static readonly CharacterControllerSettings Settings = new()
    {
        Radius = Radius,
        Height = 1.8f,
        MaxStepHeight = 0.35f,
        MaxSlopeDegrees = 45,
        GroundSnapDistance = 0.3f,
        JumpSpeed = 5
    };

    public static void ValidateFlatGround()
    {
        using var world = CreateFloorWorld();
        var character = new CharacterController(world, Settings, Vector3.Zero);
        for (var step = 0; step < 60; step++)
        {
            var state = character.Step(new CharacterInput(new Vector2(3, 0)), StepSeconds);
            Require(state.IsGrounded && MathF.Abs(state.Position.Y) < 0.001f && state.GroundNormal == Vector3.UnitY,
                $"the character stays grounded on flat ground at step {step} (got {state})");
        }

        var walked = character.State;
        Require(MathF.Abs(walked.Position.X - 3) < 1e-3f && MathF.Abs(walked.Position.Z) < 1e-6f &&
                MathF.Abs(walked.Velocity.X - 3) < 1e-2f,
            $"one second at 3 m/s travels 3 m on flat ground (got {walked})");
        for (var step = 0; step < 30; step++)
            character.Step(default, StepSeconds);
        Require(Vector3.Distance(character.State.Position, walked.Position) < 1e-4f && character.State.IsGrounded,
            $"an idle grounded character stays in place (got {character.State})");
    }

    public static void ValidateSteps()
    {
        using var low = CreateFloorWorld();
        low.AddStaticBox(new Vector3(6, 0.3f, 4), new Vector3(4, 0.15f, 0));
        var climber = new CharacterController(low, Settings, Vector3.Zero);
        Walk(climber, new Vector2(3, 0), 90);
        var climbed = climber.State;
        Require(climbed.IsGrounded && MathF.Abs(climbed.Position.Y - 0.3f) < 0.01f && climbed.Position.X > 2,
            $"a 0.3 m step below the 0.35 m limit is climbed (got {climbed})");

        using var high = CreateFloorWorld();
        high.AddStaticBox(new Vector3(6, 0.5f, 4), new Vector3(4, 0.25f, 0));
        var blocked = new CharacterController(high, Settings, Vector3.Zero);
        Walk(blocked, new Vector2(3, 0), 90);
        var stopped = blocked.State;
        Require(stopped.IsGrounded && MathF.Abs(stopped.Position.Y) < 0.001f &&
                stopped.Position.X is > 1 - Radius - 0.02f and <= 1 - Radius + 0.001f,
            $"a 0.5 m step above the limit blocks the character at its face (got {stopped})");
    }

    public static void ValidateSlopes()
    {
        using var gentle = CreateFloorWorld();
        AddRamp(gentle, 30);
        var climber = new CharacterController(gentle, Settings, Vector3.Zero);
        Walk(climber, new Vector2(3, 0), 120);
        var climbed = climber.State;
        Require(climbed.IsGrounded && climbed.Position.Y > 1.2f && climbed.GroundNormal.Y is > 0.85f and < 0.88f,
            $"a 30 degree ramp below the 45 degree limit is walkable (got {climbed})");

        using var steep = CreateFloorWorld();
        AddRamp(steep, 60);
        var blocked = new CharacterController(steep, Settings, Vector3.Zero);
        var highest = 0f;
        for (var step = 0; step < 120; step++)
            highest = MathF.Max(highest, blocked.Step(new CharacterInput(new Vector2(3, 0)), StepSeconds).Position.Y);
        var stopped = blocked.State;
        Require(highest < 0.05f && stopped.IsGrounded && stopped.Position.X < 1,
            $"a 60 degree ramp above the limit cannot be climbed (got {stopped}, highest feet {highest})");

        // Dropped onto the steep face, the character slides down instead of standing on it.
        blocked.Teleport(new Vector3(2, 3, 0));
        var slidOff = false;
        for (var step = 0; step < 120; step++)
        {
            var state = blocked.Step(default, StepSeconds);
            Require(!state.IsGrounded || state.GroundNormal.Y > 0.99f,
                $"a steep face never counts as ground (got {state})");
            slidOff |= state.IsGrounded;
        }

        Require(slidOff && blocked.State.Position.X < 1 && MathF.Abs(blocked.State.Position.Y) < 0.001f,
            $"a character on a steep face slides down to the floor (got {blocked.State})");
    }

    /// <summary>
    /// Ragdoll bones do not collide with characters, so a corpse must neither carry the character (a 0.25 m body is
    /// below the step height) nor trap it when it lies under the capsule.
    /// </summary>
    public static void ValidateRagdollBodiesNeitherSupportNorBlock()
    {
        using var world = CreateFloorWorld();
        var corpse = CollisionFilter.ForRagdoll(nonCollidingGroup: 7);
        world.AddDynamicBox(new Vector3(0.5f, 0.25f, 1.6f), new Vector3(1.5f, 0.125f, 0), 30f, corpse);
        var walker = new CharacterController(world, Settings, Vector3.Zero);
        var highest = 0f;
        for (var step = 0; step < 90; step++)
        {
            highest = MathF.Max(highest, walker.Step(new CharacterInput(new Vector2(3, 0)), StepSeconds).Position.Y);
            world.Step(StepSeconds);
        }
        var walked = walker.State;
        Require(highest < 0.01f && walked.IsGrounded && walked.Position.X > 4.4f,
            $"the character walks through a ragdoll body on the floor instead of stepping onto it (got {walked}, highest feet {highest})");

        using var under = CreateFloorWorld();
        under.AddDynamicBox(new Vector3(0.5f, 0.25f, 1.6f), new Vector3(0, 0.125f, 0), 30f, corpse);
        var standing = new CharacterController(under, Settings, Vector3.Zero);
        for (var step = 0; step < 60; step++)
        {
            standing.Step(new CharacterInput(new Vector2(0, 3)), StepSeconds);
            under.Step(StepSeconds);
        }
        var escaped = standing.State;
        Require(escaped.IsGrounded && MathF.Abs(escaped.Position.Y) < 0.01f && escaped.Position.Z > 2.9f,
            $"a character over a corpse stays on the floor and walks away (got {escaped})");
    }

    public static void ValidateWallSlide()
    {
        using var world = CreateFloorWorld();
        world.AddStaticBox(new Vector3(20, 3, 1), new Vector3(0, 1.5f, 2.5f));
        var character = new CharacterController(world, Settings, Vector3.Zero);
        var speed = 3f;
        var diagonal = new Vector2(1, 1) * (speed / MathF.Sqrt(2));
        Walk(character, diagonal, 120);
        var state = character.State;
        Require(state.Position.Z is <= 2 - Radius + 0.001f and > 2 - Radius - 0.02f,
            $"walking into a wall at 45 degrees stops at its face (got {state})");
        Require(MathF.Abs(state.Position.X - diagonal.X * 2) < 0.02f && state.IsGrounded && MathF.Abs(state.Position.Y) < 0.001f,
            $"the motion along the wall is preserved while sliding (got {state})");
    }

    public static void ValidateFallAndLanding()
    {
        using var world = CreateFloorWorld();
        var character = new CharacterController(world, Settings, new Vector3(0, 3, 0));
        var landedAt = -1;
        for (var step = 0; step < 120 && landedAt < 0; step++)
        {
            var state = character.Step(default, StepSeconds);
            if (state.IsGrounded)
                landedAt = step;
            else
                Require(state.Velocity.Y < 0, $"an airborne character falls under gravity (got {state})");
        }

        // A free fall of 3 m at 9.81 m/s^2 takes about 0.78 s.
        Require(landedAt is >= 42 and <= 52, $"the character lands after its fall (landed at step {landedAt})");
        Require(MathF.Abs(character.State.Position.Y) < 0.001f, $"the landed feet rest on the floor (got {character.State})");
        var rest = character.Step(default, StepSeconds);
        Require(rest.IsGrounded && rest.Velocity.Length() < 1e-3f, $"a landed character comes to rest (got {rest})");

        var peak = 0f;
        var jump = character.Step(new CharacterInput(Vector2.Zero, Jump: true), StepSeconds);
        Require(!jump.IsGrounded && jump.Velocity.Y > 4, $"a grounded jump request leaves the ground (got {jump})");
        for (var step = 0; step < 90; step++)
            peak = MathF.Max(peak, character.Step(default, StepSeconds).Position.Y);
        Require(peak is > 1.1f and < 1.35f && character.State.IsGrounded,
            $"a 5 m/s jump peaks near 1.27 m and lands again (peak {peak}, got {character.State})");
    }

    public static void ValidatePushingDynamicBodies()
    {
        using var pushed = CreateFloorWorld();
        var crate = pushed.AddDynamicBox(Vector3.One, new Vector3(2, 0.5f, 0), 5);
        var pusher = new CharacterController(pushed, Settings with { PushForce = 300 }, Vector3.Zero);
        for (var step = 0; step < 120; step++)
        {
            var state = pusher.Step(new CharacterInput(new Vector2(2, 0)), StepSeconds);
            pushed.Step(StepSeconds);
            var crateX = pushed.GetBodyState(crate).Position.X;
            Require(state.Position.X + Radius <= crateX - 0.5f + 0.02f,
                $"the character does not enter the crate it pushes (character {state.Position.X}, crate {crateX})");
        }

        Require(pushed.GetBodyState(crate).Position.X > 2.8f && pusher.State.Position.X > 1.8f,
            $"a 300 N push moves a 5 kg crate (crate {pushed.GetBodyState(crate)}, character {pusher.State})");

        using var resisting = CreateFloorWorld();
        var heavy = resisting.AddDynamicBox(Vector3.One, new Vector3(2, 0.5f, 0), 5);
        var walker = new CharacterController(resisting, Settings, Vector3.Zero);
        for (var step = 0; step < 120; step++)
        {
            walker.Step(new CharacterInput(new Vector2(2, 0)), StepSeconds);
            resisting.Step(StepSeconds);
        }

        Require(MathF.Abs(resisting.GetBodyState(heavy).Position.X - 2) < 0.01f &&
                walker.State.Position.X is <= 1.5f - Radius + 0.001f and > 1.5f - Radius - 0.02f,
            $"without push force a dynamic box blocks the character (crate {resisting.GetBodyState(heavy)}, character {walker.State})");
    }

    public static void ValidateCharacterContacts()
    {
        using var world = CreateFloorWorld();
        var collidable = Settings with { EnableCharacterContacts = true };
        using var walker = new CharacterController(world, collidable, new Vector3(-1, 0, 0));
        using var obstacle = new CharacterController(world, collidable, new Vector3(1, 0, 0));
        walker.Step(default, StepSeconds);
        obstacle.Step(default, StepSeconds);
        var approach = new CharacterInput(new Vector2(240, 0));

        var blocked = walker.Step(approach, StepSeconds);
        Require(blocked.IsGrounded && blocked.Position.X is >= 0.18f and <= 0.201f,
            $"a fast capsule sweep stops before the other character (got {blocked})");
        var opposing = obstacle.Step(new CharacterInput(new Vector2(-240, 0)), StepSeconds);
        Require(opposing.Position.X >= 0.998f,
            $"the next character's sweep sees the first character's resolved position (got {opposing})");
        Require(!world.Raycast(new Vector3(-2, 1, 0), Vector3.UnitX, 4, out _),
            "portable rigid-body raycasts do not report character contact proxies");

        using var isolated = new CharacterController(world, Settings, new Vector3(-1, 0, 0));
        Require(isolated.Step(approach, StepSeconds).Position.X > 2.99f,
            "a controller with default settings ignores character contact proxies");

        obstacle.Teleport(new Vector3(1, 2, 0));
        walker.Teleport(new Vector3(-1, 0, 0));
        var underneath = walker.Step(approach, StepSeconds);
        Require(underneath.Position.X > 2.99f && underneath.IsGrounded,
            $"two capsules separated in height can share horizontal space (got {underneath})");

        obstacle.Teleport(new Vector3(1, 0, 0));
        obstacle.Dispose();
        walker.Teleport(new Vector3(-1, 0, 0));
        Require(walker.Step(approach, StepSeconds).Position.X > 2.99f,
            "disposing a controller retires its proxy immediately");
        RequireThrows<ObjectDisposedException>(() => obstacle.Step(default, StepSeconds),
            "a disposed character cannot step an already retired proxy");
    }

    public static void ValidateDynamicBodiesPushCharacters()
    {
        using var world = CreateFloorWorld();
        world.AddStaticBox(new Vector3(0.2f, 2, 4), new Vector3(4.1f, 1, 0));
        world.AddDynamicBox(Vector3.One, new Vector3(1.5f, 0.5f, 0), 5);
        using var pusher = new CharacterController(world, Settings with { PushForce = 900 }, Vector3.Zero);
        using var receiving = new CharacterController(world, Settings with { EnableCharacterContacts = true }, new Vector3(3, 0, 0));
        for (var step = 0; step < 100; step++)
        {
            pusher.Step(new CharacterInput(new Vector2(3, 0)), StepSeconds);
            var received = receiving.Step(default, StepSeconds);
            Require(received.IsGrounded && received.Position.X <= 3.601f,
                $"an external push follows controller sweeps and stops at the wall (got {received})");
            world.Step(StepSeconds);
        }

        Require(receiving.State.Position.X > 3.2f,
            $"a moving crate displaces a controller with zero input (got {receiving.State})");
    }

    public static void ValidateMovingPlatform()
    {
        using var world = CreateFloorWorld();
        var orientation = Quaternion.Identity;
        var center = new Vector3(0, 4.5f, 0);
        var platform = world.AddKinematicBox(new Vector3(8, 1, 8), center, orientation);
        using var character = new CharacterController(world, Settings with { CoyoteTime = 0.1f, MaxAirJumps = 1 }, new Vector3(1, 5, 0));
        character.Step(default, StepSeconds);
        world.Step(StepSeconds);

        for (var step = 1; step <= 60; step++)
        {
            Ride(default);
            var expected = center + Vector3.Transform(new Vector3(1, 0.5f, 0), orientation);
            var state = character.State;
            Require(state.IsGrounded && character.SupportBody == platform && Vector3.Distance(state.Position, expected) < 1e-3f,
                $"the platform carries the character at step {step} (got {state}, expected {expected})");
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var step = 0; step < 60; step++)
            Ride(default);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Require(allocated == 0, $"riding a platform allocates nothing (got {allocated} B)");
        Require(character.SupportYawDelta > 0 && !character.IsCrushed, "the platform reports its turn and no crush");

        Ride(new CharacterInput(Vector2.Zero, Jump: true));
        var jump = character.State;
        Require(!jump.IsGrounded && character.SupportBody is null && jump.Velocity.X > 1 && jump.Velocity.Y > Settings.JumpSpeed,
            $"a jump keeps the platform's velocity (got {jump})");
        for (var step = 0; step < 30; step++)
            Ride(default);
        Ride(new CharacterInput(Vector2.Zero, Jump: true));
        Require(character.State.Velocity.Y > 4, $"an air jump rises again (got {character.State})");
        for (var step = 0; step < 240 && !character.State.IsGrounded; step++)
            Ride(default);
        Require(character.SupportBody == platform, $"the character lands on the platform again (got {character.State})");

        void Ride(in CharacterInput input)
        {
            center += new Vector3(2, 1, 0) * StepSeconds;
            orientation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f * StepSeconds) * orientation);
            world.DriveKinematicBody(platform, center, orientation, StepSeconds);
            character.Step(input, StepSeconds);
            world.Step(StepSeconds);
        }
    }

    public static void ValidateDeterministicReplay()
    {
        var first = RunCourse(CourseSteps);
        var second = RunCourse(CourseSteps);
        for (var step = 0; step < first.Length; step++)
            Require(first[step] == second[step],
                $"replaying the same inputs reproduces step {step} exactly ({first[step]} vs {second[step]})");
        var farthest = 0f;
        foreach (var state in first)
            farthest = MathF.Max(farthest, Vector3.Distance(state.Position, first[0].Position));
        Require(farthest > 4, $"the replay course moves the character across the course (farthest {farthest} m)");
    }

    public static void ValidateCharacterArguments()
    {
        using var world = CreateFloorWorld();
        RequireThrows<ArgumentOutOfRangeException>(() => new CharacterController(world, Settings with { MaxStepHeight = Radius }, Vector3.Zero),
            "the step height must stay below the radius");
        RequireThrows<ArgumentOutOfRangeException>(() => new CharacterController(world, Settings with { MaxSlopeDegrees = 90 }, Vector3.Zero),
            "the slope limit must be below vertical");
        RequireThrows<ArgumentOutOfRangeException>(() => new CharacterController(world, Settings with { Height = 2 * Radius }, Vector3.Zero),
            "the capsule must be taller than its two hemispheres");
        var character = new CharacterController(world, Settings, Vector3.Zero);
        RequireThrows<ArgumentException>(() => character.Step(new CharacterInput(new Vector2(float.NaN, 0)), StepSeconds),
            "the requested velocity must be finite");
        RequireThrows<ArgumentOutOfRangeException>(() => character.Step(default, 0), "the step must be positive");
        RequireThrows<ArgumentException>(() => world.AddStaticBox(Vector3.One, Vector3.Zero, default),
            "a static box orientation must be a unit quaternion");
    }

    /// <summary>Runs a scripted walk over a mixed course for profiling and replay checks.</summary>
    internal const int CourseSteps = 600;

    internal static CharacterState[] RunCourse(int steps)
    {
        using var world = CreateCourse();
        var character = new CharacterController(world, CourseSettings, new Vector3(-4, 0, -2));
        var states = new CharacterState[steps];
        for (var step = 0; step < steps; step++)
        {
            states[step] = character.Step(CourseInput(0, step), StepSeconds);
            world.Step(StepSeconds);
        }

        return states;
    }

    /// <summary>A course with a floor, a low step, a ramp, walls and two crates.</summary>
    internal static PhysicsWorld CreateCourse()
    {
        var world = CreateFloorWorld();
        world.AddStaticBox(new Vector3(3, 0.3f, 4), new Vector3(2.5f, 0.15f, -6));
        world.AddStaticBox(new Vector3(3, 0.6f, 4), new Vector3(-6, 0.3f, 6));
        world.AddStaticBox(new Vector3(20, 3, 1), new Vector3(0, 1.5f, 10.5f));
        world.AddStaticBox(new Vector3(1, 3, 20), new Vector3(10.5f, 1.5f, 0));
        AddRamp(world, 25, startX: 1, z: 4);
        world.AddDynamicBox(Vector3.One, new Vector3(-2, 0.5f, 2), 5);
        world.AddDynamicBox(Vector3.One, new Vector3(4, 0.5f, -1), 5);
        return world;
    }

    /// <summary>Deterministic per-character input: walk a heading that turns slowly and jump every few seconds.</summary>
    internal static CharacterInput CourseInput(int character, int step)
    {
        var angle = character * 0.61f + step * 0.012f;
        return new CharacterInput(new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * 3.2f, Jump: (step + character * 7) % 150 == 0);
    }

    internal static CharacterControllerSettings CourseSettings => Settings with { PushForce = 200 };

    private static PhysicsWorld CreateFloorWorld()
    {
        var world = new PhysicsWorld(new Vector3(0, -9.81f, 0));
        world.AddStaticBox(new Vector3(60, 1, 60), new Vector3(0, -0.5f, 0));
        return world;
    }

    /// <summary>Adds an 8 m ramp rising toward +X whose top face starts on the floor at <paramref name="startX"/>.</summary>
    private static void AddRamp(PhysicsWorld world, float degrees, float startX = 1, float z = 0)
    {
        const float length = 8;
        const float thickness = 1;
        var angle = degrees * (MathF.PI / 180);
        var along = new Vector3(MathF.Cos(angle), MathF.Sin(angle), 0);
        var up = new Vector3(-MathF.Sin(angle), MathF.Cos(angle), 0);
        var center = new Vector3(startX, 0, z) + along * (length / 2) - up * (thickness / 2);
        world.AddStaticBox(new Vector3(length, thickness, 4), center, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angle));
    }

    private static void Walk(CharacterController character, Vector2 velocity, int steps)
    {
        for (var step = 0; step < steps; step++)
            character.Step(new CharacterInput(velocity), StepSeconds);
    }

    private static void RequireThrows<TException>(Action action, string scenario) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"{scenario} (expected {typeof(TException).Name})");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
