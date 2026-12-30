namespace Smoke.World;

/// <summary>Outcome of a validated <see cref="RegionalPopulation"/> operation.</summary>
public enum RegionalPopulationStatus : byte
{
    Succeeded = 0,
    InvalidRegion = 1,
    InvalidCount = 2,
    SameRegion = 3,
    InsufficientAggregate = 4,
    Overflow = 5,
    DuplicateActiveId = 6,
    UnknownActiveId = 7,
    ActivationRejected = 8,
    MismatchedSpans = 9
}

/// <summary>
/// Tracks regional population totals combining abstract aggregated headcounts with individually active
/// <see cref="PersistentEntityId"/> members.
/// <para>
/// <b>Invariant:</b> For every region <c>r</c>, <c>this[r] == AggregateCount(r) + ActiveCount(r)</c>.
/// Active individuals are explicitly included in the regional total and conversions between aggregate
/// and active representations conserve the total atomically.
/// </para>
/// Owned by a single simulation thread; opt-in per instance with no global state.
/// </summary>
public sealed class RegionalPopulation
{
    private readonly int[] _aggregateCounts;
    private readonly int[] _activeCounts;
    private readonly Dictionary<PersistentEntityId, int> _activeRegions = [];
    private PersistentEntityId[] _activationScratch = [];

    public RegionalPopulation(int regionCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(regionCount);
        _aggregateCounts = new int[regionCount];
        _activeCounts = new int[regionCount];
    }

    /// <summary>Number of tracked regions.</summary>
    public int Count => _aggregateCounts.Length;

    /// <summary>Total population in <paramref name="region"/> (<see cref="AggregateCount"/> + <see cref="ActiveCount"/>).</summary>
    public int this[int region] => _aggregateCounts[region] + _activeCounts[region];

    /// <summary>Total aggregated (non-materialized) population across all regions.</summary>
    public long TotalAggregateCount { get; private set; }

    /// <summary>Total individually active population across all regions.</summary>
    public long TotalActiveCount => _activeRegions.Count;

    /// <summary>Total population across all regions (<see cref="TotalAggregateCount"/> + <see cref="TotalActiveCount"/>).</summary>
    public long TotalCount => TotalAggregateCount + _activeRegions.Count;

    /// <summary>Returns the aggregated (non-materialized) headcount in <paramref name="region"/>.</summary>
    public int AggregateCount(int region) => _aggregateCounts[region];

    /// <summary>Returns the individually active headcount in <paramref name="region"/>.</summary>
    public int ActiveCount(int region) => _activeCounts[region];

    /// <summary>Clears all aggregate counts and active member records.</summary>
    public void Clear()
    {
        Array.Clear(_aggregateCounts);
        Array.Clear(_activeCounts);
        _activeRegions.Clear();
        TotalAggregateCount = 0;
    }

    /// <summary>Adds <paramref name="members"/> to the aggregate count of <paramref name="region"/>.</summary>
    public void Add(int region, int members)
    {
        var status = TryAddAggregate(region, members);
        if (status != RegionalPopulationStatus.Succeeded)
            ThrowForStatus(status);
    }

    /// <summary>Moves <paramref name="members"/> from <paramref name="source"/> to <paramref name="destination"/> aggregate counts.</summary>
    public void Move(int source, int destination, int members)
    {
        var status = TryTransferAggregate(source, destination, members);
        if (status != RegionalPopulationStatus.Succeeded)
            ThrowForStatus(status);
    }

    /// <summary>Atomically adds <paramref name="members"/> to the aggregate count of <paramref name="region"/>.</summary>
    public RegionalPopulationStatus TryAddAggregate(int region, int members)
    {
        if (!IsValidRegion(region))
            return RegionalPopulationStatus.InvalidRegion;
        if (members < 0)
            return RegionalPopulationStatus.InvalidCount;
        if (members == 0)
            return RegionalPopulationStatus.Succeeded;
        if (WouldRegionOverflow(region, members))
            return RegionalPopulationStatus.Overflow;

        _aggregateCounts[region] += members;
        TotalAggregateCount += members;
        return RegionalPopulationStatus.Succeeded;
    }

