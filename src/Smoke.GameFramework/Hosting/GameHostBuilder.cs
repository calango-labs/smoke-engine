using Smoke.Core;
using Smoke.Persistence;

namespace Smoke.Hosting;

/// <summary>
/// Fluent builder for composing a <see cref="GameHost"/> with default framework services,
/// game/provider overrides, ordered <see cref="GameSubsystem"/> instances, and <see cref="IGameModule"/> bundles.
/// </summary>
public sealed class GameHostBuilder : IDisposable
{
    private bool _sealed;
    private int _moduleDepth;
    private readonly bool _forDerivedHost;

    public GameHostBuilder() { }

    internal GameHostBuilder(bool forDerivedHost) => _forDerivedHost = forDerivedHost;

    private void EnsureConfigurable()
    {
        if (_sealed)
            throw new InvalidOperationException("This builder has already been consumed by a host.");
    }

    private readonly GameServiceRegistry _services = new();
    internal GameServiceRegistry Services => _services;
    private readonly GameEventBus _events = new();
    private readonly List<GameSubsystem> _subsystems = [];

    private SimulationClock? _customClock;
    private double _fixedStepSeconds = 1.0 / 60.0;
    private int _maxCatchUpSteps = 5;
    private double _maxFrameDeltaSeconds = 0.25;

