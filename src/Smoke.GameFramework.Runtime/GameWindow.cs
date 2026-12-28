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

    /// <summary>Calls Load synchronously. For LoadAsync and UnloadAsync, use CreateAsync and await using.</summary>
    public GameWindow(Game game, GameOptions? options = null)
        : this(game, options is null ? GameOptions.CreateDefault() : options.ValidateAndFreeze(), initialize: true)
    {
    }

    private GameWindow(Game game, GameConfiguration configuration, bool initialize)
    {
        ArgumentNullException.ThrowIfNull(game);
        _game = game;
        _configuration = configuration;
        Window = new ApplicationWindow(configuration.Window);
        game.AttachWindow(Window);
        game.AttachGraphics(configuration.Graphics);
        using var builder = new GameHostBuilder();
        _host = builder.AddSubsystem(game).Build();
        if (initialize)
            _host.Initialize();
    }

    public static async ValueTask<GameWindow> CreateAsync(
        Game game,
        GameOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        cancellationToken.ThrowIfCancellationRequested();
        var configuration = options is null ? GameOptions.CreateDefault() : options.ValidateAndFreeze();
        var window = new GameWindow(game, configuration, initialize: false);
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
        new(game, configuration, initialize: false);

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

    public bool ProcessInput(IViewportRenderer renderer, in InputEvent input)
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

    public void Step(double elapsedSeconds, Vector3 movement)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(movement);
        _game.Move(movement);
        _host.StepFrame(elapsedSeconds);
    }

    public virtual void Update(IViewportRenderer renderer, bool drawable)
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(_last, now).TotalSeconds;
        _last = now;
        if (!drawable)
        {
            _host.StepFrame(elapsed, true);
            return;
        }
        Step(elapsed, _direction);
        _game.Present(renderer);
    }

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
