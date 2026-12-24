using Smoke.Core;
using Smoke.Persistence;

namespace Smoke.Hosting;

/// <summary>
/// Core gameplay host orchestrating services, zero-allocation events, fixed-step simulation, and ordered
/// <see cref="GameSubsystem"/> execution. Can be constructed via <see cref="GameHostBuilder"/> or subclassed
/// (EF Core <c>DbContext</c> style) by overriding <see cref="OnConfiguring"/> and <see cref="ShouldPauseSimulation"/>.
/// </summary>
public class GameHost : IDisposable, IAsyncDisposable
{
    private readonly GameHostBuilder _builder;
    private GameContext? _context;
    private GameSubsystem[] _subsystems = [];
    private GameSubsystem[] _fixedUpdates = [];
    private GameSubsystem[] _updates = [];
    private GameSubsystem[] _lateUpdates = [];
    private (GameSubsystem Owner, IRenderSubsystem Render)[] _renderSubsystems = [];
    private ISaveParticipant[] _saveParticipants = [];
    private ulong _frameIndex;
    private int _started;
    private bool _initializing;
    private bool _initialized;
    private bool _disposed;

    /// <summary>
    /// Creates a subclassable <see cref="GameHost"/> whose configuration is supplied in <see cref="OnConfiguring"/>.
    /// </summary>
    protected GameHost()
    {
        _builder = new GameHostBuilder(forDerivedHost: true);
    }

    internal GameHost(GameHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _builder = builder;
    }

    private void RegisterSubsystems(GameSubsystem[] subsystems)
    {
        _subsystems = subsystems;
        _fixedUpdates = Array.FindAll(subsystems, static s => (s.Phases & UpdatePhases.FixedUpdate) != 0);
        _updates = Array.FindAll(subsystems, static s => (s.Phases & UpdatePhases.Update) != 0);
        _lateUpdates = Array.FindAll(subsystems, static s => (s.Phases & UpdatePhases.LateUpdate) != 0);
        _renderSubsystems = CollectRenderSubsystems(subsystems);
    }

    public bool IsInitialized => _initialized;
    public ulong FrameIndex => _frameIndex;
    public GameContext Context => _context ?? throw new InvalidOperationException(
        $"{nameof(GameHost)} must be initialized via {nameof(Initialize)} before accessing {nameof(Context)}.");

    public GameServiceRegistry Services => Context.Services;
    public GameEventBus Events => Context.Events;
    public SimulationClock Clock => Context.Clock;
    public ReadOnlySpan<GameSubsystem> Subsystems => _subsystems;
    public ReadOnlySpan<ISaveParticipant> SaveParticipants => _saveParticipants;

    /// <summary>
    /// Override in a derived game host to register default modules, services, and provider overrides
    /// before <see cref="Initialize"/> freezes the service registry.
    /// </summary>
    protected virtual void OnConfiguring(GameHostBuilder builder) { }

    /// <summary>
    /// Override to control whether simulation (fixed-step updates) should pause for the current frame.
    /// </summary>
    protected virtual bool ShouldPauseSimulation() => false;

    /// <summary>Optional hook called after all subsystems have initialized.</summary>
    protected virtual void OnInitialized() { }

    /// <summary>Optional hook called before subsystems are shut down.</summary>
    protected virtual void OnShuttingDown() { }

