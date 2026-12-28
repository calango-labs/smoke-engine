using Smoke;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Platform;
using Smoke.UI;
using System.Numerics;

await Game.RunAsync<BeaconRun>(options =>
{
    options.Window.Title = "Beacon Run";
    options.Window.Width = 1280;
    options.Window.Height = 720;
    options.Window.Resizable = true;
    options.Graphics.DefaultPreset = GraphicsQualityLevel.High;
});
return 0;

internal sealed class BeaconRun : Game
{
    private static readonly Vector3[] Targets = [new(0, 2, -12), new(5, 4, -24), new(-3, 2, -36)];
    private readonly ViewportOverlayRectangle[] _bars = new ViewportOverlayRectangle[Targets.Length];
    private Entity _ship, _beacon, _shadow, _marker;
    private PauseMenu _menu = null!;
    private MsdfFontAtlasSet _fonts = null!;
    private readonly UIDrawList _drawList = new(maxGlyphs: 128, maxPanels: 8);
    private bool _paused;
    private int Score { get; set; }
    private Vector3 Position => _ship.Position;
    private Vector3 ToBeacon => _beacon.Position - Position;

    protected override void Load()
    {
        _fonts = MsdfFontAtlasSet.CreateMonospaceFallback();
        _menu = new PauseMenu(Resume, Restart, Window.Close);
        Course.Build(Scene);
        _ship = Course.CreateShip(Scene);
        _shadow = Scene.Add(Primitives.Box(new(1.8f, .02f, .8f)), default, new(.01f, .04f, .09f));
        _beacon = Scene.Add(Primitives.Box(new(.85f, 1.8f, .85f)), default, new(1, .65f, .05f));
        _marker = Scene.Add(Primitives.Box(new(1.6f, .04f, 1.6f)), default, new(1, .5f, .05f));
        Camera.Follow(_ship);
        Camera.TargetOffset = new(0, 0, -4);
        Camera.Distance = MathF.Sqrt(137);
        Restart();
    }

    protected override void Restart()
    {
        Resume();
        _ship.Position = new(0, 2, 0);
        _shadow.Position = new(0, .06f, 0);
        SetScore(0);
    }

    protected override void Update(float deltaTime)
    {
        if (_paused || Score == Targets.Length) return;
        _ship.Position = Vector3.Clamp(Position + Movement * (8 * deltaTime), new(-30, .5f, -50), new(30, 20, 10));
        _shadow.Position = Position with { Y = .06f };
        if (ToBeacon.LengthSquared() <= 1.5f) SetScore(Score + 1);
    }

    private void SetScore(int score)
    {
        Score = score;
        bool playing = score < Targets.Length;
        _beacon.Visible = _marker.Visible = playing;
        if (playing)
        {
            _beacon.Position = Targets[score];
            _marker.Position = Targets[score] with { Y = .06f };
        }
        Window.Title = playing ? Titles[score] : "Beacon Run   |   Course complete!   3/3   |   R to fly again   Esc pause";
        for (int i = 0; i < _bars.Length; i++)
            _bars[i] = new(new Vector4(24 + i * 54, 24, 48, 9),
                i < score ? new(1, .72f, .15f, 1) : new(.11f, .16f, .22f, 1));
    }

    private static readonly string[] Titles = Enumerable.Range(0, Targets.Length)
        .Select(i => $"Beacon Run   |   Gold beacons {i}/{Targets.Length}   |   WASD move   Q/E down/up   R restart   Esc pause").ToArray();

    private void Resume()
    {
        _paused = false;
        _menu.CancelPointer();
    }

    protected override bool HandleInput(in InputEvent input)
    {
        if (input.IsDown && !input.IsRepeat &&
            (input.Kind == InputEventKind.Key && input.Key == KeyCode.Escape ||
             input.Kind == InputEventKind.GamepadButton && input.GamepadButton == GamepadButton.Start))
        {
            if (_paused) Resume();
            else
            {
                _paused = true;
                _menu.Open(Window);
            }
            return true;
        }
        if (!_paused) return false;
        _menu.Handle(Window, in input);
        return true;
    }

    protected override void ConfigureRenderer(IViewportRenderer renderer)
    {
        Course.Configure(renderer);
        renderer.SetUIFontAtlases(_fonts);
    }

    protected override void Draw(IViewportRenderer renderer)
    {
        renderer.SetOverlayRectangles(_bars);
        if (_paused)
        {
            _drawList.Begin();
            _menu.Render(Window, new UICanvas(_drawList, _fonts));
        }
        renderer.SetUIDrawList(_paused ? _drawList : null);
    }
}
