using System.Numerics;
using Smoke.Core;

namespace Smoke.Perception;

/// <summary>Snapshot of the last actually observed information for a given source and opaque category.</summary>
public readonly record struct ObservationMemoryEntry(
    ulong SourceId,
    int Category,
    Vector3 LastObservedPosition,
    SimulationTime ObservedAt,
    SimulationTime ExpiresAt,
    float Strength,
    int PayloadTag = 0)
{
    /// <summary>Returns the exact age of this observation relative to <paramref name="currentTime"/>.</summary>
    public SimulationTime GetAge(SimulationTime currentTime) =>
        currentTime.Microseconds >= ObservedAt.Microseconds
            ? currentTime - ObservedAt
            : SimulationTime.Zero;

    public bool IsExpiredAt(SimulationTime currentTime) =>
        currentTime.Microseconds >= ExpiresAt.Microseconds;
}

/// <summary>
/// Opt-in, per-observer, fixed-capacity memory storing the last actually observed information per
/// <c>(SourceId, Category)</c>. Uses <see cref="SimulationTime"/> so observation age reflects the exact
/// observed instant independently of observer update cadence.
/// Zero steady-state allocations; deterministic eviction tie-breaking.
/// </summary>
public sealed class ObservationMemory
{
    private readonly ObservationMemoryEntry[] _entries;
    private int _count;

    public ObservationMemory(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _entries = new ObservationMemoryEntry[capacity];
    }

    public int Capacity => _entries.Length;
    public int Count => _count;

    /// <summary>Removes all expired entries as of <paramref name="currentTime"/>.</summary>
    public int PruneExpired(SimulationTime currentTime)
    {
        var removed = 0;
        var i = 0;
        while (i < _count)
        {
            if (_entries[i].IsExpiredAt(currentTime))
            {
                _entries[i] = _entries[--_count];
                removed++;
            }
            else
            {
                i++;
            }
        }

        return removed;
    }

    /// <summary>
    /// Records an observation for <c>(SourceId, Category)</c>.
    /// Rejects already-expired observations and delayed observations older than the currently stored
    /// observation for the same <c>(SourceId, Category)</c>.
    /// When full, prunes expired entries first and otherwise evicts the oldest entry (tie-breaking
    /// deterministically by lowest <c>SourceId</c>, then lowest <c>Category</c>).
    /// </summary>
    public bool TryRecord(in ObservationMemoryEntry observation, SimulationTime currentTime)
    {
        if (observation.SourceId == 0)
            throw new ArgumentException("SourceId must be non-zero.", nameof(observation));
        if (observation.ExpiresAt.Microseconds <= observation.ObservedAt.Microseconds)
            return false;
        if (observation.IsExpiredAt(currentTime))
            return false;

        // Check if an entry for (SourceId, Category) already exists.
        for (var i = 0; i < _count; i++)
        {
            ref var existing = ref _entries[i];
            if (existing.SourceId == observation.SourceId && existing.Category == observation.Category)
            {
                // If existing entry is expired, overwrite unconditionally.
                if (existing.IsExpiredAt(currentTime))
                {
                    existing = observation;
                    return true;
                }

                // Reject delayed observation strictly older than what we already observed.
                if (observation.ObservedAt.Microseconds < existing.ObservedAt.Microseconds)
                    return false;

                // At the exact same timestamp, only replace if strength is greater or equal.
                if (observation.ObservedAt.Microseconds == existing.ObservedAt.Microseconds &&
                    observation.Strength < existing.Strength)
                {
                    return false;
                }

                existing = observation;
                return true;
            }
        }

        if (_count == _entries.Length)
        {
            PruneExpired(currentTime);
            if (_count == _entries.Length)
            {
                var victimIndex = SelectEvictionVictim();
                // If incoming observation is strictly older than even the oldest stored entry, reject it.
                if (observation.ObservedAt.Microseconds < _entries[victimIndex].ObservedAt.Microseconds)
                    return false;

                _entries[victimIndex] = observation;
                return true;
            }
        }

        _entries[_count++] = observation;
        return true;
    }

    /// <summary>Looks up a non-expired observation for <c>(sourceId, category)</c> at <paramref name="currentTime"/>.</summary>
    public bool TryGet(
        ulong sourceId,
        int category,
        SimulationTime currentTime,
        out ObservationMemoryEntry entry)
    {
        for (var i = 0; i < _count; i++)
        {
            ref readonly var candidate = ref _entries[i];
            if (candidate.SourceId == sourceId && candidate.Category == category)
            {
                if (candidate.IsExpiredAt(currentTime))
                {
                    entry = default;
                    return false;
                }

                entry = candidate;
                return true;
            }
        }

        entry = default;
        return false;
    }

