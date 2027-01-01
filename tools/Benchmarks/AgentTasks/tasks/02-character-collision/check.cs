#!/usr/bin/env dotnet
#:property PublishAot=false
#:ref game.cs
#:package Calango.Smoke.Testing@$(SmokeVersion)
#:package xunit.v3.mtp-off@4.0.4

using System.Numerics;
using Smoke.Hosting;
using Smoke.Platform;
using Smoke.Testing;
using Xunit;

public sealed class ClimberGameTests
{
    private const double Frame = 1.0 / 60;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ValueTask<GameTestSession<ClimberGame>> Start() =>
        GameTestSession<ClimberGame>.CreateAsync(() => new ClimberGame(), cancellationToken: Token);

    private static Vector3 Position(GameTestSession<ClimberGame> session) => session.Read(game => game.PlayerPosition);

    private static bool Grounded(GameTestSession<ClimberGame> session) => session.Read(game => game.Grounded);

    private static void Wait(GameTestSession<ClimberGame> session, double seconds) =>
        session.AdvanceBy(seconds, cancellationToken: Token);

    private static void Move(GameTestSession<ClimberGame> session, Vector3 direction, double seconds)
    {
        session.SetMovement(direction);
        Wait(session, seconds);
        session.SetMovement(Vector3.Zero);
    }

    /// <summary>Steps for a while and reports the highest point and how often the player left the floor.</summary>
    private static (float Top, int Jumps) Watch(GameTestSession<ClimberGame> session, double seconds, double frame = Frame)
    {
        var top = Position(session).Y;
        var jumps = 0;
        var onFloor = true;
        for (var time = 0.0; time < seconds; time += frame)
        {
            session.StepFrame(frame, cancellationToken: Token);
            var y = Position(session).Y;
            top = MathF.Max(top, y);
            if (onFloor && y > 0.3f)
            {
                jumps++;
                onFloor = false;
            }
            else if (y < 0.1f)
            {
                onFloor = true;
            }
        }
        return (top, jumps);
    }

    [Fact]
    public async Task StandsOnTheFloor()
    {
        await using var session = await Start();
        Wait(session, 2);
        Assert.InRange(Position(session).Length(), 0, 0.05f);
        Assert.True(Grounded(session));
    }

    [Fact]
    public async Task WalksAtFiveMetersPerSecondAndStops()
    {
        await using var session = await Start();
        Wait(session, 0.5);
        Move(session, Vector3.UnitZ, 1);
        Assert.InRange(Position(session).Z, 4.8f, 5.2f);
        var stopped = Position(session);
        Wait(session, 0.5);
        Assert.InRange(Vector3.Distance(stopped, Position(session)), 0, 0.1f);
    }

    [Fact]
    public async Task TheWallStopsThePlayer()
    {
        await using var session = await Start();
        Wait(session, 0.5);
        session.SetMovement(-Vector3.UnitZ);
        for (var i = 0; i < 120; i++)
        {
            session.StepFrame(Frame, cancellationToken: Token);
            Assert.True(Position(session).Z >= -3.45f, $"The player entered the wall: {Position(session)}");
        }
        Assert.InRange(Position(session).Z, -3.45f, -3.3f);
        Assert.InRange(Position(session).Y, -0.05f, 0.05f);
    }

    [Fact]
    public async Task SlidesAlongTheWall()
    {
        await using var session = await Start();
        Wait(session, 0.5);
        Move(session, -Vector3.UnitZ, 1);
        var x = Position(session).X;
        Move(session, Vector3.Normalize(new(1, 0, -1)), 0.5);
        Assert.InRange(Position(session).X - x, 1.2f, 2.7f);
        Assert.InRange(Position(session).Z, -3.45f, -3.25f);
    }

    [Fact]
    public async Task WalksOntoTheLowStep()
    {
        await using var session = await Start();
        Wait(session, 0.5);
        Move(session, Vector3.UnitX, 0.8);
        Wait(session, 0.3);
        Assert.InRange(Position(session).X, 3.7f, 4.3f);
        Assert.InRange(Position(session).Y, 0.2f, 0.3f);
        Assert.True(Grounded(session));
    }

