#!/usr/bin/env dotnet
#:property PublishAot=false
#:ref game.cs
#:package Calango.Smoke.Testing@$(SmokeVersion)
#:package xunit.v3.mtp-off@4.0.4

using System.Numerics;
using Smoke.Platform;
using Smoke.Testing;
using Xunit;

public sealed class CannonGameTests
{
    private const double Frame = 1.0 / 60;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ValueTask<GameTestSession<CannonGame>> Start() =>
        GameTestSession<CannonGame>.CreateAsync(() => new CannonGame(), cancellationToken: Token);

    private static Vector3 Cart(GameTestSession<CannonGame> session) => session.Read(game => game.CartPosition);

    private static Vector3 Shell(GameTestSession<CannonGame> session) => session.Read(game => game.ShellPosition);

    private static void Wait(GameTestSession<CannonGame> session, double seconds) =>
        session.AdvanceBy(seconds, cancellationToken: Token);

    private static void Press(GameTestSession<CannonGame> session, KeyCode key)
    {
        session.PressKey(key);
        session.StepFrame(Frame, cancellationToken: Token);
    }

    /// <summary>Holds the movement input and returns the farthest the cart got along each axis.</summary>
    private static (Vector3 Min, Vector3 Max) Drive(GameTestSession<CannonGame> session, Vector3 direction, double seconds)
    {
        var min = Cart(session);
        var max = min;
        session.SetMovement(Vector3.Normalize(direction));
        for (var i = 0; i < (int)Math.Round(seconds / Frame); i++)
        {
            session.StepFrame(Frame, cancellationToken: Token);
            min = Vector3.Min(min, Cart(session));
            max = Vector3.Max(max, Cart(session));
        }
        session.SetMovement(Vector3.Zero);
        return (min, max);
    }

    /// <summary>Fires and watches the shell for its first 1.9 seconds.</summary>
    private static float FireAtTheWall(GameTestSession<CannonGame> session)
    {
        Press(session, KeyCode.Space);
        var farthest = Shell(session).Z;
        for (var i = 0; i < 113; i++)
        {
            session.StepFrame(Frame, cancellationToken: Token);
            farthest = MathF.Min(farthest, Shell(session).Z);
        }
        return farthest;
    }

    [Theory]
    [InlineData(KeyCode.D1)]
    [InlineData(KeyCode.D2)]
    [InlineData(KeyCode.D3)]
    public async Task TheWallStopsTheShot(KeyCode shot)
    {
        await using var session = await Start();
        Press(session, shot);
        Assert.InRange(FireAtTheWall(session), -9f, -8.5f);
    }

    [Fact]
    public async Task TheWallStopsEveryFastShot()
    {
        await using var session = await Start();
        Press(session, KeyCode.D3);
        KeyCode[] moves = [KeyCode.Left, KeyCode.Right, KeyCode.Right, KeyCode.Left];
        for (var shot = 0; shot < 8; shot++)
        {
            Assert.InRange(FireAtTheWall(session), -9f, -8.5f);
            Wait(session, 0.2);
            Press(session, moves[shot % moves.Length]);
        }
    }

    [Theory]
    [InlineData(KeyCode.D1, 8)]
    [InlineData(KeyCode.D2, 15)]
    [InlineData(KeyCode.D3, 120)]
    public async Task ShotsFlyPastTheEndOfTheWallAtTheirSpeed(KeyCode shot, int speed)
    {
        await using var session = await Start();
        Press(session, shot);
        for (var i = 0; i < 3; i++)
            Press(session, KeyCode.Right);
        Assert.Equal(6, session.Read(game => game.CannonPosition.X), 0.01f);
        Press(session, KeyCode.Space);
        var from = Shell(session).Z;
        Wait(session, 1.5);
        Assert.InRange(from - Shell(session).Z, speed * 1.5f * 0.95f, speed * 1.5f * 1.05f);
        Assert.InRange(Shell(session).X, 5.9f, 6.1f);
    }

    [Fact]
    public async Task TheCartDrivesAtItsSpeedAndStops()
    {
        await using var session = await Start();
        Drive(session, Vector3.UnitX, 1);
        Assert.InRange(Cart(session).X, 5.6f, 6.2f);
        Assert.InRange(Cart(session).Z, -5.1f, -4.9f);
        Wait(session, 0.1);
        var stopped = Cart(session);
        Wait(session, 1);
        Assert.InRange(Vector3.Distance(stopped, Cart(session)), 0, 0.05f);
    }

    [Fact]
    public async Task TheWallStopsTheCart()
    {
        await using var session = await Start();
        var reached = Drive(session, -Vector3.UnitZ, 2);
        Assert.InRange(reached.Min.Z, -8.6f, -8.2f);
        Assert.InRange(Cart(session).Z, -8.6f, -8.2f);
    }

    [Fact]
    public async Task TheWallStopsTheCartAtAnAngle()
    {
        await using var session = await Start();
        Drive(session, -Vector3.UnitZ, 0.5);
        var reached = Drive(session, new(1, 0, -1), 0.7);
        Assert.InRange(reached.Min.Z, -8.6f, -8.1f);
        Assert.True(Cart(session).X > 0.3f, $"The cart did not move sideways: {Cart(session)}");
    }

    [Fact]
    public async Task TheCartDoesNotPassThroughTheEndOfTheWall()
    {
        await using var session = await Start();
        Drive(session, Vector3.UnitX, 1.2);
        Drive(session, -Vector3.UnitZ, 4.0 / 6);
        Assert.InRange(Cart(session).Z, -9.15f, -8.85f);
        session.SetMovement(-Vector3.UnitX);
        for (var i = 0; i < 60; i++)
        {
            session.StepFrame(Frame, cancellationToken: Token);
            var cart = Cart(session);
            // It stops at the end face, or is pushed aside, but it is never inside the wall.
            Assert.True(cart.X >= 4.3f || MathF.Abs(cart.Z + 9) >= 0.45f, $"The cart is inside the wall: {cart}");
        }
    }

    [Fact]
    public async Task TheWallStopsTheCartFromBehind()
    {
        await using var session = await Start();
        Drive(session, Vector3.UnitX, 1.2);
        Drive(session, -Vector3.UnitZ, 1.5);
        Assert.InRange(Cart(session).Z, -14.5f, -13.5f);
        Drive(session, -Vector3.UnitX, 1.2);
        Assert.InRange(Cart(session).X, -0.6f, 0.6f);
        var reached = Drive(session, Vector3.UnitZ, 1.5);
        Assert.InRange(reached.Max.Z, -9.9f, -9.4f);
    }

    [Fact]
    public async Task PressingRStartsOver()
    {
        await using var session = await Start();
        Drive(session, Vector3.UnitX, 0.5);
        Press(session, KeyCode.D3);
        Press(session, KeyCode.Right);
        Press(session, KeyCode.Space);
        Press(session, KeyCode.R);
        Assert.InRange(Vector3.Distance(Cart(session), new(0, 0.25f, -5)), 0, 0.05f);
        Assert.Equal(new(0, 1.5f, 0), session.Read(game => game.CannonPosition));
        Wait(session, 0.5);
        Assert.InRange(Vector3.Distance(Cart(session), new(0, 0.25f, -5)), 0, 0.05f);
        Press(session, KeyCode.Space);
        var from = Shell(session).Z;
        Wait(session, 0.5);
        Assert.InRange(from - Shell(session).Z, 3.8f, 4.2f);
    }
}
