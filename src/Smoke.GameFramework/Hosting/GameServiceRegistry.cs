using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Hosting;

/// <summary>
/// Static-slot O(1) service registry designed for Native AOT and zero-allocation hot-path lookups.
/// Supports default framework registrations (<see cref="TryAdd{TService}"/>), game/provider overrides
/// (<see cref="Register{TService}"/>), and ordered contributor collections (<see cref="AddContributor{TContributor}"/>),
/// frozen before the first simulation frame.
/// </summary>
public sealed class GameServiceRegistry
{
    private static int s_nextSlotId = -1;
    private static int s_nextContributorSlotId = -1;

    private object?[] _slots = new object?[16];
    private bool[] _isExplicitOverride = new bool[16];
    private IContributorBucket?[] _contributorBuckets = new IContributorBucket?[8];
    private bool _frozen;

    public bool IsFrozen => _frozen;

    /// <summary>
    /// Registers or replaces a service implementation (provider/game override).
    /// Always takes precedence over <see cref="TryAdd{TService}"/>.
    /// </summary>
    public void Register<TService>(TService instance)
        where TService : class
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(instance);

        var slot = ServiceSlot<TService>.Id;
        EnsureCapacity(slot);
        _slots[slot] = instance;
        _isExplicitOverride[slot] = true;
    }

    /// <summary>
    /// Registers a default framework service if no service of <typeparamref name="TService"/>
    /// has been registered yet. Never overwrites a prior <see cref="Register{TService}"/> or <see cref="TryAdd{TService}"/>.
    /// </summary>
    public bool TryAdd<TService>(TService instance)
        where TService : class
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(instance);

        var slot = ServiceSlot<TService>.Id;
        EnsureCapacity(slot);
        if (_slots[slot] is not null)
            return false;

        _slots[slot] = instance;
        _isExplicitOverride[slot] = false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains<TService>()
        where TService : class
    {
        var slot = ServiceSlot<TService>.Id;
        return (uint)slot < (uint)_slots.Length && _slots[slot] is not null;
    }

    /// <summary>Returns true when <typeparamref name="TService"/> was registered via <see cref="Register{TService}"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsExplicitOverride<TService>()
        where TService : class
    {
        var slot = ServiceSlot<TService>.Id;
        return (uint)slot < (uint)_slots.Length && _slots[slot] is not null && _isExplicitOverride[slot];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet<TService>(out TService? service)
        where TService : class
    {
        var slot = ServiceSlot<TService>.Id;
        if ((uint)slot < (uint)_slots.Length && _slots[slot] is TService typed)
        {
            service = typed;
            return true;
        }

        service = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TService GetRequired<TService>()
        where TService : class
    {
        var slot = ServiceSlot<TService>.Id;
        if ((uint)slot < (uint)_slots.Length && _slots[slot] is TService typed)
            return typed;

        throw new InvalidOperationException(
            $"Required game service '{typeof(TService).FullName}' is not registered in {nameof(GameServiceRegistry)}.");
    }

    /// <summary>
    /// Registers an ordered contributor instance for <typeparamref name="TContributor"/> without overwriting
    /// existing contributors. Contributors are baked into a contiguous span upon host initialization.
    /// </summary>
    public void AddContributor<TContributor>(TContributor instance)
        where TContributor : class
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(instance);

        var slot = ContributorSlot<TContributor>.Id;
        EnsureContributorCapacity(slot);
        if (_contributorBuckets[slot] is not ContributorBucket<TContributor> bucket)
        {
            bucket = new ContributorBucket<TContributor>();
            _contributorBuckets[slot] = bucket;
        }

        bucket.Add(instance);
    }

    /// <summary>
    /// Returns all contributors registered for <typeparamref name="TContributor"/> in registration order
    /// without allocating.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<TContributor> GetContributors<TContributor>()
        where TContributor : class
    {
        var slot = ContributorSlot<TContributor>.Id;
        if ((uint)slot < (uint)_contributorBuckets.Length && _contributorBuckets[slot] is ContributorBucket<TContributor> bucket)
            return bucket.Span;

        return ReadOnlySpan<TContributor>.Empty;
    }

    internal void Freeze()
    {
        _frozen = true;
        for (var i = 0; i < _contributorBuckets.Length; i++)
            _contributorBuckets[i]?.Freeze();
    }

    private readonly List<IDisposable> _owned = [];

    internal void Own(IDisposable instance)
    {
        ThrowIfFrozen();
        foreach (var item in _owned)
            if (ReferenceEquals(item, instance))
                return;
        _owned.Add(instance);
    }

    internal void DisposeOwnedServices(ref List<Exception>? errors)
    {
        _frozen = true;
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            try { _owned[i].Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        _owned.Clear();
        Array.Clear(_slots);
        Array.Clear(_contributorBuckets);
    }

    internal async ValueTask<List<Exception>?> DisposeOwnedServicesAsync(List<Exception>? errors)
    {
        _frozen = true;
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            var owned = _owned[i];
            try
            {
                if (owned is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync();
                else
                    owned.Dispose();
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }
        _owned.Clear();
        Array.Clear(_slots);
        Array.Clear(_contributorBuckets);
        return errors;
    }

    private void EnsureCapacity(int slot)
    {
        if (slot < _slots.Length)
            return;

        var newLength = _slots.Length;
        while (newLength <= slot)
            newLength *= 2;

        Array.Resize(ref _slots, newLength);
        Array.Resize(ref _isExplicitOverride, newLength);
    }

    private void EnsureContributorCapacity(int slot)
    {
        if (slot < _contributorBuckets.Length)
            return;

        var newLength = _contributorBuckets.Length;
        while (newLength <= slot)
            newLength *= 2;

        Array.Resize(ref _contributorBuckets, newLength);
    }

    private void ThrowIfFrozen()
    {
        if (_frozen)
            throw new InvalidOperationException("Cannot modify game services after the GameHost has been initialized.");
    }

    private static class ServiceSlot<TService>
        where TService : class
    {
        public static readonly int Id = Interlocked.Increment(ref s_nextSlotId);
    }

    private static class ContributorSlot<TContributor>
        where TContributor : class
    {
        public static readonly int Id = Interlocked.Increment(ref s_nextContributorSlotId);
    }

    private interface IContributorBucket
    {
        void Freeze();
    }

    private sealed class ContributorBucket<TContributor> : IContributorBucket
        where TContributor : class
    {
        private List<TContributor>? _pending = [];
        private TContributor[] _frozen = [];

        public ReadOnlySpan<TContributor> Span =>
            _pending is not null ? CollectionsMarshal.AsSpan(_pending) : _frozen;

        public void Add(TContributor instance)
        {
            if (_pending is null)
                throw new InvalidOperationException("Cannot add contributors after the registry is frozen.");
            _pending.Add(instance);
        }

        public void Freeze()
        {
            if (_pending is null)
                return;

            _frozen = _pending.Count > 0 ? _pending.ToArray() : [];
            _pending = null;
        }
    }
}
