using Smoke.Camera;
using Smoke.Core;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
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
    private ViewMotion _viewMotion;
    private bool _hasPresented;

    /// <summary>The window that runs this game. Unavailable in the constructor: reading it before the game is attached throws.</summary>
    protected ApplicationWindow Window => _window ?? throw new InvalidOperationException(
        "Window is not available until the game is attached to a host.");
    /// <summary>The effective settings last applied to the renderer, after locks. Change them with <see cref="SetGraphicsQuality(GraphicsQualityLevel)"/>.</summary>
    public GraphicsQualitySettings GraphicsQuality { get; private set; } = GraphicsQualitySettings.Preset(GraphicsQualityLevel.High);
    /// <summary>Presets, locks and mappers used to resolve quality changes. A running game holds its own copy of <see cref="GraphicsOptions.Profile"/>.</summary>
    public GraphicsQualityProfile GraphicsProfile => _graphicsProfile ??= new GraphicsQualityProfile();
    /// <summary>The scene drawn automatically each frame. Add entities during <see cref="Load"/>, and add or remove them in <see cref="Update"/> as the game needs.</summary>
    protected GameScene Scene { get; } = new();
    internal bool IsSceneSealed => Scene.IsSealed;
    /// <summary>The default camera, submitted through <see cref="GetViewCamera"/> each frame before <see cref="Draw"/>.</summary>
    protected FollowCameraController Camera { get; } = new();
    /// <summary>Movement held on the keyboard, with a length of at most 1.
    /// X is D minus A, Y is E minus Q, and Z is S minus W, so W points to -Z.</summary>
    protected Vector3 Movement { get; private set; }
    /// <summary>Progress of the drawn frame from the last fixed step to the next, from 0 to 1. Read it in <see cref="Draw"/>.</summary>
    /// <remarks><see cref="Scene"/> and the view camera are already blended with it. It is 1 while the simulation is paused, which draws the current state.</remarks>
    protected float InterpolationAlpha { get; private set; } = 1f;

    /// <summary>Creates the game, opens its window and runs until the window closes.</summary>
    /// <remarks>
    /// Call it from the main thread, which owns the window and renderer until the game ends. Supports Windows and macOS.
    /// To run game logic without a window, use <see cref="GameWindow"/> and its Step method.
    /// </remarks>
    /// <param name="configure">Sets options before the window is created. Later changes to the options have no effect.</param>
    /// <param name="cancellationToken">Ends the game and cancels the returned task.</param>
    /// <exception cref="PlatformNotSupportedException">The platform is neither Windows nor macOS.</exception>
    public static Task RunAsync<T>(Action<GameOptions>? configure = null, CancellationToken cancellationToken = default)
        where T : Game, new() =>
        RunAsync(static () => new T(), configure, cancellationToken);

    /// <summary>Runs the game with default options until the window closes or <paramref name="cancellationToken"/> is canceled.</summary>
    public static Task RunAsync<T>(CancellationToken cancellationToken) where T : Game, new() =>
        RunAsync<T>(null, cancellationToken);

    /// <summary>Creates the game with <paramref name="createGame"/>, opens its window and runs until the window closes.</summary>
    /// <remarks>Use it to pass launch options to the game's constructor. The threading rules of
    /// <see cref="RunAsync{T}(Action{GameOptions}, CancellationToken)"/> apply.</remarks>
    /// <param name="createGame">Returns a new game. Runs once on the calling thread, before the window opens. Load resources in <see cref="Load"/>, not here.</param>
    /// <param name="configure">Sets options before the game is created. Later changes to the options have no effect.</param>
    /// <param name="cancellationToken">Ends the game and cancels the returned task.</param>
    public static Task RunAsync(Func<Game> createGame, Action<GameOptions>? configure = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(createGame);
        cancellationToken.ThrowIfCancellationRequested();
        var configuration = GameOptions.ConfigureAndFreeze(configure);
        return RunAsyncCore(createGame, configuration, cancellationToken);
    }

    private static async Task RunAsyncCore(Func<Game> createGame, GameConfiguration configuration, CancellationToken cancellationToken)
    {
        var game = createGame() ?? throw new InvalidOperationException("The function that creates the game returned null.");
        await using var window = GameWindow.CreateUnloaded(game, configuration);
        await SmokeRuntime.RunAsync(
            configuration.Window.Title,
            configuration.Window.Width,
            configuration.Window.Height,
            window,
            options: window.CreateRuntimeOptions(),
            cancellationToken: cancellationToken);
    }

    /// <summary>Override to add subsystems, modules and services to the host that runs this game, such as weather, physics or audio cues.
    /// Runs once, before <see cref="Load"/>, on the thread that creates the game's window.</summary>
    /// <remarks>
    /// The game is registered first. Subsystems with the same <see cref="GameSubsystem.ExecutionOrder"/> load and update after it.
    /// Register disposable services with <see cref="GameHostBuilder.UseOwned"/> to have the host release them.
    /// </remarks>
    protected virtual void Configure(GameHostBuilder host) { }

    /// <summary>Override to create entities and load resources. Runs once, before the first <see cref="Update"/>.</summary>
    /// <remarks>
    /// <see cref="RunAsync{T}(Action{GameOptions}, CancellationToken)"/> calls it on a worker thread while the window shows a loading screen.
    /// Do not call the renderer here. Use <see cref="ConfigureRenderer"/> instead.
    /// <see cref="Restart"/> is not called afterwards, so call it from here to share the initial setup.
    /// </remarks>
    protected virtual void Load() { }

    /// <summary>Asynchronous alternative to <see cref="Load"/>, with the same threading rules. The default implementation calls Load.</summary>
    /// <param name="cancellationToken">Canceled when the window closes during loading.</param>
    protected virtual ValueTask LoadAsync(CancellationToken cancellationToken)
    {
        Load();
        return ValueTask.CompletedTask;
    }

    /// <summary>Return true to consume a window event before default restart and exit shortcuts.
    /// Called once per event on the window thread. Held movement keys are polled separately.</summary>
    /// <remarks>
    /// To read actions in <see cref="Update"/>, pass the event to <see cref="InputActionMap{TAction}.Process"/> here and call
    /// <see cref="InputActionMap{TAction}.EndStep"/> at the end of Update. Each press then reaches exactly one step at any frame rate.
    /// </remarks>
    protected internal virtual bool HandleInput(in InputEvent input) => false;

    /// <summary>Advances the game by one fixed step. It can run zero or several times per rendered frame, and does not run while paused or minimized.</summary>
    /// <param name="deltaTime">The constant step duration in seconds, 1/60 by default. It is not the frame time.</param>
    protected abstract void Update(float deltaTime);
    /// <summary>Override to return the game to its initial state. Called when R is pressed, unless <see cref="HandleInput"/> consumes the key.
    /// Entities stay in the scene, so reset their positions and visibility here, and remove the ones added during play.</summary>
    protected virtual void Restart() { }
    /// <summary>Override to release resources when the game ends. It also runs when loading fails, so some fields may still be unset.</summary>
    protected virtual void Unload() { }

    /// <summary>Asynchronous alternative to <see cref="Unload"/>. The default implementation calls Unload.</summary>
    /// <param name="cancellationToken">Not canceled during normal shutdown.</param>
    protected virtual ValueTask UnloadAsync(CancellationToken cancellationToken)
    {
        Unload();
        return ValueTask.CompletedTask;
    }

    /// <summary>Override to set up lighting, atmosphere and other renderer state. Runs once on the renderer thread,
    /// after <see cref="Load"/> and the initial graphics quality, and before the scene is uploaded.</summary>
    protected virtual void ConfigureRenderer(IViewportRenderer renderer) { }
    /// <summary>Override to submit per-frame rendering such as overlays or a custom camera. Runs once per rendered frame on the renderer thread,
    /// after the frame's updates and after <see cref="Scene"/> and <see cref="GetViewCamera"/> are submitted. Change game state in <see cref="Update"/>.</summary>
    /// <remarks>The scene is drawn between the last two steps. Blend other moving things with <see cref="InterpolationAlpha"/> to keep them aligned with it.</remarks>
    protected virtual void Draw(IViewportRenderer renderer) { }

    /// <summary>The camera submitted each frame, also for tools and tests to read. Override to use another camera than <see cref="Camera"/>.</summary>
    /// <remarks>Read it without advancing camera state: update the camera in <see cref="Update"/>. A camera set in
    /// <see cref="Draw"/> with <see cref="ISceneRenderQueue.SetCamera"/> replaces the submitted one and is not reported here.
    /// The submitted camera blends changes made in <see cref="Update"/> across the step. Changes made elsewhere, such as in
    /// <see cref="HandleInput"/>, show at once. Call <see cref="CutView"/> when the view jumps.</remarks>
    public virtual Camera3D GetViewCamera() => Camera.GetCamera();

    /// <summary>Shows the next view at once instead of blending to it. Call it in <see cref="Update"/> when the camera jumps,
    /// such as on a teleport or a change of camera. <see cref="Entity.ResetMotion"/> does the same for an entity.</summary>
    protected void CutView() => _viewMotion.Cut();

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

    internal void ConfigureHost(GameHostBuilder host) => Configure(host);

    internal void BeginStep()
    {
        Scene.BeginStep();
        // Without a drawn frame there is no view to blend from, and the camera may not be set up yet.
        if (_hasPresented)
            _viewMotion.BeginStep(GetViewCamera());
    }

    internal void EndSteps(bool stepped)
    {
        Scene.EndSteps();
        if (stepped && _hasPresented)
            _viewMotion.EndSteps(GetViewCamera());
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
        CutView();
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

    internal void Present(IViewportRenderer renderer, GameHost host, in SimulationFrameStep step)
    {
        if (TryTakeGraphicsQuality(out var pending))
            GraphicsQuality = GraphicsProfile.Apply(renderer, pending);
        float alpha = InterpolationAlpha = step.IsSimulationPaused ? 1f : Math.Clamp((float)step.InterpolationAlpha, 0f, 1f);
        Scene.Draw(renderer, alpha);
        var camera = _viewMotion.Blend(GetViewCamera(), alpha);
        renderer.SetCamera(in camera);
        host.RenderFrame(new RenderStepContext(
            renderer,
            camera.Eye,
            (float)step.RenderDeltaSeconds,
            alpha,
            step.IsSimulationPaused,
            DrawableWidth: (uint)Window.FramebufferWidth,
            DrawableHeight: (uint)Window.FramebufferHeight));
        Draw(renderer);
        _hasPresented = true;
    }
}
