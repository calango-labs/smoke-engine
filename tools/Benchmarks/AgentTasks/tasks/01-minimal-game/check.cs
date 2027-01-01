#!/usr/bin/env dotnet
#:property PublishAot=false
#:ref game.cs
#:package Calango.Smoke.Testing@$(SmokeVersion)
#:package xunit.v3.mtp-off@4.0.4

using System.Numerics;
using Smoke.Platform;
using Smoke.Inspection;
using Smoke.Testing;
using Xunit;

public sealed class CollectorGameTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ValueTask<GameTestSession<CollectorGame>> Start() =>
        GameTestSession<CollectorGame>.CreateAsync(() => new CollectorGame(), cancellationToken: Token);

    private static void Move(GameTestSession<CollectorGame> session, Vector3 direction, float meters)
    {
        session.SetMovement(direction);
        session.AdvanceBy(meters / 6, cancellationToken: Token);
        session.SetMovement(Vector3.Zero);
    }

    private static int Drawn(GameTestSession<CollectorGame> session) =>
        session.Read(game => SceneInspector.Capture(game.World)).Entities.Count(e => e.Visibility.DrawEnabled);

    private static void Win(GameTestSession<CollectorGame> session)
    {
        Move(session, Vector3.UnitX, 5);
        Move(session, -Vector3.UnitZ, 5);
        Move(session, Vector3.UnitZ, 5);
        Move(session, -Vector3.UnitX, 9.9f);
    }

    [Fact]
    public async Task StartsAtOriginWithNothingCollected()
    {
        await using var session = await Start();
        session.AdvanceBy(0.5, cancellationToken: Token);
        Assert.Equal(Vector3.Zero, session.Read(game => game.PlayerPosition));
        Assert.Equal(0, session.Read(game => game.Collected));
        Assert.False(session.Read(game => game.Won));
        Assert.True(Drawn(session) >= 4, "The player and three spheres should be drawn.");
    }

    [Fact]
    public async Task MovesAtSixMetersPerSecond()
    {
        await using var session = await Start();
        Move(session, Vector3.UnitZ, 6);
        Assert.InRange(session.Read(game => game.PlayerPosition.Z), 5.99f, 6.01f);
    }

    [Fact]
    public async Task CollectsWithinOneMeterAndHidesTheSphere()
    {
        await using var session = await Start();
        var drawn = Drawn(session);
        Move(session, Vector3.UnitX, 3.8f);
        Assert.Equal(0, session.Read(game => game.Collected));
        Move(session, Vector3.UnitX, 0.4f);
        Assert.Equal(1, session.Read(game => game.Collected));
        Assert.Equal(drawn - 1, Drawn(session));
        session.AdvanceBy(1, cancellationToken: Token);
        Assert.Equal(1, session.Read(game => game.Collected));
    }

    [Fact]
    public async Task WinningStopsThePlayer()
    {
        await using var session = await Start();
        Win(session);
        Assert.Equal(3, session.Read(game => game.Collected));
        Assert.True(session.Read(game => game.Won));
        var position = session.Read(game => game.PlayerPosition);
        Move(session, Vector3.UnitZ, 3);
        Assert.Equal(position, session.Read(game => game.PlayerPosition));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PressingRStartsOver(bool afterWinning)
    {
        await using var session = await Start();
        var drawn = Drawn(session);
        if (afterWinning)
            Win(session);
        else
            Move(session, Vector3.UnitX, 5);
        session.KeyDown(KeyCode.R);
        session.StepFrame(1.0 / 60, cancellationToken: Token);
        session.KeyUp(KeyCode.R);
        session.StepFrame(1.0 / 60, cancellationToken: Token);
        Assert.Equal(Vector3.Zero, session.Read(game => game.PlayerPosition));
        Assert.Equal(0, session.Read(game => game.Collected));
        Assert.False(session.Read(game => game.Won));
        Assert.Equal(drawn, Drawn(session));
        Move(session, Vector3.UnitX, 5);
        Assert.Equal(1, session.Read(game => game.Collected));
    }
}
