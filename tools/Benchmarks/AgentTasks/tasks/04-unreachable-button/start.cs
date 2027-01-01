#!/usr/bin/env dotnet
#:package Calango.Smoke@$(SmokeVersion)

using System.Numerics;
using Smoke;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Platform;
using Smoke.UI;

await Game.RunAsync<LevelSelectGame>();

public sealed class LevelSelectGame : Game
{
    private const int LevelCount = 10;
    private readonly LevelMenu _menu;
    private readonly UIDrawList _drawList = new();
    private readonly MsdfFontAtlasSet _fonts = MsdfFontAtlasSet.CreateMonospaceFallback();
    private UIRect[] _buttonAreas = [];
    private int _pressed = -1;
    private Entity _marker;

    public LevelSelectGame() => _menu = new(LevelCount, Choose, Begin);

    public GameScene World => Scene;
    public int SelectedLevel { get; private set; } = -1;
    public bool Started { get; private set; }
    public IReadOnlyList<UIButton> LevelButtons => _menu.Levels;
    public UIButton StartButton => _menu.Start;

    protected override void Load()
    {
        _marker = Scene.Add(Primitives.Cube(), color: new(0, .85f, 1));
        Camera.Follow(_marker);
        LayoutMenu();
        _buttonAreas = [.. _menu.Levels.Select(button => button.Bounds), _menu.Start.Bounds];
    }

    protected override void Update(float deltaTime)
    {
        LayoutMenu();
        _marker.Visible = Started;
    }

    protected override bool HandleInput(in InputEvent input)
    {
        if (Started)
            return false;

        var point = new Vector2(input.X, input.Y);
        switch (input.Kind)
        {
            case InputEventKind.MousePosition:
                Focus(ButtonAt(point));
                return true;
            case InputEventKind.MouseButton when input.Code == 0:
                var index = ButtonAt(point);
                if (input.IsDown)
                    _pressed = index;
                else if (index == _pressed && Focus(index))
                    _menu.Activate();
                return true;
            case InputEventKind.Key when input.IsDown && input.Key is KeyCode.Up or KeyCode.Down:
                var step = input.Key == KeyCode.Up ? -1 : 1;
                Focus((_menu.FocusedIndex + step + LevelCount) % LevelCount);
                return true;
            case InputEventKind.Key when input.IsDown && !input.IsRepeat && input.Key == KeyCode.Enter:
                _menu.Activate();
                return true;
            default:
                return false;
        }
    }

    protected override void Restart()
    {
        SelectedLevel = -1;
        Started = false;
        StartButton.Enabled(false);
        _menu.ResetFocus();
    }

    protected override void ConfigureRenderer(IViewportRenderer renderer) => renderer.SetUIFontAtlases(_fonts);

    protected override void Draw(IViewportRenderer renderer)
    {
        _drawList.Begin();
        if (!Started)
        {
            _menu.Draw(_drawList, _fonts);
            _drawList.ScaleSince(0, 0, (float)Window.FramebufferWidth / Window.Width);
        }
        renderer.SetUIDrawList(_drawList);
    }

    private void LayoutMenu() => _menu.Layout(new UIRect(0, 0, Window.Width, Window.Height));

    private int ButtonAt(Vector2 point) => Array.FindIndex(_buttonAreas, area => area.Contains(point));

    private bool Focus(int index)
    {
        if (index < 0)
            return false;
        var button = index < LevelCount ? LevelButtons[index] : StartButton;
        if (!button.IsEnabled)
            return false;
        button.Focus();
        return true;
    }

    private void Choose(int level)
    {
        SelectedLevel = level;
        StartButton.Enabled(true);
    }

    private void Begin() => Started = true;
}

sealed class LevelMenu(int count, Action<int> choose, Action start) : UIScreen
{
    public UIButton[] Levels { get; } = new UIButton[count];
    public UIButton Start { get; private set; }

    protected override UIElement Build()
    {
        var rows = new UIElement[count + 4];
        rows[0] = Heading("Select a level");
        rows[1] = Label("Pick one, then press Start");
        for (var i = 0; i < count; i++)
        {
            var level = i;
            rows[i + 2] = Levels[i] = Button($"Level {i + 1}").OnActivate(() => choose(level));
        }
        rows[^2] = Spacer(16);
        rows[^1] = Start = Button("Start").Enabled(false).OnActivate(start);
        return Panel(Column(rows).Spacing(8)).Width(360).Padding(16).Anchor(UIAnchor.Center);
    }
}