    [Fact]
    public async Task ReachesThePlatformOnlyByJumping()
    {
        await using var session = await Start();
        Wait(session, 0.5);
        Move(session, -Vector3.UnitX, 1.2);
        Wait(session, 0.3);
        Assert.InRange(Position(session).X, -2.75f, -2.55f);
        Assert.InRange(Position(session).Y, -0.05f, 0.05f);
        session.SetMovement(-Vector3.UnitX);
        session.PressKey(KeyCode.Space);
        Wait(session, 0.7);
        session.SetMovement(Vector3.Zero);
        Wait(session, 1);
        Assert.InRange(Position(session).X, -6f, -3f);
        Assert.InRange(Position(session).Y, 0.95f, 1.05f);
        Assert.True(Grounded(session));
    }

    [Fact]
    public async Task OnePressGivesOneJumpAndNoneInTheAir()
    {
        await using var session = await Start();
        Wait(session, 0.5);
        session.PressKey(KeyCode.Space);
        var rising = Watch(session, 0.3);
        Assert.False(Grounded(session));
        session.PressKey(KeyCode.Space);
        var rest = Watch(session, 2.5);
        var top = MathF.Max(rising.Top, rest.Top);
        Assert.InRange(top, 1.1f, 1.6f);
        // The first watch counts the takeoff; the second starts in the air, so it counts that same flight once.
        Assert.Equal(1, rising.Jumps);
        Assert.InRange(rest.Jumps, 0, 1);
        Assert.InRange(Position(session).Y, -0.05f, 0.05f);
        Assert.True(Grounded(session));
    }

    [Fact]
    public async Task HoldingSpaceJumpsOnce()
    {
        await using var session = await Start();
        Wait(session, 0.5);
        session.KeyDown(KeyCode.Space);
        Assert.Equal(1, Watch(session, 3).Jumps);
    }

    [Theory]
    [InlineData(240)]
    [InlineData(20)]
    public async Task APressCountsOnceAtAnyFrameRate(int framesPerSecond)
    {
        await using var session = await Start();
        Wait(session, 0.5);
        var frame = 1.0 / framesPerSecond;
        for (var i = 0; i < 3; i++)
            session.StepFrame(frame, cancellationToken: Token);
        session.PressKey(KeyCode.Space);
        var watched = Watch(session, 3, frame);
        Assert.Equal(1, watched.Jumps);
        Assert.InRange(watched.Top, 1.1f, 1.6f);
    }

    [Fact]
    public async Task FallingOffTheFloorStartsOver()
    {
        await using var session = await Start();
        Wait(session, 0.5);
        Move(session, Vector3.UnitZ, 2.3);
        var lowest = 0f;
        for (var i = 0; i < 240; i++)
        {
            session.StepFrame(Frame, cancellationToken: Token);
            lowest = MathF.Min(lowest, Position(session).Y);
        }
        Assert.InRange(lowest, -11f, -8f);
        Assert.InRange(Position(session).Length(), 0, 0.05f);
        Assert.True(Grounded(session));
    }

    [Fact]
    public async Task PressingRInTheAirStartsOver()
    {
        await using var session = await Start();
        Wait(session, 0.5);
        Move(session, Vector3.UnitZ, 0.6);
        session.PressKey(KeyCode.Space);
        Wait(session, 0.2);
        Assert.True(Position(session).Y > 0.5f);
        session.PressKey(KeyCode.R);
        session.StepFrame(Frame, cancellationToken: Token);
        Assert.InRange(Position(session).Length(), 0, 0.05f);
        Assert.InRange(Watch(session, 1).Top, -0.05f, 0.05f);
        Assert.InRange(Position(session).Length(), 0, 0.05f);
    }

    [Fact]
    public async Task ThePlayerIsDrawnWhereItIs()
    {
        await using var session = await Start();
        Wait(session, 0.5);
        Move(session, Vector3.UnitZ, 1);
        Assert.True(Position(session).Z > 4, "The player did not move.");
        var middle = Position(session) + new Vector3(0, 0.9f, 0);
        Assert.Contains(Drawn(session), position => Vector3.Distance(position, middle) <= 1);
    }

    private static Vector3[] Drawn(GameTestSession<ClimberGame> session) => session.Read(game =>
    {
        var entities = new Entity[game.World.EntityCount];
        game.World.CopyEntities(entities);
        return entities.Where(entity => entity.Visible).Select(entity => entity.Position).ToArray();
    });
}
