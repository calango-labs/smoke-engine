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

    /// <summary>Services shared by the subsystems of the host. Registration closes before initialization.</summary>
    public GameServiceRegistry Services { get; }
    /// <summary>Events shared by the subsystems of the host. Cleared at the end of every frame.</summary>
    public GameEventBus Events { get; }
    /// <summary>The clock that drives fixed steps and pausing.</summary>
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

    /// <summary>Shortcut for <see cref="GameContext.Services"/>. Throws before the subsystem is attached.</summary>
    protected GameServiceRegistry Services => Context.Services;
    /// <summary>Shortcut for <see cref="GameContext.Events"/>. Throws before the subsystem is attached.</summary>
    protected GameEventBus Events => Context.Events;
    /// <summary>Shortcut for <see cref="GameContext.Clock"/>. Throws before the subsystem is attached.</summary>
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

    /// <summary>Override to resolve services and acquire resources. Runs once, in <see cref="ExecutionOrder"/>.</summary>
    protected virtual void OnInitialize() { }
    /// <summary>Used instead of <see cref="OnInitialize"/> when the host initializes asynchronously. The default implementation calls OnInitialize.</summary>
    protected virtual ValueTask OnInitializeAsync(CancellationToken cancellationToken)
    {
        OnInitialize();
        return ValueTask.CompletedTask;
    }
    /// <summary>Override for deterministic simulation. Runs zero or more times per frame with a constant step, and not while paused.</summary>
    protected virtual void OnFixedUpdate(in FixedStepContext step) { }
    /// <summary>Override for per-frame work. Runs once per frame after all fixed steps, even while the simulation is paused.</summary>
    protected virtual void OnUpdate(in FrameStepContext frame) { }
    /// <summary>Override for work that depends on the frame's final state, such as cameras. Runs once per frame after every OnUpdate, even while paused.</summary>
    protected virtual void OnLateUpdate(in FrameStepContext frame) { }
    /// <summary>Override to release resources. Runs once, in reverse initialization order, and also after a failed <see cref="OnInitialize"/>.</summary>
    protected virtual void OnShutdown() { }
    /// <summary>Used instead of <see cref="OnShutdown"/> when the host is disposed asynchronously. The default implementation calls OnShutdown.</summary>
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
