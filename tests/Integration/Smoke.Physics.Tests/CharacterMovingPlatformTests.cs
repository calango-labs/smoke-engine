using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class CharacterMovingPlatformTests
{
    private const float StepSeconds = 1f / 60;
    private const float Gravity = 9.81f;
    private static readonly CharacterControllerSettings s_settings = new();
    // Tells the body under test apart from the support in overlap queries.
    private static readonly CollisionFilter s_neighbour = new(CollisionLayer.Debris, CollisionLayer.All);

    [Fact]
    public void TranslatingAndRotatingPlatformCarriesWithoutLagOrSlip()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(8, 1, 8), new(0, 4.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(2.5f, 5, 1.5f));
        character.Step(default, StepSeconds);
        world.Step(StepSeconds);
        var start = ToLocal(world, platform, character.State.Position);
        var worst = 0f;
        var turned = 0d;
        const int steps = 20_000;
        for (var step = 1; step <= steps; step++)
        {
            var time = step * StepSeconds;
            Advance(world, platform, character, default,
                new(20 * MathF.Sin(time * 0.3f), 4.5f + 2 * MathF.Sin(time * 0.7f), 15 * MathF.Sin(time * 0.2f)), Yaw(time * 0.9f));
            Assert.True(character.State.IsGrounded, $"step {step}: {character.State}");
            Assert.Equal(platform, character.SupportBody);
            worst = MathF.Max(worst, Vector3.Distance(start, ToLocal(world, platform, character.State.Position)));
            turned += character.SupportYawDelta;
        }

        Assert.True(worst < 1e-4f, $"worst distance from the starting place {worst} m");
        Assert.Equal(steps * StepSeconds * 0.9, turned, 0.01);
    }

    [Fact]
    public void WalkingAddsToThePlatformMotion()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(20, 1, 20), new(0, 4.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(0, 5, 0));
        for (var step = 1; step <= 60; step++)
            Advance(world, platform, character, new(new(0, 2)), new(step * 0.1f, 4.5f, 0), Quaternion.Identity);
        AssertNear(new(6, 5, 2), character.State.Position, 2e-3f);
        AssertNear(new(6, 0, 2), character.State.Velocity, 2e-2f);
        AssertNear(new(6, 0, 0), character.SupportVelocity, 1e-3f);
    }

    [Theory]
    [InlineData(12, 0, 0)]
    [InlineData(-4, 2, 0)]
    [InlineData(0, -3, 0)]
    [InlineData(4, 0, 2)]
    public void CabinWithWallsCarriesWithoutSlip(float speedX, float speedY, float walk)
    {
        using var world = CreateWorld(floor: false);
        (Vector3 Size, Vector3 Center)[] parts =
            [(new(3, 0.2f, 3), new(0, -0.1f, 0)), (new(0.2f, 3, 3), new(-1.6f, 1.5f, 0)), (new(0.2f, 3, 3), new(1.6f, 1.5f, 0))];
        var bodies = Array.ConvertAll(parts, part => world.AddKinematicBox(part.Size, part.Center, Quaternion.Identity));
        using var character = new CharacterController(world, s_settings, Vector3.Zero);
        var offset = Vector3.Zero;
        var place = 0f;
        for (var step = 0; step < 300; step++)
        {
            // Speeds up, then reverses at once, with the walking character pressed against a wall.
            offset += new Vector3(speedX, speedY, 0) * (MathF.Min(1, step / 30f) * (step < 150 ? 1 : -1) * StepSeconds);
            for (var i = 0; i < bodies.Length; i++)
                world.DriveKinematicBody(bodies[i], parts[i].Center + offset, Quaternion.Identity, StepSeconds);
            var state = character.Step(new(new(walk, 0)), StepSeconds);
            world.Step(StepSeconds);
            Assert.True(state.IsGrounded, $"step {step}: {state}");
            var local = state.Position - offset;
            Assert.InRange(local.Y, -1e-3f, 1e-3f);
            Assert.InRange(local.X, place - 1e-3f, 1.5f - s_settings.Radius + 1e-3f);
            if (walk == 0)
                Assert.InRange(local.X, -1e-3f, 1e-3f);
            place = local.X;
        }
    }

    [Theory]
    [InlineData(0f, 0, 0)]
    [InlineData(2f, -3, 0)]
    [InlineData(10f, -8, 0)]
    [InlineData(2f, -3, 1.5f)]
    [InlineData(null, 3, 0)]
    [InlineData(0f, 0, -1.5f)]
    [InlineData(2f, -3, -1.5f)]
    [InlineData(0f, 0, -4)]
    [InlineData(10f, -8, -4)]
    public void SeamsBetweenPlatformsAreCrossedBothWaysWithoutAStep(float? leftSpeed, float rightSpeed, float lift)
    {
        foreach (var walk in (ReadOnlySpan<float>)[0.3f, -0.3f, 1, -1, 2.5f, -2.5f, 7, -7])
        {
            // The top surfaces meet at x = 0 and stay level. Without a left speed that side is static ground.
            using var world = CreateWorld(floor: false);
            var size = new Vector3(20, 1, 100);
            var left = new Vector3(-10, -0.5f, 0);
            var right = new Vector3(10, -0.5f, 0);
            var leftBody = leftSpeed is null ? default : world.AddKinematicBox(size, left, Quaternion.Identity, s_neighbour);
            if (leftSpeed is null)
                world.AddStaticBox(size, left);
            var rightBody = world.AddKinematicBox(size, right, Quaternion.Identity, s_neighbour);
            using var character = new CharacterController(world, s_settings, new(-0.5f * walk, 0, 0));
            character.Step(default, StepSeconds);
            world.Step(StepSeconds);
            var changes = 0;
            for (var step = 1; step <= 60; step++)
            {
                var before = character.State.Position;
                var support = character.SupportBody;
                left += new Vector3(0, lift, leftSpeed ?? 0) * StepSeconds;
                right += new Vector3(0, lift, rightSpeed) * StepSeconds;
                if (leftSpeed is not null)
                    world.DriveKinematicBody(leftBody, left, Quaternion.Identity, StepSeconds);
                world.DriveKinematicBody(rightBody, right, Quaternion.Identity, StepSeconds);
                var state = character.Step(new(new(walk, 0)), StepSeconds);
                world.Step(StepSeconds);

                var context = $"walk {walk}, step {step}: {state}";
                Assert.True(state.IsGrounded && !character.IsCrushed, context);
                Assert.True(MathF.Abs(state.Position.Y - lift * step * StepSeconds) < 1e-3f, context);
                Assert.True(MathF.Abs(state.Position.X - before.X - walk * StepSeconds) < 1e-4f, context);
                AssertClear(world, character);
                if (character.SupportBody != support)
                    changes++;
                var speed = character.SupportBody == rightBody ? rightSpeed : leftSpeed ?? 0;
                Assert.True(MathF.Abs((state.Position.Z - before.Z) / StepSeconds - speed) < 1e-3f, context);
            }

            Assert.Equal(1, changes);
        }
    }

    [Theory]
    [InlineData(-2.9f)]
    [InlineData(-2)]
    [InlineData(0)]
    [InlineData(1)]
    public void NeighbourThatStaysAboveADescendingPlatformHoldsTheCharacter(float neighbourSpeed)
    {
        foreach (var x in (ReadOnlySpan<float>)[-0.02f, -0.1f, -0.2f, -0.3f])
        {
            using var world = CreateWorld(floor: false);
            var platform = world.AddKinematicBox(new(4, 1, 4), new(-2, -0.5f, 0), Quaternion.Identity);
            var neighbour = world.AddKinematicBox(new(4, 1, 4), new(2, -0.5f, 0), Quaternion.Identity, s_neighbour);
            using var character = new CharacterController(world, s_settings, new(x, 0, 0));
            character.Step(default, StepSeconds);
            // The bottom of the capsule reaches below the edge it rests on.
            var sag = s_settings.Radius - MathF.Sqrt(s_settings.Radius * s_settings.Radius - x * x);
            for (var step = 1; step <= 60; step++)
            {
                var time = step * StepSeconds;
                world.DriveKinematicBody(neighbour, new(2, neighbourSpeed * time - 0.5f, 0), Quaternion.Identity, StepSeconds);
                Advance(world, platform, character, default, new(-2, -3 * time - 0.5f, 0), Quaternion.Identity);
                Assert.True(character.State.IsGrounded, $"step {step}: {character.State}");
                // Nothing pushes a character away from a body that comes towards it. A rising neighbour that does not
                // support the character may enter it by one step of its rise, which the next step corrects.
                AssertClear(world, character, step == 1 || x < -0.15f ? MathF.Max(0, neighbourSpeed) * StepSeconds : 0);
                if (step > 1 && x > -0.15f)
                    Assert.InRange(character.State.Position.Y - neighbourSpeed * time, -sag - 5e-3f, 3 * StepSeconds);
            }

            // Farther out, the edge may turn the character aside onto its own platform instead of holding it.
            if (x > -0.15f)
                Assert.Equal(neighbour, character.SupportBody);
        }
    }

    [Theory]
    [InlineData(5, 0, false)]
    [InlineData(3, 0, false)]
    [InlineData(2.99f, 0, true)]
    [InlineData(2, 0, true)]
    [InlineData(0, 0, true)]
    [InlineData(0, 5, true)]
    [InlineData(-2, 0, true)]
    public void WallAheadBlocksOnlyIfThePlatformCatchesUpWithIt(float wallSpeedX, float wallSpeedZ, bool blocks)
    {
        using var world = CreateWorld(floor: false);
        var platform = world.AddKinematicBox(new(40, 1, 40), new(0, -0.5f, 0), Quaternion.Identity);
        var wallCenter = new Vector3(s_settings.Radius + 0.006f + 0.1f, 1.5f, 0);
        var wall = world.AddKinematicBox(new(0.2f, 3, 60), wallCenter, Quaternion.Identity, s_neighbour);
        using var character = new CharacterController(world, s_settings, Vector3.Zero);
        character.Step(default, StepSeconds);
        var x = 0f;
        for (var step = 1; step <= 120; step++)
        {
            var face = wallCenter.X - 0.1f;
            wallCenter += new Vector3(wallSpeedX, 0, wallSpeedZ) * StepSeconds;
            world.DriveKinematicBody(wall, wallCenter, Quaternion.Identity, StepSeconds);
            Advance(world, platform, character, default, new(x += 3 * StepSeconds, -0.5f, 0), Quaternion.Identity);
            Assert.True(character.State.IsGrounded, $"step {step}: {character.State}");
            if (!blocks)
                Assert.Equal(x, character.State.Position.X, 1e-3f);
            else if (wallSpeedX < 0)
            {
                // Nothing pushes a character out of an approaching wall, but the platform must not carry it in.
                Assert.True(character.State.Position.X <= face - s_settings.Radius + 1e-3f, $"{character.State}, wall at {face}");
                break;
            }

            AssertClear(world, character);
        }

        Assert.Equal(blocks, x - character.State.Position.X > 0.005f);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(-3)]
    public void PaddleTurningWithThePlatformNeverBlocks(float turnRate)
    {
        using var world = CreateWorld(floor: false);
        var platform = world.AddKinematicBox(new(20, 1, 20), new(0, -0.5f, 0), Quaternion.Identity);
        var paddle = world.AddKinematicBox(new(16, 3, 0.2f), new(0, 1.5f, 0), Quaternion.Identity, s_neighbour);
        // The platform moves the character towards the current pose of the paddle, which it almost touches.
        var place = new Vector3(3, 0, MathF.Sign(turnRate) * (s_settings.Radius + 0.1f + 1e-3f));
        using var character = new CharacterController(world, s_settings, place);
        character.Step(default, StepSeconds);
        for (var step = 1; step <= 300; step++)
        {
            var orientation = Yaw(turnRate * step * StepSeconds);
            world.DriveKinematicBody(paddle, new(0, 1.5f, 0), orientation, StepSeconds);
            Advance(world, platform, character, default, new(0, -0.5f, 0), orientation);
            AssertNear(Vector3.Transform(place, orientation), character.State.Position, 2e-3f);
            AssertClear(world, character);
        }
    }

    [Fact]
    public void WallRetreatingALittleMoreSlowlyKeepsPartOfTheSkin()
    {
        for (var i = 0; i < 40; i++)
        {
            using var world = CreateWorld(floor: false);
            var platform = world.AddKinematicBox(new(40, 1, 40), new(0, -0.5f, 0), Quaternion.Identity);
            var wallX = s_settings.Radius + 0.106f;
            var wall = world.AddKinematicBox(new(0.2f, 3, 40), new(wallX, 1.5f, 0), Quaternion.Identity);
            using var character = new CharacterController(world, s_settings, Vector3.Zero);
            character.Step(default, StepSeconds);
            var wallSpeed = 3 - 0.002f * (i + 1);
            for (var step = 1; step <= 300; step++)
            {
                var x = wallSpeed * step * StepSeconds;
                world.DriveKinematicBody(wall, new(wallX + x, 1.5f, 0), Quaternion.Identity, StepSeconds);
                Advance(world, platform, character, default, new(3 * step * StepSeconds, -0.5f, 0), Quaternion.Identity);
                var depth = character.State.Position.X + s_settings.Radius - (wallX + x - 0.1f);
                Assert.True(depth < s_settings.ContactSkin * 0.5f + 1e-4f, $"speed {wallSpeed}, step {step}: {depth} m deep");
            }
        }
    }

    [Theory]
    [InlineData(12)]
    [InlineData(-12)]
    [InlineData(2)]
    public void JumpBesideACabinWallLandsInTheSamePlace(float speed)
    {
        using var world = CreateWorld(floor: false);
        var platform = world.AddKinematicBox(new(10, 1, 10), new(0, -0.5f, 0), Quaternion.Identity);
        var wallX = s_settings.Radius + 0.101f;
        var wall = world.AddKinematicBox(new(0.2f, 6, 10), new(wallX, 3, 0), Quaternion.Identity, s_neighbour);
        using var character = new CharacterController(world, s_settings, Vector3.Zero);
        character.Step(default, StepSeconds);
        var airborne = 0;
        for (var step = 1; step <= 120; step++)
        {
            var x = speed * step * StepSeconds;
            world.DriveKinematicBody(wall, new(wallX + x, 3, 0), Quaternion.Identity, StepSeconds);
            Advance(world, platform, character, new(Vector2.Zero, Jump: step == 30), new(x, -0.5f, 0), Quaternion.Identity);
            Assert.Equal(x, character.State.Position.X, 2e-3f);
            AssertClear(world, character);
            airborne += character.State.IsGrounded ? 0 : 1;
        }

        Assert.InRange(airborne, 59, 63);
        Assert.Equal(platform, character.SupportBody);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, -1.5f)]
    [InlineData(-2.5f, -4)]
    public void PlatformsTurningTogetherCarryACharacterOverTheirSeam(float turnRate, float lift)
    {
        using var world = CreateWorld(floor: false);
        var left = world.AddKinematicBox(new(8, 1, 8), new(-4, -0.5f, 0), Quaternion.Identity, s_neighbour);
        var right = world.AddKinematicBox(new(8, 1, 8), new(4, -0.5f, 0), Quaternion.Identity, s_neighbour);
        var wall = world.AddKinematicBox(new(8, 3, 0.2f), new(0, 1.5f, 3 + s_settings.Radius + 0.1f), Quaternion.Identity, s_neighbour);
        using var character = new CharacterController(world, s_settings, new(0.05f, 0, 3));
        character.Step(default, StepSeconds);
        for (var step = 1; step <= 600; step++)
        {
            var orientation = Yaw(turnRate * step * StepSeconds);
            var center = new Vector3(0, lift * step * StepSeconds, 0);
            world.DriveKinematicBody(left, center + Vector3.Transform(new(-4, -0.5f, 0), orientation), orientation, StepSeconds);
            world.DriveKinematicBody(wall, center + Vector3.Transform(new(0, 1.5f, 3 + s_settings.Radius + 0.1f), orientation), orientation, StepSeconds);
            Advance(world, right, character, default, center + Vector3.Transform(new(4, -0.5f, 0), orientation), orientation);
            Assert.True(character.State.IsGrounded, $"step {step}: {character.State}");
            AssertNear(center + Vector3.Transform(new(0.05f, 0, 3), orientation), character.State.Position, 2e-3f);
            AssertClear(world, character);
        }
    }

    [Theory]
    [InlineData(1, 0.5f)]
    [InlineData(2.5f, 2.4f)]
    [InlineData(-3, -1)]
    [InlineData(1, 0)]
    public void PaddleTurningMoreSlowlyThanThePlatformPushesTheCharacterBack(float turnRate, float paddleRate)
    {
        using var world = CreateWorld(floor: false);
        var platform = world.AddKinematicBox(new(20, 1, 20), new(0, -0.5f, 0), Quaternion.Identity);
        var paddle = world.AddKinematicBox(new(16, 3, 0.2f), new(0, 1.5f, 0), Quaternion.Identity, s_neighbour);
        using var character = new CharacterController(world, s_settings, new(3, 0, MathF.Sign(turnRate) * 0.6f));
        character.Step(default, StepSeconds);
        for (var step = 1; step <= 300; step++)
        {
            world.DriveKinematicBody(paddle, new(0, 1.5f, 0), Yaw(paddleRate * step * StepSeconds), StepSeconds);
            Advance(world, platform, character, default, new(0, -0.5f, 0), Yaw(turnRate * step * StepSeconds));
            Assert.True(character.State.IsGrounded, $"step {step}: {character.State}");
            AssertClear(world, character);
            var side = Vector3.Transform(character.State.Position, Yaw(-paddleRate * step * StepSeconds)).Z;
            Assert.True(side * MathF.Sign(turnRate) > 0.4f, $"step {step} passes through the paddle: {side}");
        }
    }

    [Fact]
    public void ObstacleThatTurnsTheCarriedCharacterAsideDoesNotLetItIntoARetreatingWall()
    {
        using var world = CreateWorld(floor: false);
        // The ceiling slopes up towards the wall, so it turns the rise into a move against the wall.
        world.AddStaticBox(new(20, 1, 20), new(0, 3.2f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4));
        var platform = world.AddKinematicBox(new(4, 1, 4), new(0, -0.5f, 0), Quaternion.Identity);
        var wallX = s_settings.Radius + 0.103f;
        var wall = world.AddKinematicBox(new(0.2f, 12, 8), new(wallX, 1.5f, 0), Quaternion.Identity, s_neighbour);
        using var character = new CharacterController(world, s_settings, Vector3.Zero);
        character.Step(default, StepSeconds);
        for (var step = 1; step <= 20; step++)
        {
            var x = 0.4f * step * StepSeconds;
            world.DriveKinematicBody(wall, new(wallX + x, 1.5f, 0), Quaternion.Identity, StepSeconds);
            Advance(world, platform, character, default, new(x, 4 * step * StepSeconds - 0.5f, 0), Quaternion.Identity);
            AssertClear(world, character);
        }

        Assert.True(character.State.Position.Y < 1.3f, $"the ceiling was never reached: {character.State}");
    }

    [Theory]
    [InlineData(0.05f)]
    [InlineData(3)]
    [InlineData(17)]
    public void DescendingPlatformKeepsTheCharacterGrounded(float speed)
    {
        using var world = CreateWorld(floor: false);
        var platform = world.AddKinematicBox(new(4, 1, 4), new(0, -0.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, Vector3.Zero);
        character.Step(default, StepSeconds);
        for (var step = 1; step <= 120; step++)
        {
            var height = -speed * step * StepSeconds;
            Advance(world, platform, character, default, new(0, height - 0.5f, 0), Quaternion.Identity);
            Assert.True(character.State.IsGrounded && MathF.Abs(character.State.Position.Y - height) < 1e-3f, $"step {step}: {character.State}");
        }
    }

    [Fact]
    public void PlatformDroppingBeyondTheSnapDistanceLeavesTheCharacterFalling()
    {
        using var world = CreateWorld(floor: false);
        var platform = world.AddKinematicBox(new(4, 1, 4), new(0, -0.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, Vector3.Zero);
        character.Step(default, StepSeconds);
        var height = -0.5f;
        for (var step = 0; step < 10; step++)
            Advance(world, platform, character, default, new(0, height -= 0.1f, 0), Quaternion.Identity);
        Assert.True(character.State.IsGrounded);
        Advance(world, platform, character, default, new(0, height -= 0.35f, 0), Quaternion.Identity);
        Assert.False(character.State.IsGrounded);
        Assert.Null(character.SupportBody);
        Advance(world, platform, character, default, new(0, height - 0.35f, 0), Quaternion.Identity);
        Assert.Equal(-6 - Gravity * StepSeconds, character.State.Velocity.Y, 0.01f);
    }

    [Theory]
    [InlineData(0.02f)]
    [InlineData(2)]
    [InlineData(12)]
    public void CeilingHoldsTheCharacterAndReportsTheCrush(float speed)
    {
        using var world = CreateWorld();
        const float ceiling = 2;
        world.AddStaticBox(new(10, 1, 10), new(0, ceiling + 0.5f, 0));
        var platform = world.AddKinematicBox(new(4, 1, 4), new(0, -0.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, Vector3.Zero);
        var highest = ceiling - s_settings.Height + s_settings.ContactSkin;
        var top = 0f;
        while (top < 0.6f)
        {
            top += speed * StepSeconds;
            Advance(world, platform, character, new(Vector2.Zero, Jump: top > 0.4f), new(0, top - 0.5f, 0), Quaternion.Identity);
            Assert.True(character.State.Position.Y <= highest, $"pushed into the ceiling: {character.State}");
            Assert.True(character.State.Position.Y > -1e-3f, $"platform at {top}: {character.State}");
            // A jump without headroom may leave the ground for the one step before the platform reaches the feet.
            Assert.True(character.State.IsGrounded || !character.IsCrushed && top > 0.4f, $"platform at {top}: {character.State}");
            Assert.True(!character.IsCrushed || top > ceiling - s_settings.Height, $"crushed too early at {top}");
        }

        // A platform that stops keeps holding the character.
        for (var step = 0; step < 30; step++)
            Advance(world, platform, character, new(Vector2.Zero, Jump: true), new(0, top - 0.5f, 0), Quaternion.Identity);
        Assert.True(character.IsCrushed && character.State.IsGrounded);
        Assert.Equal(platform, character.SupportBody);

        // Lowering it frees the character, who then rides down.
        for (; top > -0.3f; top -= 0.02f)
        {
            Advance(world, platform, character, default, new(0, top - 0.5f, 0), Quaternion.Identity);
            Assert.True(character.State.IsGrounded && character.State.Position.Y <= highest, $"platform at {top}: {character.State}");
        }

        Assert.False(character.IsCrushed);
        Assert.Equal(0, character.State.Position.Y, 1e-3f);
    }

    [Fact]
    public void CrushedCharacterCanWalkOut()
    {
        using var world = CreateWorld();
        world.AddStaticBox(new(10, 1, 10), new(0, 2.5f, 0));
        var platform = world.AddKinematicBox(new(4, 1, 4), new(0, -0.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, Vector3.Zero);
        for (var step = 1; step <= 30; step++)
            Advance(world, platform, character, default, new(0, -0.5f + step * 0.02f, 0), Quaternion.Identity);
        Assert.True(character.IsCrushed);
        for (var step = 0; step < 120; step++)
            Advance(world, platform, character, new(new(3, 0)), new(0, 0.1f, 0), Quaternion.Identity);
        Assert.False(character.IsCrushed);
        Assert.True(character.State.IsGrounded && character.State.Position.X > 3, $"{character.State}");
        Assert.Equal(0, character.State.Position.Y, 1e-3f);
    }

    [Fact]
    public void WallStopsTheCarriedCharacterInsteadOfLettingItTunnel()
    {
        using var world = CreateWorld();
        world.AddStaticBox(new(0.05f, 3, 20), new(5, 6.6f, 0));
        var platform = world.AddKinematicBox(new(60, 1, 4), new(0, 4.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(0, 5, 0));
        for (var step = 1; step <= 20; step++)
        {
            Advance(world, platform, character, default, new(step * 1.3f, 4.5f, 0), Quaternion.Identity);
            Assert.True(character.State.Position.X <= 5 - 0.025f - s_settings.Radius + 1e-3f, $"step {step}: {character.State}");
        }

        Assert.True(character.State.IsGrounded && character.State.Position.X > 4.5f, $"{character.State}");
        // The character keeps its new place on the platform when it moves back.
        var held = character.State.Position.X;
        for (var step = 1; step <= 10; step++)
            Advance(world, platform, character, default, new(26 - step * 0.1f, 4.5f, 0), Quaternion.Identity);
        Assert.Equal(held - 1, character.State.Position.X, 2e-3f);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(-4)]
    [InlineData(-12)]
    public void JumpInheritsTheVelocityOfTheContactPoint(float verticalSpeed)
    {
        using var world = CreateWorld(floor: false);
        const float turnRate = 1.5f;
        var platform = world.AddKinematicBox(new(40, 1, 40), new(0, -0.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(0, 0, 3));
        character.Step(default, StepSeconds);
        var step = 0;
        for (; step < 30;)
            Move(default);
        var before = character.SupportVelocity;
        var feet = character.State.Position;
        Move(new(Vector2.Zero, Jump: true));
        Assert.False(character.State.IsGrounded);
        Assert.Null(character.SupportBody);
        // Forward motion, the tangential speed of 3 m from the axis and the vertical speed of the platform.
        var center = new Vector3(2 * 30 * StepSeconds, 0, 0);
        var arm = feet - center;
        var expected = new Vector3(2 + turnRate * arm.Z, verticalSpeed, -turnRate * arm.X);
        AssertNear(expected, before, 0.15f);
        AssertNear(expected + new Vector3(0, s_settings.JumpSpeed - Gravity * StepSeconds, 0), character.State.Velocity, 0.01f);
        var takeOff = character.State.Velocity;

        // The jump lasts as long relative to a platform with a constant velocity as on static ground.
        var airborne = 1;
        for (; airborne < 200; airborne++)
        {
            Move(default);
            if (character.State.IsGrounded)
                break;
            AssertNear(new(takeOff.X, takeOff.Y - airborne * Gravity * StepSeconds, takeOff.Z), character.State.Velocity, 0.01f);
        }

        Assert.InRange(airborne, 59, 63);

        void Move(CharacterInput input)
        {
            step++;
            var time = step * StepSeconds;
            Advance(world, platform, character, input, new(2 * time, verticalSpeed * time - 0.5f, 0), Yaw(turnRate * time));
        }
    }

    [Fact]
    public void WalkingOffKeepsTheMomentumUntilLandingOrAWall()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(4, 1, 4), new(0, 3.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(0, 4, 1.5f));
        var x = 0f;
        while (character.State.IsGrounded || character.SupportBody is null && character.State.Position.Y > 3.99f)
            Advance(world, platform, character, new(new(0, 2)), new(x += 0.05f, 3.5f, 0), Quaternion.Identity);
        for (var step = 0; step < 10; step++)
        {
            Advance(world, platform, character, default, new(x += 0.05f, 3.5f, 0), Quaternion.Identity);
            Assert.Equal(3, character.State.Velocity.X, 0.01f);
        }

        // A wall takes the momentum into it, which does not come back once the wall is gone.
        var face = character.State.Position.X + 1;
        var wall = world.AddStaticBox(new(1, 10, 10), new(face + 0.5f, 5, 3));
        for (var step = 0; step < 24; step++)
            Advance(world, platform, character, default, new(x += 0.05f, 3.5f, 0), Quaternion.Identity);
        Assert.False(character.State.IsGrounded);
        Assert.InRange(character.State.Position.X, face - s_settings.Radius - 0.02f, face - s_settings.Radius + 1e-3f);
        world.RemoveStatic(wall);
        Advance(world, platform, character, default, new(x += 0.05f, 3.5f, 0), Quaternion.Identity);
        Assert.Equal(0, character.State.Velocity.X, 1e-3f);

        for (var step = 0; step < 120; step++)
            Advance(world, platform, character, default, new(x += 0.05f, 3.5f, 0), Quaternion.Identity);
        Assert.True(character.State.IsGrounded && character.State.Velocity.Length() < 1e-3f, $"{character.State}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public void RisingPlatformCatchesFallingAndStandingCharacters(float speed)
    {
        using var world = CreateWorld();
        // Flush with the floor, so that the standing character may start the ride supported by either.
        var platform = world.AddKinematicBox(new(4, 1, 4), new(0, -0.5f, 0), Quaternion.Identity);
        using var standing = new CharacterController(world, s_settings, Vector3.Zero);
        for (var start = 0; start < 8; start++)
        {
            world.SetBodyPose(platform, new(0, -0.5f, 0), Quaternion.Identity, resetVelocity: true);
            standing.Teleport(Vector3.Zero);
            using var falling = new CharacterController(world, s_settings, new(1.2f, 0.8f + start * 0.013f, 0));
            for (var step = 1; step <= 60; step++)
            {
                falling.Step(default, StepSeconds);
                Advance(world, platform, standing, default, new(0, speed * step * StepSeconds - 0.5f, 0), Quaternion.Identity);
            }

            Assert.Equal(platform, standing.SupportBody);
            Assert.Equal(platform, falling.SupportBody);
            Assert.Equal(speed, standing.State.Position.Y, 1e-2f);
            Assert.True(MathF.Abs(speed - falling.State.Position.Y) <= speed * StepSeconds + 1e-2f, $"{falling.State}");
        }
    }

    [Fact]
    public void RemovedPlatformAndTeleportClearTheSupport()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(4, 1, 4), new(0, 4.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(0, 5, 0));
        var x = 0f;
        for (var step = 0; step < 10; step++)
            Advance(world, platform, character, default, new(x += 0.1f, 4.5f, 0), Quaternion.Identity);
        Assert.Equal(platform, character.SupportBody);
        character.Teleport(new(20, 0, 0));
        Assert.Null(character.SupportBody);
        Assert.Equal(Vector3.Zero, character.SupportVelocity);
        Advance(world, platform, character, default, new(x += 0.1f, 4.5f, 0), Quaternion.Identity);
        AssertNear(new(20, 0, 0), character.State.Position, 1e-3f);

        character.Teleport(new(x, 5, 0));
        Advance(world, platform, character, default, new(x += 0.1f, 4.5f, 0), Quaternion.Identity);
        Assert.Equal(platform, character.SupportBody);
        world.RemoveBody(platform);
        var before = character.State.Position;
        character.Step(default, StepSeconds);
        Assert.Null(character.SupportBody);
        Assert.False(character.State.IsGrounded);
        AssertNear(before, character.State.Position, 1e-3f);
    }

    [Fact]
    public void BodyReusingTheSlotOfARemovedPlatformIsNotMistakenForIt()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(4, 1, 4), new(0, 4.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(0, 5, 0));
        character.Step(default, StepSeconds);
        Assert.Equal(platform, character.SupportBody);
        world.RemoveBody(platform);
        // The new body takes the same slot, within the distance that a moved support would carry the character.
        var other = world.AddKinematicBox(new(4, 1, 4), new(1, 4.5f, 0), Yaw(0.5f));
        Assert.NotEqual(platform, other);
        var state = character.Step(default, StepSeconds);
        AssertNear(new(0, 5, 0), state.Position, 1e-4f);
        Assert.Equal(other, character.SupportBody);
        Assert.Equal(0, character.SupportYawDelta, 1e-6f);
    }

    [Fact]
    public void ChangingPlatformsFollowsTheNewOne()
    {
        using var world = CreateWorld();
        var first = world.AddKinematicBox(new(4, 1, 4), new(0, 4.5f, 0), Quaternion.Identity);
        var second = world.AddKinematicBox(new(4, 1, 40), new(4, 4.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(0, 5, 0));
        var z = 0f;
        for (var step = 0; step < 90; step++)
        {
            world.DriveKinematicBody(first, new(0, 4.5f, 0), Quaternion.Identity, StepSeconds);
            Advance(world, second, character, new(new(2, 0)), new(4, 4.5f, z += 0.05f), Quaternion.Identity);
        }

        Assert.Equal(second, character.SupportBody);
        Assert.Equal(3, character.State.Velocity.Z, 0.01f);
        Assert.Equal(3, character.State.Position.X, 0.01f);
    }

    [Fact]
    public void SteppingTheWorldFirstLeadsByOneStepWithoutAccumulating()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(8, 1, 8), new(0, 4.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(0, 5, 0));
        var position = new Vector3(0, 4.5f, 0);
        var motion = new Vector3(0.05f, 0.02f, 0);
        character.Step(default, StepSeconds);
        for (var step = 0; step < 2_000; step++)
        {
            Reversed(motion);
            AssertNear(position + motion + new Vector3(0, 0.5f, 0), character.State.Position, 2e-3f);
            Assert.True(character.State.IsGrounded);
        }

        Reversed(Vector3.Zero);
        AssertNear(position + new Vector3(0, 0.5f, 0), character.State.Position, 2e-3f);

        void Reversed(Vector3 move)
        {
            world.DriveKinematicBody(platform, position += move, Quaternion.Identity, StepSeconds);
            world.Step(StepSeconds);
            character.Step(default, StepSeconds);
        }
    }

    [Fact]
    public void SteppingTheCharacterBeforeDrivingIsOffByTheVelocityChangeOnly()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(60, 1, 8), new(0, 4.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(0, 5, 0));
        character.Step(default, StepSeconds);
        var previous = 0f;
        var lastSpeed = 0f;
        for (var step = 1; step <= 2_000; step++)
        {
            var x = 5 * MathF.Sin(step * StepSeconds);
            character.Step(default, StepSeconds);
            world.DriveKinematicBody(platform, new(x, 4.5f, 0), Quaternion.Identity, StepSeconds);
            world.Step(StepSeconds);
            var change = MathF.Abs(x - previous - lastSpeed);
            lastSpeed = x - previous;
            previous = x;
            Assert.True(MathF.Abs(character.State.Position.X - x) <= change + 1e-3f, $"step {step}: {character.State}, platform {x}");
        }
    }

    [Fact]
    public void SetBodyPoseCarriesNearbyMovesAndReleasesOnFarOnes()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(8, 1, 8), new(0, 4.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(1, 5, 0));
        character.Step(default, StepSeconds);
        world.SetBodyPose(platform, new(0.5f, 4.6f, 0), Yaw(0.1f));
        character.Step(default, StepSeconds);
        AssertNear(new Vector3(0.5f, 5.1f, 0) + Vector3.Transform(Vector3.UnitX, Yaw(0.1f)), character.State.Position, 1e-3f);
        Assert.Equal(0.1f, character.SupportYawDelta, 1e-4f);
        var before = character.State.Position;
        world.SetBodyPose(platform, new(30, 4.6f, 0), Quaternion.Identity);
        character.Step(default, StepSeconds);
        Assert.Null(character.SupportBody);
        Assert.False(character.State.IsGrounded);
        AssertNear(before, character.State.Position, 1e-3f);
    }

    [Fact]
    public void TiltingPlatformCarriesUpToTheSlopeLimitAndThenLetsTheCharacterSlide()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(12, 1, 12), new(0, 8, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings, new(2, 8.5f, 0));
        for (var step = 1; step <= 240; step++)
        {
            var angle = step * 0.25f * (MathF.PI / 180);
            var tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angle);
            Advance(world, platform, character, default, new(0, 8, 0), tilt);
            var local = ToLocal(world, platform, character.State.Position);
            var onTop = MathF.Abs(local.X) < 6 && MathF.Abs(local.Z) < 6;
            Assert.True(!onTop || local.Y > 0.49f, $"step {step} sinks into the platform: {local}");
            Assert.Equal(0, character.SupportYawDelta, 1e-5f);
            if (step * 0.25f < 44)
                Assert.True(character.State.IsGrounded && MathF.Abs(local.X - 2) < 0.25f, $"step {step}: {local} {character.State}");
        }

        Assert.False(character.SupportBody is not null, $"{character.State}");
    }

    [Fact]
    public void DynamicBodySupportsWithoutCarrying()
    {
        using var world = CreateWorld();
        var crate = world.AddDynamicBox(new(20, 1, 20), new(0, 0.5f, 0), 1000);
        using var character = new CharacterController(world, s_settings, new(0, 1, 0));
        for (var step = 0; step < 60; step++)
        {
            world.SetBodyVelocity(crate, new(1, 0, 0), new(0, 0.2f, 0));
            Assert.True(character.Step(default, StepSeconds).IsGrounded);
            world.Step(StepSeconds);
        }

        Assert.True(world.GetBodyState(crate).Position.X > 0.8f, $"{world.GetBodyState(crate)}");
        Assert.Equal(Vector2.Zero, new Vector2(character.State.Position.X, character.State.Position.Z));
        Assert.Null(character.SupportBody);
    }

    [Fact]
    public void RidingAPlatformDoesNotAllocate()
    {
        using var world = CreateWorld();
        var platform = world.AddKinematicBox(new(20, 1, 20), new(0, 4.5f, 0), Quaternion.Identity);
        using var character = new CharacterController(world, s_settings with { EnableCharacterContacts = true, CoyoteTime = 0.1f, MaxAirJumps = 1 }, new(1, 5, 1));
        Run(0, 1_000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run(1_000, 6_000);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(character.State.Position.Y > 3, $"{character.State}");

        void Run(int from, int to)
        {
            for (var step = from; step < to; step++)
            {
                var time = step * StepSeconds;
                var walk = -new Vector2(character.State.Position.X, character.State.Position.Z);
                Advance(world, platform, character, new(walk, Jump: step % 200 == 0),
                    new(3 * MathF.Sin(time), 4.5f + MathF.Sin(time * 0.5f), 0), Yaw(time));
            }
        }
    }

    private static PhysicsWorld CreateWorld(bool floor = true)
    {
        var world = new PhysicsWorld(new(0, -Gravity, 0), workerThreadCount: 1);
        if (floor)
            world.AddStaticBox(new(100, 1, 100), new(0, -0.5f, 0));
        return world;
    }

    /// <summary>Runs one step in the documented order: platforms, characters, world.</summary>
    private static void Advance(PhysicsWorld world, PhysicsBodyId platform, CharacterController character,
        CharacterInput input, Vector3 position, Quaternion orientation)
    {
        world.DriveKinematicBody(platform, position, orientation, StepSeconds);
        character.Step(input, StepSeconds);
        world.Step(StepSeconds);
    }

    private static Vector3 ToLocal(PhysicsWorld world, PhysicsBodyId body, Vector3 point)
    {
        var state = world.GetBodyState(body);
        return Vector3.Transform(point - state.Position, Quaternion.Conjugate(state.Orientation));
    }

    private static Quaternion Yaw(float radians) => Quaternion.CreateFromAxisAngle(Vector3.UnitY, radians);

    /// <summary>Checks the nominal capsule, less the contact skin, against the neighbour's pose after the world step.</summary>
    private static void AssertClear(PhysicsWorld world, CharacterController character, float allowance = 0)
    {
        var settings = character.Settings;
        var center = character.State.Position + new Vector3(0, settings.Height * 0.5f + allowance, 0);
        Assert.False(world.CheckCapsuleOverlap(center, settings.Radius - settings.ContactSkin, settings.Height * 0.5f - settings.Radius,
            s_neighbour.Layer), $"{character.State} is inside the neighbour");
    }

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual}");
}
