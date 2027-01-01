#!/usr/bin/env dotnet
#:property PublishAot=false
#:ref game.cs
#:package Calango.Smoke.Testing@$(SmokeVersion)
#:package xunit.v3.mtp-off@4.0.4

using System.Numerics;
using Smoke;
using Smoke.Assets;
using Smoke.Graphics.Abstractions;
using Smoke.Platform;
using Smoke.Testing;
using Smoke.UI;
using Xunit;

public sealed class PauseMenuTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ValueTask<GameTestSession<PatrolGame>> Start() =>
        GameTestSession<PatrolGame>.CreateAsync(() => new PatrolGame(), cancellationToken: Token);

    private static void Frames(GameTestSession<PatrolGame> session, int count = 2) =>
        session.StepFrames(count, 1.0 / 60, cancellationToken: Token);

    private static void Play(GameTestSession<PatrolGame> session, double seconds) =>
        session.AdvanceBy(seconds, cancellationToken: Token);

    private static void Press(GameTestSession<PatrolGame> session, KeyCode key)
    {
        session.KeyDown(key);
        Frames(session, 1);
        session.KeyUp(key);
        Frames(session, 1);
    }

    private static bool Paused(GameTestSession<PatrolGame> session) => session.Read(game => game.Paused);

    private static (Vector3 Player, Vector3 Guard, float Time) State(GameTestSession<PatrolGame> session) =>
        session.Read(game => (game.PlayerPosition, game.GuardPosition, game.PlayTime));

    private static void Open(GameTestSession<PatrolGame> session)
    {
        Press(session, KeyCode.Escape);
        Assert.False(session.IsCloseRequested, "Escape closed the window.");
        Assert.True(Paused(session), "Escape should open the menu.");
        Frames(session);
    }

    private static UIRect[] Buttons(GameTestSession<PatrolGame> session) =>
        session.Read(game => new[] { game.ResumeButton.Bounds, game.RestartButton.Bounds, game.QuitButton.Bounds });

    private static bool[] Focus(GameTestSession<PatrolGame> session) =>
        session.Read(game => new[] { game.ResumeButton.IsFocused, game.RestartButton.IsFocused, game.QuitButton.IsFocused });

    private static void Mouse(GameTestSession<PatrolGame> session, UIRect target, bool? down = null)
    {
        var point = target.Center;
        session.InjectInput(down is { } isDown
            ? new InputEvent(InputEventKind.MouseButton, 0, point.X, point.Y, isDown)
            : new InputEvent(InputEventKind.MousePosition, X: point.X, Y: point.Y));
    }

    private static void Click(GameTestSession<PatrolGame> session, UIRect press, UIRect? release = null)
    {
        Mouse(session, press);
        Mouse(session, press, down: true);
        Frames(session, 1);
        Mouse(session, release ?? press);
        Mouse(session, release ?? press, down: false);
        Frames(session, 1);
    }

    private static void AssertFitsWindow(GameTestSession<PatrolGame> session)
    {
        var buttons = Buttons(session);
        foreach (var button in buttons)
        {
            Assert.True(button.Width >= 20 && button.Height >= 20, $"Button too small: {button}");
            Assert.True(button.X >= 0 && button.Y >= 0 && button.Right <= session.Window.Width + .5f &&
                button.Bottom <= session.Window.Height + .5f, $"Button outside the window: {button}");
            Assert.True(MathF.Abs(button.Center.X - session.Window.Width / 2f) <= 2, $"Button not centered: {button}");
        }
        for (var i = 0; i < buttons.Length; i++)
        {
            for (var j = i + 1; j < buttons.Length; j++)
            {
                var (a, b) = (buttons[i], buttons[j]);
                Assert.False(a.X < b.Right - .5f && b.X < a.Right - .5f && a.Y < b.Bottom - .5f && b.Y < a.Bottom - .5f,
                    $"Buttons overlap: {a} and {b}");
            }
        }
        Assert.True(session.Read(game => game.ResumeButton.IsEnabled && game.RestartButton.IsEnabled && game.QuitButton.IsEnabled));
    }

    [Fact]
    public async Task PlaysAndRestartsWithRWhileTheMenuIsClosed()
    {
        await using var session = await Start();
        var initial = State(session);
        session.SetMovement(Vector3.UnitX);
        Play(session, 0.5);
        var state = State(session);
        Assert.InRange(state.Player.X, 2.8f, 3.2f);
        Assert.InRange(state.Time, 0.45f, 0.55f);
        Assert.NotEqual(initial.Guard, state.Guard);
        session.SetMovement(Vector3.Zero);
        Press(session, KeyCode.R);
        Assert.Equal(Vector3.Zero, State(session).Player);
        Assert.InRange(State(session).Time, 0f, 0.1f);
    }

    [Fact]
    public async Task EscapeOpensAndClosesTheMenuWithoutClosingTheWindow()
    {
        await using var session = await Start();
        Frames(session);
        for (var i = 0; i < 2; i++)
        {
            Open(session);
            AssertFitsWindow(session);
            Press(session, KeyCode.Escape);
            Assert.False(Paused(session));
        }
        session.KeyDown(KeyCode.Escape);
        Frames(session);
        session.KeyDown(KeyCode.Escape, isRepeat: true);
        Frames(session);
        Assert.True(Paused(session), "A held key should not close the menu again.");
        Assert.False(session.IsCloseRequested);
    }

    [Fact]
    public async Task NothingAdvancesWhilePaused()
    {
        await using var session = await Start();
        session.SetMovement(Vector3.UnitX);
        Play(session, 0.5);
        Open(session);
        var paused = State(session);
        Play(session, 1);
        Assert.Equal(paused, State(session));
        Press(session, KeyCode.R);
        session.SetMovement(Vector3.UnitX);
        Play(session, 0.5);
        Assert.True(Paused(session));
        Assert.Equal(paused, State(session));
    }

    [Fact]
    public async Task ResumingContinuesWithoutAJump()
    {
        await using var session = await Start();
        session.SetMovement(Vector3.UnitX);
        Play(session, 0.5);
        Open(session);
        var paused = State(session);
        Play(session, 1);
        session.KeyDown(KeyCode.Escape);
        Frames(session, 1);
        var resumed = State(session);
        Assert.False(Paused(session));
        Assert.InRange(resumed.Player.X - paused.Player.X, 0f, 0.21f);
        Assert.InRange(Vector3.Distance(resumed.Guard, paused.Guard), 0f, 0.11f);
        Assert.InRange(resumed.Time - paused.Time, 0f, 0.035f);
        Play(session, 0.5);
        var later = State(session);
        Assert.InRange(later.Player.X - resumed.Player.X, 2.8f, 3.2f);
        Assert.InRange(later.Time - resumed.Time, 0.45f, 0.55f);
        Assert.NotEqual(resumed.Guard, later.Guard);
    }

    [Fact]
    public async Task ClicksResumeAndRestart()
    {
        await using var session = await Start();
        var initial = State(session);
        session.SetMovement(Vector3.UnitX);
        Play(session, 1);
        session.SetMovement(Vector3.Zero);
        Open(session);
        var paused = State(session);
        Click(session, Buttons(session)[0]);
        Assert.False(Paused(session));
        Assert.InRange(State(session).Time - paused.Time, 0f, 0.1f);
        Assert.Equal(paused.Player, State(session).Player);

        Open(session);
        Click(session, Buttons(session)[1]);
        var restarted = State(session);
        Assert.False(Paused(session));
        Assert.False(session.IsCloseRequested);
        Assert.Equal(Vector3.Zero, restarted.Player);
        Assert.InRange(restarted.Time, 0f, 0.1f);
        Assert.InRange(Vector3.Distance(restarted.Guard, initial.Guard), 0f, 0.31f);
        Play(session, 0.5);
        Assert.InRange(State(session).Time, 0.45f, 0.65f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuitClosesTheWindow(bool keyboard)
    {
        await using var session = await Start();
        Open(session);
        Assert.False(session.IsCloseRequested);
        if (keyboard)
        {
            Press(session, KeyCode.Up);
            Press(session, KeyCode.Enter);
        }
        else
            Click(session, Buttons(session)[2]);
        Assert.True(session.IsCloseRequested);
    }

    [Fact]
    public async Task KeyboardMovesTheFocusWithWrapAndActivates()
    {
        await using var session = await Start();
        Play(session, 1);
        Open(session);
        Assert.Equal([true, false, false], Focus(session));
        Press(session, KeyCode.Down);
        Assert.Equal([false, true, false], Focus(session));
        Press(session, KeyCode.Down);
        Assert.Equal([false, false, true], Focus(session));
        Press(session, KeyCode.Down);
        Assert.Equal([true, false, false], Focus(session));
        Press(session, KeyCode.Up);
        Assert.Equal([false, false, true], Focus(session));
        Press(session, KeyCode.Up);
        Assert.Equal([false, true, false], Focus(session));
        Press(session, KeyCode.Enter);
        Assert.False(Paused(session));
        Assert.InRange(State(session).Time, 0f, 0.1f);

        Play(session, 1);
        Open(session);
        var time = State(session).Time;
        Press(session, KeyCode.Enter);
        Assert.False(Paused(session));
        Assert.InRange(State(session).Time - time, 0f, 0.1f);
    }

    [Fact]
    public async Task ResumeHasTheFocusEveryTimeTheMenuOpens()
    {
        await using var session = await Start();
        Open(session);
        Press(session, KeyCode.Down);
        Press(session, KeyCode.Escape);
        Open(session);
        Assert.Equal([true, false, false], Focus(session));
        Press(session, KeyCode.Up);
        Press(session, KeyCode.Escape);
        Open(session);
        Assert.Equal([true, false, false], Focus(session));
    }

    [Fact]
    public async Task PressingOnOneButtonAndReleasingOnAnotherDoesNothing()
    {
        await using var session = await Start();
        Play(session, 0.5);
        Open(session);
        var paused = State(session);
        var buttons = Buttons(session);
        Click(session, buttons[0], buttons[2]);
        Click(session, buttons[2], buttons[1]);
        Click(session, buttons[1], buttons[0]);
        Assert.True(Paused(session));
        Assert.False(session.IsCloseRequested);
        Assert.Equal(paused, State(session));
    }

    [Fact]
    public async Task ClicksDoNothingWhileTheMenuIsClosed()
    {
        await using var session = await Start();
        Open(session);
        var buttons = Buttons(session);
        Press(session, KeyCode.Escape);
        Play(session, 0.5);
        var before = State(session).Time;
        foreach (var button in buttons)
            Click(session, button);
        Assert.False(Paused(session));
        Assert.False(session.IsCloseRequested);
        Assert.InRange(State(session).Time - before, 0.08f, 0.12f);
    }

    [Fact]
    public async Task ButtonsFollowAWindowResize()
    {
        await using var session = await Start();
        Open(session);
        session.ResizeWindow(800, 600);
        Frames(session);
        AssertFitsWindow(session);
        Click(session, Buttons(session)[0]);
        Assert.False(Paused(session));

        session.ResizeWindow(1600, 900);
        Frames(session);
        Open(session);
        AssertFitsWindow(session);
        Click(session, Buttons(session)[2]);
        Assert.True(session.IsCloseRequested);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(800, 600)]
    public async Task TheMenuIsDrawnOnlyWhileItIsOpen(uint width, uint height)
    {
        var game = new PatrolGame();
        await using var window = await GameWindow.CreateAsync(game, cancellationToken: Token);
        using var renderer = new RecordingRenderer(width, height);
        window.Initialize(renderer);

        void Draw()
        {
            for (var i = 0; i < 3; i++)
            {
                Thread.Sleep(20); // GameWindow measures real time, and the layout may wait for a simulation step.
                window.Update(renderer, width, height);
            }
        }

        void Escape()
        {
            window.ProcessInput(renderer, new InputEvent(InputEventKind.Key, (int)KeyCode.Escape, IsDown: true));
            window.ProcessInput(renderer, new InputEvent(InputEventKind.Key, (int)KeyCode.Escape));
            Draw();
        }

        Draw();
        Escape();
        Assert.True(game.Paused);
        UIRect[] buttons = [game.ResumeButton.Bounds, game.RestartButton.Bounds, game.QuitButton.Bounds];
        Assert.All(buttons, button => Assert.True(renderer.TextInside(button) > 0, $"No text is drawn on the button at {button}."));
        Escape();
        Assert.False(game.Paused);
        Assert.All(buttons, button => Assert.Equal(0, renderer.TextInside(button)));
    }
}

/// <summary>Stands in for the GPU and keeps the UI that the game submits.</summary>
public sealed class RecordingRenderer(uint width, uint height) : IViewportRenderer
{
    private UIDrawList? _list;
    private bool _hasFonts;

    public int TextInside(UIRect area)
    {
        if (_list is null || !_hasFonts)
            return 0;
        var count = 0;
        foreach (var glyph in _list.Glyphs)
        {
            var center = (glyph.MinPosition + glyph.MaxPosition) / 2;
            if (center.X >= area.X && center.X <= area.Right && center.Y >= area.Y && center.Y <= area.Bottom)
                count++;
        }
        return count;
    }

    public void SetUIFontAtlases(MsdfFontAtlasSet atlases) => _hasFonts = true;
    public void SetUIDrawList(UIDrawList? drawList) => _list = drawList;

    public string DeviceName => "Recording";
    public uint Width => width;
    public uint Height => height;
    public ulong PresentedFrameCount => 0;
    public string MeshName => "Recording";
    public bool FrustumCullingEnabled { get; set; }
    public bool GpuInstancingEnabled { get; set; }
    public bool ShadowsEnabled { get; set; }
    public int ShadowCascadeCount { get; set; }
    public float ShadowDistance { get; set; }
    public int MsaaSampleCount { get; set; }
    public int ActiveMsaaSampleCount => 1;
    public bool PostProcessingEnabled { get; set; }
    public bool AmbientOcclusionEnabled { get; set; }
    public bool BloomEnabled { get; set; }
    public ViewportAtmosphere? Atmosphere { get; set; }
    public DirectionalLight Light { get; set; }
    public void SetLocalLights(ReadOnlySpan<LocalLight> lights) { }
    public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) { }
    public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) { }
    public void SetMeshInstance(int index, ViewportMeshInstance instance) { }
    public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
    public void SetCamera(in Smoke.Mathematics.Camera3D camera) { }
    public void ClearCustomCamera() { }
    public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
        ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
    public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance) { }
    public bool RemoveMeshBatch(MeshBatchHandle batch) => false;
    public SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax,
        ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
    public void SetSkinnedMeshPalettes(SkinnedBatchHandle batch, ReadOnlySpan<Matrix4x4> palettes) { }
    public void SetSkinnedMeshInstance(SkinnedBatchHandle batch, int index, ViewportMeshInstance instance) { }
    public bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batch) => false;
    public void RenderFrame(uint frameWidth, uint frameHeight) { }
    public void Dispose() { }
}