    /// <summary>Uses an externally owned <see cref="SimulationClock"/> instance (e.g., shared with a loop controller).</summary>
    public GameHostBuilder UseClock(SimulationClock clock)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(clock);
        _customClock = clock;
        return this;
    }

    public GameHostBuilder UseFixedStep(
        double fixedStepSeconds = 1.0 / 60.0,
        int maxCatchUpSteps = 5,
        double maxFrameDeltaSeconds = 0.25)
    {
        EnsureConfigurable();
        _fixedStepSeconds = fixedStepSeconds;
        _maxCatchUpSteps = maxCatchUpSteps;
        _maxFrameDeltaSeconds = maxFrameDeltaSeconds;
        return this;
    }

    /// <summary>Transfers ownership to the host. Aliases are released once in reverse acquisition order.</summary>
    public GameHostBuilder UseOwned<T>(T instance) where T : class, IDisposable
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(instance);
        if (instance is GameSubsystem)
            throw new ArgumentException("Register subsystems through AddSubsystem.", nameof(instance));
        _services.Own(instance);
        return UseService(instance);
    }

    /// <summary>Registers a borrowed instance. Its caller retains ownership.</summary>
    public GameHostBuilder UseService<TService>(TService instance)
        where TService : class
    {
        EnsureConfigurable();
        _services.Register(instance);
        return this;
    }

    /// <summary>Registers a default service only if no implementation is registered yet.</summary>
    public GameHostBuilder TryUseDefaultService<TService>(TService instance)
        where TService : class
    {
        EnsureConfigurable();
        _services.TryAdd(instance);
        return this;
    }

    /// <summary>Registers an ordered contributor implementation for <typeparamref name="TContributor"/>.</summary>
    public GameHostBuilder AddContributor<TContributor>(TContributor instance)
        where TContributor : class
    {
        EnsureConfigurable();
        _services.AddContributor(instance);
        return this;
    }

    /// <summary>Registers a standalone <see cref="ISaveParticipant"/> discovered automatically by <see cref="GameHost"/>.</summary>
    public GameHostBuilder AddSaveParticipant(ISaveParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        return AddContributor(participant);
    }

    /// <summary>Pre-allocates an event channel so publishing that event type allocates nothing at runtime.</summary>
    public GameHostBuilder ReserveEvents<TEvent>(int initialCapacity = 16)
        where TEvent : struct
    {
        EnsureConfigurable();
        _events.Reserve<TEvent>(initialCapacity);
        return this;
    }

    /// <summary>Adds a subsystem to the host pipeline.</summary>
    public GameHostBuilder AddSubsystem(GameSubsystem subsystem)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(subsystem);
        _subsystems.Add(subsystem);
        return this;
    }

    /// <summary>
    /// Registers a default subsystem only if no subsystem assignable to <typeparamref name="TBase"/>
    /// has been registered yet. Never overwrites explicit game/provider registrations.
    /// </summary>
    public GameHostBuilder TryAddSubsystem<TBase>(TBase defaultSubsystem)
        where TBase : GameSubsystem
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(defaultSubsystem);
        for (var i = 0; i < _subsystems.Count; i++)
        {
            if (_subsystems[i] is TBase)
                return this;
        }

        _subsystems.Add(defaultSubsystem);
        return this;
    }

    /// <summary>
    /// Replaces the first registered subsystem assignable to <typeparamref name="TBase"/> with
    /// <paramref name="replacement"/>, or appends <paramref name="replacement"/> if none was registered.
    /// Enables EF Core-style provider overrides of default framework subsystems.
    /// </summary>
    public GameHostBuilder ReplaceSubsystem<TBase>(TBase replacement)
        where TBase : GameSubsystem
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(replacement);

        for (var i = 0; i < _subsystems.Count; i++)
        {
            if (_subsystems[i] is TBase)
            {
                _subsystems[i] = replacement;
                return this;
            }
        }

        _subsystems.Add(replacement);
        return this;
    }

    /// <summary>Removes all registered subsystems assignable to <typeparamref name="TBase"/>.</summary>
    public GameHostBuilder RemoveSubsystem<TBase>()
        where TBase : GameSubsystem
    {
        EnsureConfigurable();
        for (var i = _subsystems.Count - 1; i >= 0; i--)
        {
            if (_subsystems[i] is TBase)
                _subsystems.RemoveAt(i);
        }

        return this;
    }

    /// <summary>Applies a reusable <see cref="IGameModule"/> to this builder.</summary>
    public GameHostBuilder AddModule(IGameModule module)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(module);
        _moduleDepth++;
        try
        {
            module.Configure(this);
            EnsureConfigurable();
            return this;
        }
        catch (Exception failure) when (!_forDerivedHost)
        {
            try { Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
        finally
        {
            _moduleDepth--;
        }
    }

    /// <summary>Instantiates and applies a parameterless <see cref="IGameModule"/>.</summary>
    public GameHostBuilder AddModule<TModule>()
        where TModule : IGameModule, new() =>
        AddModule(new TModule());

    /// <summary>Builds a standalone <see cref="GameHost"/> from the configured services and subsystems.</summary>
    public GameHost Build()
    {
        EnsureConfigurable();
        if (_forDerivedHost || _moduleDepth != 0)
            throw new InvalidOperationException("Cannot build a host inside host or module configuration.");
        Seal();
        return new(this);
    }

    /// <summary>Releases owned registrations if standalone configuration ends without a host.</summary>
    public void Dispose()
    {
        if (_sealed || _forDerivedHost)
            return;

        Seal();
        List<Exception>? errors = null;
        _services.DisposeOwnedServices(ref errors);
        if (errors is not null)
            throw new AggregateException(errors);
    }

    internal void Seal() => _sealed = true;

    internal (GameContext Context, GameSubsystem[] Subsystems) BuildParts()
    {
        var clock = _customClock ?? new SimulationClock(_fixedStepSeconds, _maxCatchUpSteps, _maxFrameDeltaSeconds);
        var context = new GameContext(_services, _events, clock);

        // Stable order by ExecutionOrder, preserving registration order on ties.
        var ordered = _subsystems
            .Select(static (subsystem, index) => (Subsystem: subsystem, Order: subsystem.ExecutionOrder, Index: index))
            .OrderBy(static item => item.Order)
            .ThenBy(static item => item.Index)
            .Select(static item => item.Subsystem)
            .ToArray();

        return (context, ordered);
    }
}
