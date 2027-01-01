using Smoke.Core;
using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Platform;
using Smoke.Runtime;
using System.Diagnostics;
using System.Numerics;

namespace Smoke;

/// <summary>Adapts a game to the runtime. Step can also drive a simulation without a window.</summary>
public class GameWindow : IRuntimeApplication<IViewportRenderer>, IDisposable, IAsyncDisposable
{
    private readonly Game _game;
    private readonly GameHost _host;
    private readonly GameConfiguration _configuration;
    private long _last;
    private Vector3 _direction;
    private bool _disposed;

    public virtual bool MeasureFrameAllocations => false;
    public ApplicationWindow Window { get; }
    internal GameHost Host => _host;

    /// <summary>Calls Load synchronously. For LoadAsync and UnloadAsync, use CreateAsync and await using.</summary>
    public GameWindow(Game game, GameOptions? options = null)
        : this(game, options is null ? GameOptions.CreateDefault() : options.ValidateAndFreeze(), initialize: true, configureHost: null)
    {
    }

    /// <summary>Defers loading to the runtime's cancellable PrepareAsync when requested by a derived window.</summary>
    protected GameWindow(Game game, GameOptions options, bool deferLoad)
        : this(game, options.ValidateAndFreeze(), initialize: !deferLoad, configureHost: null)
    {
    }

    private GameWindow(Game game, GameConfiguration configuration, bool initialize, Action<GameHostBuilder>? configureHost)
    {
        ArgumentNullException.ThrowIfNull(game);
        _game = game;
        _configuration = configuration;
        Window = new ApplicationWindow(configuration.Window);
        game.AttachWindow(Window);
        game.AttachGraphics(configuration.Graphics);
        using var builder = new GameHostBuilder();
        builder.AddSubsystem(new StepBoundary(game));
        builder.AddSubsystem(game);
        game.ConfigureHost(builder);
        configureHost?.Invoke(builder);
        _host = builder.Build();
        if (initialize)
            _host.Initialize();
    }

    public static ValueTask<GameWindow> CreateAsync(
        Game game,
        GameOptions? options = null,
        CancellationToken cancellationToken = default) =>
        CreateAsync(game, options, configureHost: null, cancellationToken);

    internal static async ValueTask<GameWindow> CreateAsync(
        Game game,
        GameOptions? options,
        Action<GameHostBuilder>? configureHost,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(game);
        cancellationToken.ThrowIfCancellationRequested();
        var configuration = options is null ? GameOptions.CreateDefault() : options.ValidateAndFreeze();
        var window = new GameWindow(game, configuration, initialize: false, configureHost);
        try
        {
            await window._host.InitializeAsync(cancellationToken);
            return window;
        }
        catch
        {
            await window.DisposeAsync();
            throw;
        }
    }

    internal static GameWindow CreateUnloaded(Game game, GameConfiguration configuration) =>
        new(game, configuration, initialize: false, configureHost: null);

    internal RuntimeOptions CreateRuntimeOptions() => new()
    {
        Resizable = _configuration.Window.Resizable
    };

    public virtual void OnWindowCreated(IApplicationWindow window) => Window.Attach(window);

    public virtual ValueTask PrepareAsync(Action<float> reportProgress, CancellationToken cancellationToken)
    {
        if (_host.IsInitialized)
            return ValueTask.CompletedTask;
        Window.BeginPrepare();
        return _host.InitializeAsync(cancellationToken);
    }

    public virtual void Initialize(IViewportRenderer renderer)
    {
        Window.EndPrepareAndFlush();
        renderer.VSyncEnabled = _configuration.Window.VSync;
        _game.InitializeView(renderer);
        _last = Stopwatch.GetTimestamp();
    }

    public bool ProcessInput(IViewportRenderer renderer, in InputEvent input) =>
        ProcessInput(in input);

    internal bool ProcessInput(in InputEvent input)
    {
        if (_game.HandleInput(in input)) return !Window.IsCloseRequested;
        if (input.Kind != InputEventKind.Key || !input.IsDown || input.IsRepeat) return true;
        if (input.Key == KeyCode.R) Restart();
        if (input.Key == KeyCode.Escape)
        {
            Window.Close();
            return false;
        }
        return true;
    }

    public void Restart()
    {
        _direction = Vector3.Zero;
        _game.ResetGame();
    }

    public virtual void UpdateInput(KeyboardState keyboard, GamepadState gamepad) =>
        _direction = new(keyboard.Axis(KeyCode.D, KeyCode.A), keyboard.Axis(KeyCode.E, KeyCode.Q),
            keyboard.Axis(KeyCode.S, KeyCode.W));

    public void Step(double elapsedSeconds, Vector3 movement) =>
        StepFrame(elapsedSeconds, movement);

    internal SimulationFrameStep StepFrame(double elapsedSeconds, Vector3 movement, bool? pauseOverride = null)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(movement);
        if (pauseOverride == true)
            return _host.StepFrame(elapsedSeconds, true);
        _game.Move(movement);
        return _host.StepFrame(elapsedSeconds, pauseOverride);
    }

    internal SimulationFrameStep StepFrame(double elapsedSeconds, bool? pauseOverride = null) =>
        StepFrame(elapsedSeconds, _direction, pauseOverride);

    public virtual void Update(IViewportRenderer renderer, bool drawable)
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(_last, now).TotalSeconds;
        _last = now;
        if (!drawable)
        {
            StepFrame(elapsed, pauseOverride: true);
            return;
        }
        Present(renderer, StepFrame(elapsed));
    }

    internal void Present(IViewportRenderer renderer, in SimulationFrameStep step) => _game.Present(renderer, _host, in step);

    public virtual void Update(IViewportRenderer renderer, uint drawableWidth, uint drawableHeight)
    {
        Window.SyncSize(drawableWidth, drawableHeight);
        Update(renderer, drawableWidth != 0 && drawableHeight != 0);
    }

    public virtual bool OnPresented(IApplicationWindow window, IViewportRenderer renderer, RuntimeFrameTiming timing)
    {
        if (!Window.IsAttached)
            Window.FlushTitle(window);
        return !Window.IsCloseRequested;
    }

    public virtual void OnShutdown(IViewportRenderer renderer) => _host.ReleaseRendererResources();

    public virtual void OnWindowDisposing() => Window.Detach();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _host.Dispose();
        }
        finally
        {
            Window.MarkDisposed();
        }
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            await _host.DisposeAsync();
        }
        finally
        {
            Window.MarkDisposed();
        }
        GC.SuppressFinalize(this);
    }
}
