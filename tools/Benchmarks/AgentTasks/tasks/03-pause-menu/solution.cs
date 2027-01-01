#!/usr/bin/env dotnet
#:package Calango.Smoke@$(SmokeVersion)

using System.Numerics;
using Smoke;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Platform;
using Smoke.UI;

await Game.RunAsync<PatrolGame>();

public sealed class PatrolGame : Game
{
    private const float PlayerSpeed = 6;
    private const float GuardSpeed = 3;
    private const float PatrolHalfWidth = 4;
    private static readonly Vector3 GuardStart = new(-PatrolHalfWidth, 0, -3);
    private Entity _player;
    private Entity _guard;
    private float _guardDirection = 1;
    private readonly PauseMenu _menu;
    private readonly UIDrawList _drawList = new();
    private readonly MsdfFontAtlasSet _fonts = MsdfFontAtlasSet.CreateMonospaceFallback();

    public PatrolGame() => _menu = new(() => Paused = false, Restart, () => Window.Close());

    public GameScene World => Scene;
    public Vector3 PlayerPosition => _player.Position;
    public Vector3 GuardPosition => _guard.Position;
    public float PlayTime { get; private set; }

    public bool Paused { get; private set; }
    public UIButton ResumeButton => _menu.ResumeButton;
    public UIButton RestartButton => _menu.RestartButton;
    public UIButton QuitButton => _menu.QuitButton;

    protected override void Load()
    {
        _player = Scene.Add(Primitives.Cube(), color: new(0, .85f, 1));
        _guard = Scene.Add(Primitives.Sphere(0.5f), GuardStart, new(1, .3f, .2f));
        Camera.Follow(_player);
        LayoutMenu();
    }

    protected override void Update(float deltaTime)
    {
        LayoutMenu();
        if (Paused)
            return;

        PlayTime += deltaTime;
        _player.Position += Movement * (PlayerSpeed * deltaTime);

        var x = _guard.Position.X + _guardDirection * GuardSpeed * deltaTime;
        if (MathF.Abs(x) >= PatrolHalfWidth)
        {
            x = Math.Clamp(x, -PatrolHalfWidth, PatrolHalfWidth);
            _guardDirection = -_guardDirection;
        }
        _guard.Position = GuardStart with { X = x };
    }

    protected override void Restart()
    {
        _player.Position = Vector3.Zero;
        _guard.Position = GuardStart;
        _guardDirection = 1;
        PlayTime = 0;
        Paused = false;
    }

    protected override bool HandleInput(in InputEvent input)
    {
        if (input.Kind == InputEventKind.Key && input.Key == KeyCode.Escape)
        {
            if (input.IsDown && !input.IsRepeat)
            {
                Paused = !Paused;
                _menu.ResetFocus();
            }
            return true;
        }
        if (!Paused)
            return false;

        var point = new Vector2(input.X, input.Y);
        if (input.Kind == InputEventKind.MousePosition)
            _menu.PointerMove(point);
        else if (input.Kind == InputEventKind.MouseButton && input.Code == 0)
        {
            if (input.IsDown)
                _menu.PointerDown(point);
            else
                _menu.PointerUp(point);
        }
        else if (input.Kind == InputEventKind.Key && input.IsDown)
        {
            if (input.Key == KeyCode.Up)
                _menu.MoveFocus(-1);
            else if (input.Key == KeyCode.Down)
                _menu.MoveFocus(1);
            else if (input.Key == KeyCode.Enter && !input.IsRepeat)
                _menu.Activate();
        }
        return true;
    }

    protected override void ConfigureRenderer(IViewportRenderer renderer) => renderer.SetUIFontAtlases(_fonts);

    protected override void Draw(IViewportRenderer renderer)
    {
        _drawList.Begin();
        if (Paused)
        {
            _menu.Draw(_drawList, _fonts);
            // The layout is in window pixels and drawing is in framebuffer pixels.
            _drawList.ScaleSince(0, 0, (float)Window.FramebufferWidth / Window.Width);
        }
        renderer.SetUIDrawList(_drawList);
    }

    private void LayoutMenu() => _menu.Layout(new UIRect(0, 0, Window.Width, Window.Height));
}

sealed class PauseMenu(Action resume, Action restart, Action quit) : UIScreen
{
    public UIButton ResumeButton { get; private set; }
    public UIButton RestartButton { get; private set; }
    public UIButton QuitButton { get; private set; }

    protected override UIElement Build() =>
        Panel(Column(
            Heading("Paused"),
            ResumeButton = Button("Resume").OnActivate(resume),
            RestartButton = Button("Restart").OnActivate(restart),
            QuitButton = Button("Quit").OnActivate(quit)
        ).Spacing(8)).Width(320).Padding(16).Anchor(UIAnchor.Center);
}
