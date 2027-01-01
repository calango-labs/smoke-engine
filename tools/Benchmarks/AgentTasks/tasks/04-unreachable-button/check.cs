#!/usr/bin/env dotnet
#:property PublishAot=false
#:ref game.cs
#:package Calango.Smoke.Testing@$(SmokeVersion)
#:package xunit.v3.mtp-off@4.0.4

using Smoke.Platform;
using Smoke.Testing;
using Smoke.UI;
using Xunit;

public sealed class LevelSelectTests
{
    private const int LevelCount = 10;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async ValueTask<GameTestSession<LevelSelectGame>> Start(int width = 1280, int height = 720)
    {
        var session = await GameTestSession<LevelSelectGame>.CreateAsync(() => new LevelSelectGame(), options =>
        {
            options.Window.Width = width;
            options.Window.Height = height;
        }, Token);
        Frames(session);
        return session;
    }

    private static void Frames(GameTestSession<LevelSelectGame> session, int count = 2) =>
        session.StepFrames(count, 1.0 / 60, cancellationToken: Token);

    private static void Press(GameTestSession<LevelSelectGame> session, KeyCode key)
    {
        session.KeyDown(key);
        Frames(session, 1);
        session.KeyUp(key);
        Frames(session, 1);
    }

    // Index LevelCount stands for the Start button.
    private static UIButton Button(LevelSelectGame game, int index) =>
        index == LevelCount ? game.StartButton : game.LevelButtons[index];

    private static UIRect Bounds(GameTestSession<LevelSelectGame> session, int index) =>
        session.Read(game => Button(game, index).Bounds);

    private static int Selected(GameTestSession<LevelSelectGame> session) => session.Read(game => game.SelectedLevel);

    private static bool Started(GameTestSession<LevelSelectGame> session) => session.Read(game => game.Started);

    private static bool Inside(GameTestSession<LevelSelectGame> session, UIRect area) =>
        area.X >= -.5f && area.Y >= -.5f && area.Right <= session.Window.Width + .5f &&
        area.Bottom <= session.Window.Height + .5f;

    private static void Mouse(GameTestSession<LevelSelectGame> session, int index, bool? down = null)
    {
        var area = Bounds(session, index);
        // A player cannot click outside the window.
        Assert.True(Inside(session, area), $"Button {index} is outside the window: {area}");
        var point = area.Center;
        session.InjectInput(down is { } isDown
            ? new InputEvent(InputEventKind.MouseButton, 0, point.X, point.Y, isDown)
            : new InputEvent(InputEventKind.MousePosition, X: point.X, Y: point.Y));
    }

    private static void Click(GameTestSession<LevelSelectGame> session, int index)
    {
        Mouse(session, index);
        Mouse(session, index, down: true);
        Frames(session, 1);
        Mouse(session, index, down: false);
        Frames(session, 1);
    }

    private static void AssertLayout(GameTestSession<LevelSelectGame> session)
    {
        Assert.Equal(LevelCount, session.Read(game => game.LevelButtons.Count));
        var areas = Enumerable.Range(0, LevelCount + 1).Select(i => Bounds(session, i)).ToArray();
        for (var i = 0; i < areas.Length; i++)
        {
            var a = areas[i];
            Assert.True(Inside(session, a), $"Button {i} is outside the window: {a}");
            Assert.True(a.Width >= 119.5f && a.Height >= 31.5f, $"Button {i} is too small: {a}");
            for (var j = i + 1; j < areas.Length; j++)
            {
                var b = areas[j];
                Assert.False(a.X < b.Right - .5f && b.X < a.Right - .5f && a.Y < b.Bottom - .5f && b.Y < a.Bottom - .5f,
                    $"Buttons {i} and {j} overlap: {a} and {b}");
            }
        }
    }

    private static void ChooseAndStartEveryLevel(GameTestSession<LevelSelectGame> session)
    {
        for (var level = 0; level < LevelCount; level++)
        {
            Click(session, level);
            Assert.Equal(level, Selected(session));
            Assert.False(Started(session));
            Click(session, LevelCount);
            Assert.True(Started(session));
            Assert.Equal(level, Selected(session));
            Press(session, KeyCode.R);
            Assert.False(Started(session));
        }
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(800, 600)]
    [InlineData(640, 480)]
    public async Task EveryLevelCanBeChosenAndStartedWithTheMouse(int width, int height)
    {
        await using var session = await Start(width, height);
        AssertLayout(session);
        ChooseAndStartEveryLevel(session);
    }

    [Fact]
    public async Task ClicksStayCorrectAfterTheWindowGrows()
    {
        await using var session = await Start();
        session.ResizeWindow(1600, 900);
        Frames(session);
        AssertLayout(session);
        ChooseAndStartEveryLevel(session);
    }

    [Fact]
    public async Task ClicksStayCorrectAfterResizingSmallerAndBack()
    {
        await using var session = await Start();
        foreach (var (width, height) in new[] { (800, 600), (640, 480), (1920, 1080), (1280, 720) })
        {
            session.ResizeWindow(width, height);
            Frames(session);
            AssertLayout(session);
            ChooseAndStartEveryLevel(session);
        }
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(640, 480)]
    public async Task TheKeyboardAloneReachesEveryButtonAndStarts(int width, int height)
    {
        await using var session = await Start(width, height);

        void MoveTo(int index)
        {
            for (var i = 0; i <= 3 * LevelCount && !session.Read(game => Button(game, index).IsFocused); i++)
                Press(session, KeyCode.Down);
            Assert.True(session.Read(game => Button(game, index).IsFocused), $"Down never reaches button {index}.");
        }

        for (var level = LevelCount - 1; level >= 0; level--)
        {
            MoveTo(level);
            Press(session, KeyCode.Enter);
            Assert.Equal(level, Selected(session));
            Assert.False(Started(session));
        }
        MoveTo(3);
        Press(session, KeyCode.Enter);
        MoveTo(LevelCount);
        Press(session, KeyCode.Enter);
        Assert.True(Started(session));
        Assert.Equal(3, Selected(session));
    }

    [Fact]
    public async Task StartWaitsForALevel()
    {
        await using var session = await Start();
        Assert.Equal(-1, Selected(session));
        Assert.False(session.Read(game => game.StartButton.IsEnabled));
        Click(session, LevelCount);
        Assert.False(Started(session));
        Click(session, 4);
        Assert.Equal(4, Selected(session));
        Assert.True(session.Read(game => game.StartButton.IsEnabled));
        Frames(session, 30);
        Assert.False(Started(session));
        Press(session, KeyCode.R);
        Assert.Equal(-1, Selected(session));
        Assert.False(session.Read(game => game.StartButton.IsEnabled));
    }

    [Fact]
    public async Task PressingOnOneLevelAndReleasingOnAnotherDoesNothing()
    {
        await using var session = await Start();
        Mouse(session, 1);
        Mouse(session, 1, down: true);
        Frames(session, 1);
        Mouse(session, 2);
        Mouse(session, 2, down: false);
        Frames(session, 1);
        Assert.Equal(-1, Selected(session));
        Assert.False(Started(session));
    }
}
