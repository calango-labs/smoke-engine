using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class CharacterJumpForgivenessTests
{
    private const float StepSeconds = 1f / 60;
    private const float Gravity = 9.81f;
    private const float TakeOffSpeed = 5 - Gravity * StepSeconds;
    private static readonly CharacterInput s_jump = new(Vector2.Zero, Jump: true);
    private static readonly CharacterControllerSettings s_settings = new() { JumpSpeed = 5 };

    [Theory]
    [InlineData(1, true)]
    [InlineData(6, true)]
    [InlineData(7, false)]
    public void CoyoteTimeAllowsAGroundJumpForItsWholeSteps(int stepsAfterLeaving, bool jumps)
    {
        using var world = CreateLedge();
        using var character = WalkOffLedge(world, s_settings with { CoyoteTime = 0.1f });
        for (var step = 1; step < stepsAfterLeaving; step++)
            character.Step(default, StepSeconds);
        var falling = character.State.Velocity.Y;
        var speed = character.Step(s_jump, StepSeconds).Velocity.Y;
        Assert.Equal(jumps ? TakeOffSpeed : falling - Gravity * StepSeconds, speed, 0.01f);
    }

    [Fact]
    public void CoyoteJumpDoesNotSpendAnAirJump()
    {
        using var world = CreateLedge();
        using var character = WalkOffLedge(world, s_settings with { CoyoteTime = 0.1f, MaxAirJumps = 1 });
        Assert.Equal(TakeOffSpeed, character.Step(s_jump, StepSeconds).Velocity.Y, 0.01f);
        Fall(character, 20);
        Assert.Equal(TakeOffSpeed, character.Step(s_jump, StepSeconds).Velocity.Y, 0.01f);
        Fall(character, 20);
        Assert.True(character.Step(s_jump, StepSeconds).Velocity.Y < 3, "both jumps are spent");
    }

    [Fact]
    public void JumpingEndsCoyoteTime()
    {
        using var world = CreateLedge();
        using var character = new CharacterController(world, s_settings with { CoyoteTime = 1 }, Vector3.Zero);
        character.Step(default, StepSeconds);
        character.Step(s_jump, StepSeconds);
        character.Step(default, StepSeconds);
        Assert.Equal(TakeOffSpeed - 2 * Gravity * StepSeconds, character.Step(s_jump, StepSeconds).Velocity.Y, 0.01f);
    }

    [Fact]
    public void AirJumpsAreCountedUntilLandingOrTeleporting()
    {
        using var world = CreateLedge();
        using var character = new CharacterController(world, s_settings with { MaxAirJumps = 2 }, Vector3.Zero);
        character.Step(default, StepSeconds);
        Assert.Equal(3, CountJumps());
        while (!character.State.IsGrounded)
            character.Step(default, StepSeconds);
        Assert.Equal(3, CountJumps());
        character.Teleport(new(0, 10, 0));
        Assert.Equal(2, CountJumps());

        int CountJumps()
        {
            var count = 0;
            for (var press = 0; press < 5; press++)
            {
                count += MathF.Abs(character.Step(s_jump, StepSeconds).Velocity.Y - TakeOffSpeed) < 0.01f ? 1 : 0;
                Fall(character, 5);
            }

            return count;
        }
    }

    [Theory]
    [InlineData(0.2f, 0)]
    [InlineData(0, 3)]
    [InlineData(0.2f, 3)]
    public void HoldingTheButtonJumpsOnce(float coyoteTime, int airJumps)
    {
        using var world = CreateLedge();
        var settings = s_settings with { CoyoteTime = coyoteTime, MaxAirJumps = airJumps };
        using var grounded = new CharacterController(world, settings, Vector3.Zero);
        grounded.Step(default, StepSeconds);
        Assert.Equal(1, CountJumps(grounded, 200));
        Assert.True(grounded.State.IsGrounded);
        grounded.Step(default, StepSeconds);
        Assert.Equal(1, CountJumps(grounded, 1));

        // The same holds for a press that starts in the air.
        using var leaving = WalkOffLedge(world, settings);
        Assert.Equal(1, CountJumps(leaving, 200));
    }

    [Fact]
    public void DefaultsRepeatGroundJumpsWhileHeldAndNeverJumpInTheAir()
    {
        using var world = CreateLedge();
        using var character = new CharacterController(world, s_settings, Vector3.Zero);
        character.Step(default, StepSeconds);
        for (var step = 0; step < 200; step++)
        {
            var before = character.State;
            var after = character.Step(s_jump, StepSeconds);
            Assert.Equal(before.IsGrounded, after.Velocity.Y > before.Velocity.Y + 1 && !after.IsGrounded);
        }

        character.Teleport(Vector3.Zero);
        character.Step(default, StepSeconds);
        Assert.Equal(4, CountJumps(character, 200));
    }

    [Fact]
    public void CoyoteJumpKeepsThePlatformVelocityAndAnAirJumpNeverSlowsARise()
    {
        using var world = CreateLedge();
        var platform = world.AddKinematicBox(new(4, 1, 4), new(20, 3.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings with { CoyoteTime = 0.1f, MaxAirJumps = 1 }, new(20, 4, 1.8f));
        character.Step(default, StepSeconds);
        var position = new Vector3(20, 3.5f, 0);
        while (character.State.IsGrounded)
            Advance(new(new(0, 3)));
        Advance(default);
        Advance(s_jump);
        Assert.Equal(TakeOffSpeed + 6, character.State.Velocity.Y, 0.02f);
        Assert.Equal(3, character.State.Velocity.X, 0.02f);
        Advance(default);
        Advance(s_jump);
        Assert.Equal(TakeOffSpeed + 6 - 2 * Gravity * StepSeconds, character.State.Velocity.Y, 0.02f);

        void Advance(CharacterInput input)
        {
            world.DriveKinematicBody(platform, position += new Vector3(0.05f, 0.1f, 0), Quaternion.Identity, StepSeconds);
            character.Step(input, StepSeconds);
            world.Step(StepSeconds);
        }
    }

    [Fact]
    public void InvalidLimitsAreRejected()
    {
        using var world = CreateLedge();
        Assert.Throws<ArgumentOutOfRangeException>(() => new CharacterController(world, s_settings with { CoyoteTime = -0.1f }, Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CharacterController(world, s_settings with { CoyoteTime = float.NaN }, Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CharacterController(world, s_settings with { MaxAirJumps = -1 }, Vector3.Zero));
    }

    /// <summary>Counts the steps that raise the upward speed.</summary>
    private static int CountJumps(CharacterController character, int steps)
    {
        var count = 0;
        for (var step = 0; step < steps; step++)
            count += MathF.Abs(character.Step(s_jump, StepSeconds).Velocity.Y - TakeOffSpeed) < 0.01f ? 1 : 0;
        return count;
    }

    private static void Fall(CharacterController character, int steps)
    {
        for (var step = 0; step < steps; step++)
            character.Step(default, StepSeconds);
    }

    /// <summary>A floor and a ledge 4 m above it, whose edge is at X = 6.</summary>
    private static PhysicsWorld CreateLedge()
    {
        var world = new PhysicsWorld(new(0, -Gravity, 0), workerThreadCount: 1);
        world.AddStaticBox(new(60, 1, 60), new(0, -0.5f, 0));
        world.AddStaticBox(new(2, 1, 4), new(5, 3.5f, 0));
        return world;
    }

    private static CharacterController WalkOffLedge(PhysicsWorld world, CharacterControllerSettings settings)
    {
        var character = new CharacterController(world, settings, new(5.5f, 4, 0));
        character.Step(default, StepSeconds);
        Assert.True(character.State.IsGrounded);
        while (character.State.IsGrounded)
            character.Step(new(new(3, 0)), StepSeconds);
        return character;
    }
}
