using Smoke.Camera;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Runtime;
using System.Numerics;

namespace Smoke;

/// <summary>Optional fixed-step game entry point. The window owns one game and its host.</summary>
public abstract class Game : GameSubsystem
{
    private ApplicationWindow? _window;
    private GraphicsConfiguration? _graphicsConfiguration;
    private GraphicsQualityProfile? _graphicsProfile;
    private readonly Lock _graphicsLock = new();
    private GraphicsQualitySettings _pendingGraphicsQuality;
    private int _hasPendingGraphicsQuality;

    protected ApplicationWindow Window => _window ?? throw new InvalidOperationException(
        "Window is not available until the game is attached to a host.");
    public GraphicsQualitySettings GraphicsQuality { get; private set; } = GraphicsQualitySettings.Preset(GraphicsQualityLevel.High);
    public GraphicsQualityProfile GraphicsProfile => _graphicsProfile ??= new GraphicsQualityProfile();
    protected GameScene Scene { get; } = new();
    protected FollowCameraController Camera { get; } = new();
    protected Vector3 Movement { get; private set; }

    public static Task RunAsync<T>(Action<GameOptions>? configure = null, CancellationToken cancellationToken = default)
        where T : Game, new()
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configuration = GameOptions.ConfigureAndFreeze(configure);
        return RunAsyncCore<T>(configuration, cancellationToken);
    }

    public static Task RunAsync<T>(CancellationToken cancellationToken) where T : Game, new() =>
        RunAsync<T>(null, cancellationToken);

    private static async Task RunAsyncCore<T>(GameConfiguration configuration, CancellationToken cancellationToken)
        where T : Game, new()
    {
        await using var window = GameWindow.CreateUnloaded(new T(), configuration);
        await SmokeRuntime.RunAsync(
            configuration.Window.Title,
            configuration.Window.Width,
            configuration.Window.Height,
            window,
            options: window.CreateRuntimeOptions(),
            cancellationToken: cancellationToken);
    }

    protected virtual void Load() { }

    protected virtual ValueTask LoadAsync(CancellationToken cancellationToken)
    {
        Load();
        return ValueTask.CompletedTask;
    }

    protected abstract void Update(float deltaTime);
    protected virtual void Restart() { }
    protected virtual void Unload() { }

    protected virtual ValueTask UnloadAsync(CancellationToken cancellationToken)
    {
        Unload();
        return ValueTask.CompletedTask;
    }

    protected virtual void ConfigureRenderer(IViewportRenderer renderer) { }
    protected virtual void Draw(IViewportRenderer renderer) { }

    protected sealed override void OnInitialize()
    {
        Load();
        Scene.Seal();
    }

    protected sealed override async ValueTask OnInitializeAsync(CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken);
        Scene.Seal();
    }

    protected sealed override void OnShutdown() => Unload();

    protected sealed override ValueTask OnShutdownAsync(CancellationToken cancellationToken) =>
        UnloadAsync(cancellationToken);

    protected sealed override void OnFixedUpdate(in FixedStepContext step) => Update(step.StepSecondsF);

    /// <summary>Queues a graphics quality preset to be applied on the renderer thread before the next draw.</summary>
    public void SetGraphicsQuality(GraphicsQualityLevel preset) =>
        SetGraphicsQuality(GraphicsProfile.GetPreset(preset));

    /// <summary>Queues explicit graphics quality settings to be resolved and applied on the renderer thread before the next draw.</summary>
    public void SetGraphicsQuality(GraphicsQualitySettings settings)
    {
        settings.Validate();
        lock (_graphicsLock)
        {
            _pendingGraphicsQuality = settings;
            Volatile.Write(ref _hasPendingGraphicsQuality, 1);
        }
    }

    internal void AttachWindow(ApplicationWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (_window is not null)
            throw new InvalidOperationException($"Game '{GetType().Name}' is already attached to a window.");
        _window = window;
    }

    internal void AttachGraphics(GraphicsConfiguration configuration)
    {
        _graphicsConfiguration = configuration;
        _graphicsProfile = configuration.Profile;
    }

    internal void Move(Vector3 direction) => Movement = direction.LengthSquared() > 1
        ? Vector3.Normalize(direction) : direction;

    internal void ResetGame()
    {
        Movement = Vector3.Zero;
        Restart();
    }

    internal void InitializeView(IViewportRenderer renderer)
    {
        var profile = GraphicsProfile;
        GraphicsQualitySettings initial;
        if (_graphicsConfiguration is { } cfg)
        {
            if (cfg.InitialSettings is { } explicitSettings)
            {
                initial = explicitSettings;
            }
            else if (cfg.AutoDetectPreset && renderer is IGraphicsDeviceProbe probe)
            {
                var devices = probe.EnumerateDevices();
                var device = devices.Count > 0 ? devices[0] : null;
                initial = profile.GetPreset(GraphicsQualitySettings.SuggestPreset(device));
            }
            else
            {
                initial = profile.GetPreset(cfg.DefaultPreset);
            }
        }
        else
        {
            initial = profile.GetPreset(GraphicsQualityLevel.High);
        }

        GraphicsQuality = profile.Apply(renderer, initial);
        Volatile.Write(ref _hasPendingGraphicsQuality, 0);
        ConfigureRenderer(renderer);
        Scene.Initialize(renderer);
    }

    internal void Present(IViewportRenderer renderer)
    {
        if (Volatile.Read(ref _hasPendingGraphicsQuality) != 0)
        {
            GraphicsQualitySettings pending;
            lock (_graphicsLock)
            {
                pending = _pendingGraphicsQuality;
                Volatile.Write(ref _hasPendingGraphicsQuality, 0);
            }
            GraphicsQuality = GraphicsProfile.Apply(renderer, pending);
        }
        Scene.Draw(renderer);
        renderer.SetCamera(Camera.GetCamera());
        Draw(renderer);
    }
}