    /// <summary>Atomically removes <paramref name="members"/> from the aggregate count of <paramref name="region"/>.</summary>
    public RegionalPopulationStatus TryRemoveAggregate(int region, int members)
    {
        if (!IsValidRegion(region))
            return RegionalPopulationStatus.InvalidRegion;
        if (members < 0)
            return RegionalPopulationStatus.InvalidCount;
        if (members == 0)
            return RegionalPopulationStatus.Succeeded;
        if (_aggregateCounts[region] < members)
            return RegionalPopulationStatus.InsufficientAggregate;

        _aggregateCounts[region] -= members;
        TotalAggregateCount -= members;
        return RegionalPopulationStatus.Succeeded;
    }

    /// <summary>
    /// Atomically transfers <paramref name="members"/> from <paramref name="source"/> aggregate count
    /// to <paramref name="destination"/> aggregate count, conserving total population.
    /// </summary>
    public RegionalPopulationStatus TryTransferAggregate(int source, int destination, int members)
    {
        if (!IsValidRegion(source) || !IsValidRegion(destination))
            return RegionalPopulationStatus.InvalidRegion;
        if (source == destination)
            return RegionalPopulationStatus.SameRegion;
        if (members <= 0)
            return RegionalPopulationStatus.InvalidCount;
        if (_aggregateCounts[source] < members)
            return RegionalPopulationStatus.InsufficientAggregate;
        if (WouldRegionOverflow(destination, members))
            return RegionalPopulationStatus.Overflow;

        _aggregateCounts[source] -= members;
        _aggregateCounts[destination] += members;
        return RegionalPopulationStatus.Succeeded;
    }

    /// <summary>
    /// Atomically splits aggregate members from <paramref name="source"/> across <paramref name="destinations"/>
    /// according to caller-supplied <paramref name="counts"/>. If any entry is invalid, causes overflow, or exceeds
    /// available aggregate population, no region is modified.
    /// </summary>
    public RegionalPopulationStatus TrySplitAggregate(
        int source,
        ReadOnlySpan<int> destinations,
        ReadOnlySpan<int> counts)
    {
        if (!IsValidRegion(source))
            return RegionalPopulationStatus.InvalidRegion;
        if (destinations.Length == 0 || destinations.Length != counts.Length)
            return RegionalPopulationStatus.MismatchedSpans;

        long totalMoved = 0;
        for (var i = 0; i < destinations.Length; i++)
        {
            var dest = destinations[i];
            var count = counts[i];
            if (!IsValidRegion(dest))
                return RegionalPopulationStatus.InvalidRegion;
            if (dest == source)
                return RegionalPopulationStatus.SameRegion;
            if (count <= 0)
                return RegionalPopulationStatus.InvalidCount;

            totalMoved += count;
            if (totalMoved > _aggregateCounts[source])
                return RegionalPopulationStatus.InsufficientAggregate;

            // Accumulate total delta for this destination in case it appears multiple times.
            long destDelta = count;
            for (var j = 0; j < i; j++)
            {
                if (destinations[j] == dest)
                    destDelta += counts[j];
            }

            if (WouldRegionOverflow(dest, destDelta))
                return RegionalPopulationStatus.Overflow;
        }

        _aggregateCounts[source] -= (int)totalMoved;
        for (var i = 0; i < destinations.Length; i++)
            _aggregateCounts[destinations[i]] += counts[i];

        return RegionalPopulationStatus.Succeeded;
    }

    /// <summary>
    /// Atomically merges aggregate members from <paramref name="sources"/> into <paramref name="destination"/>
    /// according to caller-supplied <paramref name="counts"/>. If any source has insufficient aggregate count
    /// or the destination would overflow, no region is modified.
    /// </summary>
    public RegionalPopulationStatus TryMergeAggregate(
        ReadOnlySpan<int> sources,
        int destination,
        ReadOnlySpan<int> counts)
    {
        if (!IsValidRegion(destination))
            return RegionalPopulationStatus.InvalidRegion;
        if (sources.Length == 0 || sources.Length != counts.Length)
            return RegionalPopulationStatus.MismatchedSpans;

        long totalMerged = 0;
        for (var i = 0; i < sources.Length; i++)
        {
            var src = sources[i];
            var count = counts[i];
            if (!IsValidRegion(src))
                return RegionalPopulationStatus.InvalidRegion;
            if (src == destination)
                return RegionalPopulationStatus.SameRegion;
            if (count <= 0)
                return RegionalPopulationStatus.InvalidCount;

            long srcDelta = count;
            for (var j = 0; j < i; j++)
            {
                if (sources[j] == src)
                    srcDelta += counts[j];
            }

            if (srcDelta > _aggregateCounts[src])
                return RegionalPopulationStatus.InsufficientAggregate;

            totalMerged += count;
            if (WouldRegionOverflow(destination, totalMerged))
                return RegionalPopulationStatus.Overflow;
        }

        for (var i = 0; i < sources.Length; i++)
            _aggregateCounts[sources[i]] -= counts[i];
        _aggregateCounts[destination] += (int)totalMerged;

        return RegionalPopulationStatus.Succeeded;
    }