    /// <summary>Finalizes configuration, attaches subsystems, registers their services, freezes the registry and initializes all subsystems in order.</summary>
    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initializing || _initialized)
            throw new InvalidOperationException($"{nameof(GameHost)} is already initialized.");

        _initializing = true;
        try
        {
            OnConfiguring(_builder);
            _builder.Seal();

            var (context, subsystems) = _builder.BuildParts();
            foreach (var subsystem in subsystems)
                subsystem.Attach(context);
            foreach (var subsystem in subsystems)
                subsystem.InvokeRegisterServices();
            context.Services.Freeze();
            _context = context;
            RegisterSubsystems(subsystems);
            _saveParticipants = CollectSaveParticipants(subsystems, context.Services.GetContributors<ISaveParticipant>());

            while (_started < _subsystems.Length)
                _subsystems[_started++].InvokeInitialize();

            _initializing = false;
            _initialized = true;
            OnInitialized();
        }
        catch (Exception startup)
        {
            try { Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(startup, cleanup); }
            throw;
        }
    }

    /// <summary>Asynchronously initializes the host and all registered subsystems in order.</summary>
    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initializing || _initialized)
            throw new InvalidOperationException($"{nameof(GameHost)} is already initialized.");

        _initializing = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            OnConfiguring(_builder);
            _builder.Seal();

            var (context, subsystems) = _builder.BuildParts();
            foreach (var subsystem in subsystems)
                subsystem.Attach(context);
            foreach (var subsystem in subsystems)
                subsystem.InvokeRegisterServices();
            context.Services.Freeze();
            _context = context;
            RegisterSubsystems(subsystems);
            _saveParticipants = CollectSaveParticipants(subsystems, context.Services.GetContributors<ISaveParticipant>());

            while (_started < _subsystems.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var subsystem = _subsystems[_started++];
                await subsystem.InvokeInitializeAsync(cancellationToken);
            }

            _initializing = false;
            _initialized = true;
            OnInitialized();
        }
        catch (Exception startup)
        {
            try { await DisposeAsync(); }
            catch (Exception cleanup) { throw new AggregateException(startup, cleanup); }
            throw;
        }
    }

    /// <summary>
    /// Registers every discovered <see cref="ISaveParticipant"/> (from subsystems and
    /// <see cref="GameHostBuilder.AddSaveParticipant"/> contributors) onto <paramref name="archive"/>.
    /// </summary>
    public void RegisterSaveParticipants(SaveArchiveBase archive)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
            throw new InvalidOperationException($"Call {nameof(Initialize)} before calling {nameof(RegisterSaveParticipants)}.");
        ArgumentNullException.ThrowIfNull(archive);

        var participants = _saveParticipants;
        for (var i = 0; i < participants.Length; i++)
            archive.RegisterParticipant(participants[i]);
    }

    /// <summary>
    /// Executes every enabled <see cref="IRenderSubsystem"/> in <see cref="GameSubsystem.ExecutionOrder"/>.
    /// </summary>
    public void RenderFrame(in RenderStepContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
            throw new InvalidOperationException($"Call {nameof(Initialize)} before calling {nameof(RenderFrame)}.");

        var renderers = _renderSubsystems;
        for (var i = 0; i < renderers.Length; i++)
        {
            var entry = renderers[i];
            if (entry.Owner.IsEnabled)
                entry.Render.OnRender(in context);
        }
    }

    /// <summary>
    /// Advances the host by one frame: runs 0..N fixed-step updates, one variable update,
    /// one late update, and clears per-frame events. Allocates nothing once event channels are warmed up.
    /// </summary>
    public SimulationFrameStep StepFrame(double rawDeltaSeconds, bool? pauseOverride = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized || _context is null)
            throw new InvalidOperationException($"Call {nameof(Initialize)} before calling {nameof(StepFrame)}.");

        var pauseSimulation = pauseOverride ?? ShouldPauseSimulation();
        var step = _context.Clock.Advance(rawDeltaSeconds, pauseSimulation);

        if (!step.IsSimulationPaused && step.FixedStepCount > 0)
        {
            var firstTickOfFrame = step.SimulationTick - (ulong)step.FixedStepCount + 1UL;
            var totalSteps = step.FixedStepCount;
            var fixedDt = step.FixedStepSeconds;

            for (var s = 0; s < totalSteps; s++)
            {
                var currentTick = firstTickOfFrame + (ulong)s;
                var fixedContext = new FixedStepContext(
                    StepSeconds: fixedDt,
                    TotalSimulationTimeSeconds: currentTick * fixedDt,
                    SimulationTick: currentTick,
                    StepIndexInFrame: s,
                    TotalStepsInFrame: totalSteps);

                for (var i = 0; i < _fixedUpdates.Length; i++)
                {
                    var subsystem = _fixedUpdates[i];
                    if (subsystem.IsEnabled)
                        subsystem.InvokeFixedUpdate(in fixedContext);
                }
            }
        }

        _frameIndex++;
        var frameContext = new FrameStepContext(
            RenderDeltaSeconds: step.RenderDeltaSeconds,
            SimulationDeltaSeconds: step.SimulationDeltaSeconds,
            InterpolationAlpha: step.InterpolationAlpha,
            TotalRenderTimeSeconds: _context.Clock.TotalRenderTimeSeconds,
            TotalSimulationTimeSeconds: _context.Clock.TotalSimulationTimeSeconds,
            FrameIndex: _frameIndex,
            SimulationTick: step.SimulationTick,
            FixedStepsExecuted: step.FixedStepCount,
            IsSimulationPaused: step.IsSimulationPaused);

        for (var i = 0; i < _updates.Length; i++)
        {
            var subsystem = _updates[i];
            if (subsystem.IsEnabled)
                subsystem.InvokeUpdate(in frameContext);
        }

        for (var i = 0; i < _lateUpdates.Length; i++)
        {
            var subsystem = _lateUpdates[i];
            if (subsystem.IsEnabled)
                subsystem.InvokeLateUpdate(in frameContext);
        }

        _context.Events.ClearAll();
        return step;
    }

    /// <summary>Finds the first registered subsystem assignable to <typeparamref name="T"/> without allocating.</summary>
    public bool TryGetSubsystem<T>(out T? subsystem)
        where T : GameSubsystem
    {
        var subsystems = _subsystems;
        for (var i = 0; i < subsystems.Length; i++)
        {
            if (subsystems[i] is T match)
            {
                subsystem = match;
                return true;
            }
        }

        subsystem = null;
        return false;
    }

    /// <summary>Returns the first registered subsystem assignable to <typeparamref name="T"/> or throws.</summary>
    public T GetRequiredSubsystem<T>()
        where T : GameSubsystem =>
        TryGetSubsystem<T>(out var subsystem)
            ? subsystem!
            : throw new InvalidOperationException($"No subsystem of type '{typeof(T).Name}' is registered on this {nameof(GameHost)}.");

    public void ReleaseRendererResources()
    {
        foreach (var subsystem in _subsystems)
            if (subsystem is IRendererResourceOwner owner)
                owner.ReleaseRendererResources();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        List<Exception>? errors = null;
        if (_initialized)
        {
            try { OnShuttingDown(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }

        while (_started > 0)
        {
            try { _subsystems[--_started].Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        _builder.Seal();
        _builder.Services.DisposeOwnedServices(ref errors);
        _initialized = false;
        _subsystems = _fixedUpdates = _updates = _lateUpdates = [];
        _renderSubsystems = [];
        _saveParticipants = [];
        GC.SuppressFinalize(this);
        if (errors is not null)
            throw new AggregateException(errors);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        List<Exception>? errors = null;
        if (_initialized)
        {
            try { OnShuttingDown(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }

        while (_started > 0)
        {
            try { await _subsystems[--_started].DisposeAsync(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        _builder.Seal();
        errors = await _builder.Services.DisposeOwnedServicesAsync(errors);
        _initialized = false;
        _subsystems = _fixedUpdates = _updates = _lateUpdates = [];
        _renderSubsystems = [];
        _saveParticipants = [];
        GC.SuppressFinalize(this);
        if (errors is not null)
            throw new AggregateException(errors);
    }

    private static (GameSubsystem Owner, IRenderSubsystem Render)[] CollectRenderSubsystems(GameSubsystem[] subsystems)
    {
        var count = 0;
        for (var i = 0; i < subsystems.Length; i++)
        {
            if (subsystems[i] is IRenderSubsystem)
                count++;
        }

        if (count == 0)
            return [];

        var result = new (GameSubsystem Owner, IRenderSubsystem Render)[count];
        var index = 0;
        for (var i = 0; i < subsystems.Length; i++)
        {
            if (subsystems[i] is IRenderSubsystem render)
                result[index++] = (subsystems[i], render);
        }

        return result;
    }

    private static ISaveParticipant[] CollectSaveParticipants(
        GameSubsystem[] subsystems,
        ReadOnlySpan<ISaveParticipant> contributors)
    {
        List<ISaveParticipant>? collected = null;

        for (var i = 0; i < subsystems.Length; i++)
        {
            if (subsystems[i] is ISaveParticipant participant)
            {
                collected ??= [];
                AddUniqueByReference(collected, participant);
            }
        }

        for (var i = 0; i < contributors.Length; i++)
        {
            collected ??= [];
            AddUniqueByReference(collected, contributors[i]);
        }

        return collected is { Count: > 0 } ? collected.ToArray() : [];
    }

    private static void AddUniqueByReference(List<ISaveParticipant> list, ISaveParticipant candidate)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], candidate))
                return;
        }

        list.Add(candidate);
    }
}
