using Smoke.Core;

namespace Smoke.Hosting;

/// <summary>
/// Shared runtime context injected into every <see cref="GameSubsystem"/> attached to a <see cref="GameHost"/>.
/// </summary>
public sealed class GameContext
{
    internal GameContext(GameServiceRegistry services, GameEventBus events, SimulationClock clock)
    {
        Services = services;
        Events = events;
        Clock = clock;
    }

    public GameServiceRegistry Services { get; }
    public GameEventBus Events { get; }
    public SimulationClock Clock { get; }
}

[Flags]
internal enum UpdatePhases : byte
{
    None = 0,
    FixedUpdate = 1,
    Update = 2,
    LateUpdate = 4,
    All = FixedUpdate | Update | LateUpdate
}

/// <summary>
/// Base class for modular gameplay systems managed by <see cref="GameHost"/>.
/// Subclasses override only the lifecycle hooks they need (Template Method pattern).
/// </summary>
public abstract class GameSubsystem : IDisposable, IAsyncDisposable
{
    private GameContext? _context;
    private bool _disposed;

    /// <summary>Lower values run earlier in every phase. Ties preserve registration order.</summary>
    public virtual int ExecutionOrder => 0;

    /// <summary>Allows temporarily disabling fixed/update/late-update callbacks without detaching the subsystem.</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>The host context providing access to services, events, and the simulation clock.</summary>
    protected GameContext Context => _context ?? throw new InvalidOperationException(
        $"Subsystem '{GetType().Name}' has not been attached to a {nameof(GameHost)} yet.");

    protected GameServiceRegistry Services => Context.Services;
    protected GameEventBus Events => Context.Events;
    protected SimulationClock Clock => Context.Clock;

    internal void Attach(GameContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_context is not null)
            throw new InvalidOperationException($"Subsystem '{GetType().Name}' is already attached to a {nameof(GameHost)}.");
        _context = context;
    }

    // External and open types may override any callback without running Smoke's generator.
    internal virtual UpdatePhases Phases => UpdatePhases.All;

    internal void InvokeRegisterServices() => OnRegisterServices(Services);
    internal void InvokeInitialize() => OnInitialize();
    internal ValueTask InvokeInitializeAsync(CancellationToken cancellationToken) => OnInitializeAsync(cancellationToken);
    internal void InvokeFixedUpdate(in FixedStepContext step) => OnFixedUpdate(in step);
    internal void InvokeUpdate(in FrameStepContext frame) => OnUpdate(in frame);
    internal void InvokeLateUpdate(in FrameStepContext frame) => OnLateUpdate(in frame);

    /// <summary>
    /// Publish borrowed roles of the selected subsystem before the registry freezes.
    /// Resolve dependencies and acquire disposable resources in OnInitialize instead.
    /// </summary>
    protected virtual void OnRegisterServices(GameServiceRegistry services) { }

    protected virtual void OnInitialize() { }
    protected virtual ValueTask OnInitializeAsync(CancellationToken cancellationToken)
    {
        OnInitialize();
        return ValueTask.CompletedTask;
    }
    protected virtual void OnFixedUpdate(in FixedStepContext step) { }
    protected virtual void OnUpdate(in FrameStepContext frame) { }
    protected virtual void OnLateUpdate(in FrameStepContext frame) { }
    protected virtual void OnShutdown() { }
    protected virtual ValueTask OnShutdownAsync(CancellationToken cancellationToken)
    {
        OnShutdown();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        OnShutdown();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        await OnShutdownAsync(CancellationToken.None);
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Optional rendering hook implemented by <see cref="GameSubsystem"/> instances that participate
/// in <see cref="GameHost.RenderFrame"/> in deterministic <see cref="GameSubsystem.ExecutionOrder"/>.
/// </summary>
public interface IRenderSubsystem
{
    void OnRender(in RenderStepContext context);
}

/// <summary>
/// Composable unit of services and subsystems registered into a <see cref="GameHostBuilder"/>
/// (analogous to an EF Core options extension or a Bevy Plugin).
/// </summary>
public interface IGameModule
{
    void Configure(GameHostBuilder builder);
}
