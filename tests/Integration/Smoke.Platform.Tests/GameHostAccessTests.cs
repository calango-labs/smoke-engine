using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GameHostAccessTests
{
    private enum Act { Jump }

    private sealed class OwnedService(List<string> log) : IDisposable
    {
        public void Dispose() => log.Add("service disposed");
    }

    private sealed class Presenter(List<string> log) : GameSubsystem, IRenderSubsystem, IRendererResourceOwner
    {
        public RenderStepContext Last { get; private set; }
        protected override void OnInitialize() => log.Add("presenter loaded");
        public void OnRender(in RenderStepContext context)
        {
            Last = context;
            log.Add("presenter drawn");
        }
        public void ReleaseRendererResources() => log.Add("presenter released");
    }

    private sealed class HostedGame : Game
    {
        public List<string> Log { get; } = [];
        public Presenter Presenter { get; }
        public bool FailConfigure { get; init; }
        public OwnedService? Service { get; private set; }

        public HostedGame() => Presenter = new(Log);

        protected override void Configure(GameHostBuilder host)
        {
            Log.Add("configure");
            var service = new OwnedService(Log);
            host.UseOwned(service).UseService(service).AddSubsystem(Presenter);
            if (FailConfigure)
                throw new InvalidOperationException("Configure failed.");
        }

        protected override void Load()
        {
            Service = Services.GetRequired<OwnedService>();
            Log.Add("load");
        }

        protected override void Update(float deltaTime) { }
        protected override void Draw(IViewportRenderer renderer) => Log.Add("game drawn");
        protected override void Unload() => Log.Add("unload");
    }

    private sealed class ActionGame : Game
    {
        private readonly InputActionMap<Act> _input = new();
        public int Jumps { get; private set; }
        public int Steps { get; private set; }

        public ActionGame()
        {
            _input.AddDefaultBinding(Act.Jump, InputBinding.FromKey(KeyCode.Space));
            _input.AddDefaultBinding(Act.Jump, InputBinding.FromGamepadButton(GamepadButton.A));
        }

        protected internal override bool HandleInput(in InputEvent input)
        {
            _input.Process(in input);
            return false;
        }

        protected override void Update(float deltaTime)
        {
            Steps++;
            if (_input.WasPressed(Act.Jump))
                Jumps++;
            _input.EndStep();
        }
    }

    [Fact]
    public void AGameRegistersSubsystemsThatLoadDrawAndReleaseWithIt()
    {
        var game = new HostedGame();
        var renderer = new RecordingViewportRenderer();
        var window = new GameWindow(game);
        Assert.NotNull(game.Service);
        window.Initialize(renderer);
        window.Present(renderer, window.StepFrame(0));
        window.OnShutdown(renderer);
        window.Dispose();

        Assert.Equal(["configure", "load", "presenter loaded", "presenter drawn", "game drawn",
            "presenter released", "unload", "service disposed"], game.Log);
        Assert.Same(renderer, game.Presenter.Last.Renderer);
        Assert.Equal(renderer.SubmittedCamera.Eye, game.Presenter.Last.CameraEye);
        Assert.Equal((1280u, 720u), (game.Presenter.Last.DrawableWidth, game.Presenter.Last.DrawableHeight));
    }

    [Fact]
    public void AFailedConfigureReleasesOwnedServicesOnce()
    {
        var game = new HostedGame { FailConfigure = true };

        Assert.Throws<InvalidOperationException>(() => new GameWindow(game));

        Assert.Equal(["configure", "service disposed"], game.Log);
    }

    [Theory]
    [InlineData(1.0 / 240)]
    [InlineData(1.0 / 60)]
    [InlineData(1.0 / 20)]
    public void AnActionPressReachesOneStepAtAnyFrameRate(double frameSeconds)
    {
        var game = new ActionGame();
        using var window = new GameWindow(game);
        for (int press = 0; press < 5; press++)
        {
            // Released within the same frame, so polling the held key would miss it.
            var source = press % 2 == 0
                ? new InputEvent(InputEventKind.Key, (int)KeyCode.Space, IsDown: true)
                : InputEvent.FromGamepadButton(GamepadButton.A, true);
            window.ProcessInput(in source);
            var release = source with { IsDown = false };
            window.ProcessInput(in release);
            for (double elapsed = 0; elapsed < 0.1; elapsed += frameSeconds)
                window.StepFrame(frameSeconds);
        }

        Assert.Equal(5, game.Jumps);
        Assert.True(game.Steps > 5);
    }
}