    /// <summary>
    /// Converts up to <paramref name="requestedCount"/> aggregate members in <paramref name="region"/> into
    /// individually active entities using caller-supplied <paramref name="eligiblePositions"/> and spawn callback.
    /// Supports partial activation when fewer eligible positions than <paramref name="requestedCount"/> are provided.
    /// Rolls back all spawned entities and preserves original counts if any spawn fails or throws.
    /// </summary>
    public RegionalPopulationStatus TryActivate<TPosition>(
        int region,
        int requestedCount,
        ReadOnlySpan<TPosition> eligiblePositions,
        Func<int, TPosition, PersistentEntityId> spawnActive,
        Action<PersistentEntityId>? rollbackActive,
        out int activatedCount)
    {
        ArgumentNullException.ThrowIfNull(spawnActive);
        activatedCount = 0;

        if (!IsValidRegion(region))
            return RegionalPopulationStatus.InvalidRegion;
        if (requestedCount <= 0)
            return RegionalPopulationStatus.InvalidCount;
        if (_aggregateCounts[region] < requestedCount)
            return RegionalPopulationStatus.InsufficientAggregate;

        var targetCount = Math.Min(requestedCount, eligiblePositions.Length);
        if (targetCount == 0)
            return RegionalPopulationStatus.Succeeded;

        if (_activationScratch.Length < targetCount)
            _activationScratch = new PersistentEntityId[targetCount];

        var failure = RegionalPopulationStatus.Succeeded;
        var spawned = 0;
        try
        {
            for (var i = 0; i < targetCount; i++)
            {
                var id = spawnActive(i, eligiblePositions[i]);
                if (!id.IsValid)
                {
                    failure = RegionalPopulationStatus.ActivationRejected;
                    break;
                }

                if (!_activeRegions.TryAdd(id, region))
                {
                    failure = RegionalPopulationStatus.DuplicateActiveId;
                    break;
                }

                _activationScratch[spawned++] = id;
            }
        }
        catch
        {
            RollbackBatch(spawned, rollbackActive);
            throw;
        }

        if (failure != RegionalPopulationStatus.Succeeded)
        {
            RollbackBatch(spawned, rollbackActive);
            return failure;
        }

        _aggregateCounts[region] -= spawned;
        _activeCounts[region] += spawned;
        TotalAggregateCount -= spawned;
        activatedCount = spawned;
        return RegionalPopulationStatus.Succeeded;
    }

    /// <summary>
    /// Converts an individually active entity back into an aggregated member in its current region,
    /// conserving the region's total population.
    /// </summary>
    public RegionalPopulationStatus TryDeactivate(PersistentEntityId id, out int region)
    {
        if (!id.IsValid || !_activeRegions.Remove(id, out region))
        {
            region = -1;
            return RegionalPopulationStatus.UnknownActiveId;
        }

        _activeCounts[region]--;
        _aggregateCounts[region]++;
        TotalAggregateCount++;
        return RegionalPopulationStatus.Succeeded;
    }

    /// <summary>
    /// Transfers an individually active entity from its current region to <paramref name="destinationRegion"/>,
    /// conserving total population across regions.
    /// </summary>
    public RegionalPopulationStatus TryTransferActive(PersistentEntityId id, int destinationRegion)
    {
        if (!IsValidRegion(destinationRegion))
            return RegionalPopulationStatus.InvalidRegion;
        if (!id.IsValid || !_activeRegions.TryGetValue(id, out var sourceRegion))
            return RegionalPopulationStatus.UnknownActiveId;
        if (sourceRegion == destinationRegion)
            return RegionalPopulationStatus.SameRegion;
        if (WouldRegionOverflow(destinationRegion, 1))
            return RegionalPopulationStatus.Overflow;

        _activeRegions[id] = destinationRegion;
        _activeCounts[sourceRegion]--;
        _activeCounts[destinationRegion]++;
        return RegionalPopulationStatus.Succeeded;
    }

