using Smoke.Camera;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Runtime;
using Smoke.Platform;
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
    internal bool IsSceneSealed => Scene.IsSealed;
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

    /// <summary>Return true to consume a window event before default restart and exit shortcuts.
    /// Called once per event on the window thread. Held movement keys are polled separately.</summary>
    protected internal virtual bool HandleInput(in InputEvent input) => false;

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
        if (TryTakeGraphicsQuality(out var pending))
        {
            initial = pending;
        }
        else if (_graphicsConfiguration is { } cfg)
        {
            initial = cfg.InitialSettings ?? profile.GetPreset(
                cfg.AutoDetectPreset && renderer.GetSelectedDevice() is { } device
                    ? GraphicsQualitySettings.SuggestPreset(device)
                    : cfg.DefaultPreset);
        }
        else
        {
            initial = profile.GetPreset(GraphicsQualityLevel.High);
        }

        GraphicsQuality = profile.Apply(renderer, initial);
        ConfigureRenderer(renderer);
        Scene.Initialize(renderer);
    }

    private bool TryTakeGraphicsQuality(out GraphicsQualitySettings settings)
    {
        settings = default;
        if (Volatile.Read(ref _hasPendingGraphicsQuality) == 0)
            return false;

        lock (_graphicsLock)
        {
            settings = _pendingGraphicsQuality;
            Volatile.Write(ref _hasPendingGraphicsQuality, 0);
            return true;
        }
    }

    internal void Present(IViewportRenderer renderer)
    {
        if (TryTakeGraphicsQuality(out var pending))
            GraphicsQuality = GraphicsProfile.Apply(renderer, pending);
        Scene.Draw(renderer);
        renderer.SetCamera(Camera.GetCamera());
        Draw(renderer);
    }
}