    /// <summary>Removes all observations associated with <paramref name="sourceId"/>.</summary>
    public int ForgetSource(ulong sourceId)
    {
        var removed = 0;
        var i = 0;
        while (i < _count)
        {
            if (_entries[i].SourceId == sourceId)
            {
                _entries[i] = _entries[--_count];
                removed++;
            }
            else
            {
                i++;
            }
        }

        return removed;
    }

    /// <summary>Copies all non-expired entries at <paramref name="currentTime"/> into <paramref name="destination"/>.</summary>
    public int CopyActiveEntries(SimulationTime currentTime, Span<ObservationMemoryEntry> destination)
    {
        var written = 0;
        for (var i = 0; i < _count && written < destination.Length; i++)
        {
            if (!_entries[i].IsExpiredAt(currentTime))
                destination[written++] = _entries[i];
        }

        return written;
    }

    /// <summary>Clears and restores observations from persisted entries, pruning any already expired at <paramref name="currentTime"/>.</summary>
    public void Restore(ReadOnlySpan<ObservationMemoryEntry> entries, SimulationTime currentTime)
    {
        Clear();
        for (var i = 0; i < entries.Length; i++)
            TryRecord(in entries[i], currentTime);
    }

    public void Clear() => _count = 0;

    /// <summary>
    /// Records an observation shared from another observer while preserving its original
    /// <see cref="ObservationMemoryEntry.ObservedAt"/> and <see cref="ObservationMemoryEntry.ExpiresAt"/>
    /// timestamps (never refreshing age or lifetime) and attenuating <see cref="ObservationMemoryEntry.Strength"/>
    /// by <paramref name="confidenceMultiplier"/> in <c>(0, 1)</c> to naturally prevent circular re-sharing loops.
    /// </summary>
    public bool TryReceiveShared(
        in ObservationMemoryEntry sharedObservation,
        SimulationTime currentTime,
        float confidenceMultiplier,
        out ObservationMemoryEntry recorded)
    {
        recorded = default;
        if (!float.IsFinite(confidenceMultiplier) || confidenceMultiplier <= 0f || confidenceMultiplier >= 1f)
            return false;
        if (!float.IsFinite(sharedObservation.Strength) || sharedObservation.Strength <= 0f)
            return false;

        var attenuated = sharedObservation with { Strength = sharedObservation.Strength * confidenceMultiplier };
        if (attenuated.Strength <= 0f || !(attenuated.Strength < sharedObservation.Strength))
            return false;

        // If we already hold an observation at the exact same timestamp with >= attenuated strength,
        // TryRecord rejects it, preventing circular echo amplification.
        if (!TryRecord(in attenuated, currentTime))
            return false;

        recorded = attenuated;
        return true;
    }

    /// <summary>
    /// Explicitly shares a single non-expired observation for <c>(sourceId, category)</c> from
    /// <paramref name="sender"/> to <paramref name="receiver"/> with consumer-defined confidence attenuation.
    /// </summary>
    public static bool TryShareObservation(
        ObservationMemory sender,
        ObservationMemory receiver,
        ulong sourceId,
        int category,
        SimulationTime currentTime,
        float confidenceMultiplier,
        out ObservationMemoryEntry received)
    {
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(receiver);
        received = default;
        if (ReferenceEquals(sender, receiver))
            return false;
        if (!sender.TryGet(sourceId, category, currentTime, out var entry))
            return false;

        return receiver.TryReceiveShared(in entry, currentTime, confidenceMultiplier, out received);
    }

    private int SelectEvictionVictim()
    {
        var victim = 0;
        for (var i = 1; i < _count; i++)
        {
            ref readonly var cur = ref _entries[i];
            ref readonly var best = ref _entries[victim];
            if (cur.ObservedAt.Microseconds < best.ObservedAt.Microseconds ||
                (cur.ObservedAt.Microseconds == best.ObservedAt.Microseconds &&
                 (cur.SourceId < best.SourceId ||
                  (cur.SourceId == best.SourceId && cur.Category < best.Category))))
            {
                victim = i;
            }
        }

        return victim;
    }
}