    /// <summary>
    /// Registers an existing individually active entity directly into <paramref name="region"/>
    /// (for example when restoring persisted active individuals).
    /// </summary>
    public RegionalPopulationStatus TryRegisterActive(PersistentEntityId id, int region)
    {
        if (!IsValidRegion(region))
            return RegionalPopulationStatus.InvalidRegion;
        if (!id.IsValid)
            return RegionalPopulationStatus.ActivationRejected;
        if (_activeRegions.ContainsKey(id))
            return RegionalPopulationStatus.DuplicateActiveId;
        if (WouldRegionOverflow(region, 1))
            return RegionalPopulationStatus.Overflow;

        _activeRegions.Add(id, region);
        _activeCounts[region]++;
        return RegionalPopulationStatus.Succeeded;
    }

    /// <summary>
    /// Permanently removes an individually active entity from tracking, reducing the region's total population by one.
    /// </summary>
    public RegionalPopulationStatus TryRemoveActive(PersistentEntityId id, out int region)
    {
        if (!id.IsValid || !_activeRegions.Remove(id, out region))
        {
            region = -1;
            return RegionalPopulationStatus.UnknownActiveId;
        }

        _activeCounts[region]--;
        return RegionalPopulationStatus.Succeeded;
    }

    /// <summary>Queries the region currently owning an individually active entity.</summary>
    public bool TryGetActiveRegion(PersistentEntityId id, out int region)
    {
        if (id.IsValid && _activeRegions.TryGetValue(id, out region))
            return true;

        region = -1;
        return false;
    }

    /// <summary>Copies all active <see cref="PersistentEntityId"/> values owned by <paramref name="region"/> into <paramref name="destination"/>.</summary>
    public int CopyActiveIds(int region, Span<PersistentEntityId> destination)
    {
        if (!IsValidRegion(region))
            throw new ArgumentOutOfRangeException(nameof(region));

        var expected = _activeCounts[region];
        if (expected == 0)
            return 0;
        if (destination.Length < expected)
            throw new ArgumentException("Destination span is too small for the region's active entities.", nameof(destination));

        var written = 0;
        foreach (var (id, owner) in _activeRegions)
        {
            if (owner == region)
                destination[written++] = id;
        }

        return written;
    }

    /// <summary>Copies per-region aggregate counts into <paramref name="destination"/> for persistence.</summary>
    public void CopyAggregateCounts(Span<int> destination)
    {
        if (destination.Length < _aggregateCounts.Length)
            throw new ArgumentException("Destination span is too small for aggregate counts.", nameof(destination));

        _aggregateCounts.AsSpan().CopyTo(destination);
    }

    /// <summary>Atomically restores per-region aggregate counts without disturbing active individuals.</summary>
    public RegionalPopulationStatus TryRestoreAggregateCounts(ReadOnlySpan<int> aggregateCounts)
    {
        if (aggregateCounts.Length != _aggregateCounts.Length)
            return RegionalPopulationStatus.MismatchedSpans;

        long total = 0;
        for (var i = 0; i < aggregateCounts.Length; i++)
        {
            var count = aggregateCounts[i];
            if (count < 0)
                return RegionalPopulationStatus.InvalidCount;
            if ((long)count + _activeCounts[i] > int.MaxValue)
                return RegionalPopulationStatus.Overflow;
            total += count;
        }

        aggregateCounts.CopyTo(_aggregateCounts);
        TotalAggregateCount = total;
        return RegionalPopulationStatus.Succeeded;
    }

    private void RollbackBatch(int spawnedCount, Action<PersistentEntityId>? rollbackActive)
    {
        Exception? firstError = null;
        for (var i = spawnedCount - 1; i >= 0; i--)
        {
            var id = _activationScratch[i];
            _activeRegions.Remove(id);
            try
            {
                rollbackActive?.Invoke(id);
            }
            catch (Exception error)
            {
                firstError ??= error;
            }
        }

        if (firstError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(firstError);
    }

    private bool IsValidRegion(int region) => (uint)region < (uint)_aggregateCounts.Length;

    private bool WouldRegionOverflow(int region, long delta) =>
        (long)_aggregateCounts[region] + _activeCounts[region] + delta > int.MaxValue;

    private static void ThrowForStatus(RegionalPopulationStatus status)
    {
        switch (status)
        {
            case RegionalPopulationStatus.InvalidRegion:
                throw new ArgumentOutOfRangeException(nameof(status), "Region index is out of range.");
            case RegionalPopulationStatus.Overflow:
                throw new OverflowException("Regional population count exceeded Int32 range.");
            default:
                throw new InvalidOperationException($"Regional population operation failed: {status}.");
        }
    }
}
