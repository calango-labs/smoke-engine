using Smoke.Core;
using Smoke.World;

namespace Smoke.Persistence;

/// <summary>
/// Durable serialized representation of a logical entity without temporary <see cref="SlotHandle"/>
/// or scene object references.
/// </summary>
public readonly record struct PersistedEntityRecord<TRegionKey, TEntityPayload>(
    PersistentEntityId Id,
    TRegionKey OriginRegion,
    TRegionKey CurrentRegion,
    uint TransferCount,
    TEntityPayload Payload)
    where TRegionKey : notnull;

/// <summary>Immutable regional delta payload captured at a specific change version.</summary>
public sealed class RegionalDeltaRegionSnapshot<TRegionKey, TEntityPayload>
    where TRegionKey : notnull
{
    public RegionalDeltaRegionSnapshot(
        TRegionKey region,
        ulong regionVersion,
        PersistedEntityRecord<TRegionKey, TEntityPayload>[] entities,
        PersistentEntityId[] removedOriginIds,
        PersistentEntityId[] transferredOutOriginIds)
    {
        ArgumentNullException.ThrowIfNull(region);
        ArgumentNullException.ThrowIfNull(entities);
        ArgumentNullException.ThrowIfNull(removedOriginIds);
        ArgumentNullException.ThrowIfNull(transferredOutOriginIds);

        Region = region;
        RegionVersion = regionVersion;
        Entities = entities;
        RemovedOriginIds = removedOriginIds;
        TransferredOutOriginIds = transferredOutOriginIds;
    }

    public TRegionKey Region { get; }
    public ulong RegionVersion { get; }
    public PersistedEntityRecord<TRegionKey, TEntityPayload>[] Entities { get; }
    public PersistentEntityId[] RemovedOriginIds { get; }
    public PersistentEntityId[] TransferredOutOriginIds { get; }

    /// <summary>
    /// True when the region holds no live entities, no removed origin objects, and no transferred-out
    /// origin markers, allowing the store to drop its region blob from the manifest.
    /// </summary>
    public bool IsEmpty =>
        Entities.Length == 0 &&
        RemovedOriginIds.Length == 0 &&
        TransferredOutOriginIds.Length == 0;
}

/// <summary>
/// Immutable point-in-time incremental save snapshot suitable for off-thread serialization and
/// <see cref="SaveSession{TSnapshot}"/> queuing.
/// </summary>
public sealed class RegionalDeltaSnapshot<TRegionKey, TEntityPayload, TEventPayload>
    where TRegionKey : notnull
{
    public RegionalDeltaSnapshot(
        ulong snapshotVersion,
        ulong globalVersion,
        SimulationTimelineSnapshot timeline,
        SimulationEventSchedulerSnapshot<TEventPayload> events,
        ulong nextSequentialId,
        PersistentEntityId[] permanentlyRemovedIds,
        RegionalDeltaRegionSnapshot<TRegionKey, TEntityPayload>[] dirtyRegions)
    {
        ArgumentNullException.ThrowIfNull(permanentlyRemovedIds);
        ArgumentNullException.ThrowIfNull(dirtyRegions);

        SnapshotVersion = snapshotVersion;
        GlobalVersion = globalVersion;
        Timeline = timeline;
        Events = events;
        NextSequentialId = nextSequentialId;
        PermanentlyRemovedIds = permanentlyRemovedIds;
        DirtyRegions = dirtyRegions;
    }

    public ulong SnapshotVersion { get; }
    public ulong GlobalVersion { get; }
    public SimulationTimelineSnapshot Timeline { get; }
    public SimulationEventSchedulerSnapshot<TEventPayload> Events { get; }
    public ulong NextSequentialId { get; }
    public PersistentEntityId[] PermanentlyRemovedIds { get; }
    public RegionalDeltaRegionSnapshot<TRegionKey, TEntityPayload>[] DirtyRegions { get; }
}

/// <summary>
/// Tracks per-region and global dirty versions, origin-object removals, and cross-region departures
/// on the simulation thread so incremental saves write only modified regions and an earlier capture
/// commit never clears mutations made after capture.
/// </summary>
public sealed class RegionalDeltaTracker<TRegionKey>
    where TRegionKey : notnull
{
    private readonly IEqualityComparer<TRegionKey> _regionComparer;
    private readonly Dictionary<TRegionKey, ulong> _regionVersions;
    private readonly Dictionary<TRegionKey, ulong> _committedRegionVersions;
    private readonly Dictionary<TRegionKey, HashSet<PersistentEntityId>> _removedOriginEntities;
    private readonly Dictionary<TRegionKey, HashSet<PersistentEntityId>> _transferredOutOriginEntities;
    private ulong _changeVersion;
    private ulong _globalVersion;
    private ulong _committedGlobalVersion;

    public RegionalDeltaTracker(IEqualityComparer<TRegionKey>? regionComparer = null)
    {
        _regionComparer = regionComparer ?? EqualityComparer<TRegionKey>.Default;
        _regionVersions = new Dictionary<TRegionKey, ulong>(_regionComparer);
        _committedRegionVersions = new Dictionary<TRegionKey, ulong>(_regionComparer);
        _removedOriginEntities = new Dictionary<TRegionKey, HashSet<PersistentEntityId>>(_regionComparer);
        _transferredOutOriginEntities = new Dictionary<TRegionKey, HashSet<PersistentEntityId>>(_regionComparer);
    }

    public ulong CurrentChangeVersion => _changeVersion;
    public bool IsGlobalDirty => _globalVersion > _committedGlobalVersion;

    public int DirtyRegionCount
    {
        get
        {
            var count = 0;
            foreach (var (region, version) in _regionVersions)
            {
                if (IsVersionDirty(region, version))
                    count++;
            }

            return count;
        }
    }

    public bool HasDirtyRegions => DirtyRegionCount > 0;
    public bool HasPendingChanges => IsGlobalDirty || HasDirtyRegions;

    public bool IsRegionDirty(TRegionKey region)
    {
        ArgumentNullException.ThrowIfNull(region);
        return _regionVersions.TryGetValue(region, out var version) && IsVersionDirty(region, version);
    }

    public ulong MarkGlobalDirty()
    {
        var version = NextVersion();
        _globalVersion = version;
        return version;
    }

    public ulong MarkRegionDirty(TRegionKey region)
    {
        ArgumentNullException.ThrowIfNull(region);
        var version = NextVersion();
        _regionVersions[region] = version;
        return version;
    }

    /// <summary>
    /// Records an entity transfer from <paramref name="fromRegion"/> to <paramref name="toRegion"/>,
    /// dirtying both regions and maintaining origin-region departure tracking so the origin region
    /// never duplicates migrated entities on reload.
    /// </summary>
    public void RecordTransfer(
        PersistentEntityId id,
        TRegionKey originRegion,
        TRegionKey fromRegion,
        TRegionKey toRegion)
    {
        if (!id.IsValid)
            throw new ArgumentException("Entity ID must be valid.", nameof(id));
        ArgumentNullException.ThrowIfNull(originRegion);
        ArgumentNullException.ThrowIfNull(fromRegion);
        ArgumentNullException.ThrowIfNull(toRegion);

        if (_regionComparer.Equals(fromRegion, toRegion))
            return;

        MarkRegionDirty(fromRegion);
        MarkRegionDirty(toRegion);

        if (_regionComparer.Equals(toRegion, originRegion))
        {
            if (_transferredOutOriginEntities.TryGetValue(originRegion, out var departed) && departed.Remove(id))
            {
                if (departed.Count == 0)
                    _transferredOutOriginEntities.Remove(originRegion);
                MarkRegionDirty(originRegion);
            }
        }
        else
        {
            if (!_transferredOutOriginEntities.TryGetValue(originRegion, out var departed))
            {
                departed = [];
                _transferredOutOriginEntities.Add(originRegion, departed);
            }

            if (departed.Add(id))
                MarkRegionDirty(originRegion);
        }
    }

    /// <summary>
    /// Records permanent removal of an entity that was owned by <paramref name="currentRegion"/>
    /// and originated in <paramref name="originRegion"/>, dirtying both affected regions and global state.
    /// </summary>
    public void RecordPermanentRemoval(
        PersistentEntityId id,
        TRegionKey originRegion,
        TRegionKey currentRegion)
    {
        if (!id.IsValid)
            throw new ArgumentException("Entity ID must be valid.", nameof(id));
        ArgumentNullException.ThrowIfNull(originRegion);
        ArgumentNullException.ThrowIfNull(currentRegion);

        MarkGlobalDirty();
        MarkRegionDirty(currentRegion);

        if (!_regionComparer.Equals(originRegion, currentRegion))
            MarkRegionDirty(originRegion);

        if (_transferredOutOriginEntities.TryGetValue(originRegion, out var departed) && departed.Remove(id))
        {
            if (departed.Count == 0)
                _transferredOutOriginEntities.Remove(originRegion);
        }

        AddRemovedOriginEntity(originRegion, id);
    }

    /// <summary>
    /// Records permanent removal of an unloaded authored/origin object belonging to <paramref name="originRegion"/>.
    /// </summary>
    public void RecordOriginObjectRemoval(PersistentEntityId id, TRegionKey originRegion)
    {
        if (!id.IsValid)
            throw new ArgumentException("Entity ID must be valid.", nameof(id));
        ArgumentNullException.ThrowIfNull(originRegion);

        MarkGlobalDirty();
        MarkRegionDirty(originRegion);

        if (_transferredOutOriginEntities.TryGetValue(originRegion, out var departed) && departed.Remove(id))
        {
            if (departed.Count == 0)
                _transferredOutOriginEntities.Remove(originRegion);
        }

        AddRemovedOriginEntity(originRegion, id);
    }

    public bool IsOriginEntityRemoved(TRegionKey originRegion, PersistentEntityId id)
    {
        ArgumentNullException.ThrowIfNull(originRegion);
        return id.IsValid &&
            _removedOriginEntities.TryGetValue(originRegion, out var set) &&
            set.Contains(id);
    }

    public bool IsOriginEntityTransferredOut(TRegionKey originRegion, PersistentEntityId id)
    {
        ArgumentNullException.ThrowIfNull(originRegion);
        return id.IsValid &&
            _transferredOutOriginEntities.TryGetValue(originRegion, out var set) &&
            set.Contains(id);
    }

    /// <summary>
    /// Returns <see langword="true"/> when an authored origin object of <paramref name="originRegion"/>
    /// must not be spawned from static region data because it was either permanently removed or
    /// transferred to another region.
    /// </summary>
    public bool IsOriginEntitySuppressed(TRegionKey originRegion, PersistentEntityId id) =>
        IsOriginEntityRemoved(originRegion, id) || IsOriginEntityTransferredOut(originRegion, id);

    public int CopyRemovedOriginEntities(TRegionKey originRegion, Span<PersistentEntityId> destination)
    {
        ArgumentNullException.ThrowIfNull(originRegion);
        if (!_removedOriginEntities.TryGetValue(originRegion, out var set) || set.Count == 0)
            return 0;

        if (destination.Length < set.Count)
            throw new ArgumentException("Destination span is too small for removed origin entities.", nameof(destination));

        var index = 0;
        foreach (var id in set)
            destination[index++] = id;
        return index;
    }

    public int CopyTransferredOutOriginEntities(TRegionKey originRegion, Span<PersistentEntityId> destination)
    {
        ArgumentNullException.ThrowIfNull(originRegion);
        if (!_transferredOutOriginEntities.TryGetValue(originRegion, out var set) || set.Count == 0)
            return 0;

        if (destination.Length < set.Count)
            throw new ArgumentException("Destination span is too small for transferred-out origin entities.", nameof(destination));

        var index = 0;
        foreach (var id in set)
            destination[index++] = id;
        return index;
    }

    /// <summary>
    /// Captures an immutable incremental snapshot containing global simulation state (timeline,
    /// scheduler, sequential ID cursor, tombstones) and only the regions currently marked dirty.
    /// Must be called on the simulation thread owning <paramref name="registry"/>,
    /// <paramref name="timeline"/>, and <paramref name="scheduler"/>.
    /// </summary>
    public RegionalDeltaSnapshot<TRegionKey, TEntityPayload, TEventPayload> CaptureSnapshot<TEntityPayload, TEventPayload>(
        PersistentEntityRegistry<TRegionKey> registry,
        SimulationTimeline timeline,
        SimulationEventScheduler<TEventPayload> scheduler,
        Func<PersistentEntityId, TEntityPayload> readEntityPayload)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(readEntityPayload);

        var timelineSnapshot = timeline.CaptureSnapshot();
        var eventSnapshot = scheduler.CaptureSnapshot();

        var tombstones = registry.PermanentlyRemovedCount == 0
            ? []
            : new PersistentEntityId[registry.PermanentlyRemovedCount];
        if (tombstones.Length > 0)
        {
            registry.CopyPermanentlyRemovedIds(tombstones);
            Array.Sort(tombstones);
        }

        List<RegionalDeltaRegionSnapshot<TRegionKey, TEntityPayload>>? dirtyRegions = null;
        foreach (var (region, version) in _regionVersions)
        {
            if (!IsVersionDirty(region, version))
                continue;

            dirtyRegions ??= [];
            var entityCount = registry.GetRegionEntityCount(region);
            PersistedEntityRecord<TRegionKey, TEntityPayload>[] entities;
            if (entityCount == 0)
            {
                entities = [];
            }
            else
            {
                var regionIds = new PersistentEntityId[entityCount];
                registry.CopyRegionEntities(region, regionIds);
                Array.Sort(regionIds);

                entities = new PersistedEntityRecord<TRegionKey, TEntityPayload>[entityCount];
                for (var i = 0; i < entityCount; i++)
                {
                    var id = regionIds[i];
                    if (registry.Resolve(id, out var record) != EntityResolutionStatus.Alive)
                        throw new InvalidOperationException($"Entity '{id}' listed in region '{region}' is not alive.");

                    entities[i] = new PersistedEntityRecord<TRegionKey, TEntityPayload>(
                        record.Id,
                        record.OriginRegion,
                        record.CurrentRegion,
                        record.TransferCount,
                        readEntityPayload(record.Id));
                }
            }

            var removedOriginIds = ToSortedArray(_removedOriginEntities, region);
            var transferredOutIds = ToSortedArray(_transferredOutOriginEntities, region);

            dirtyRegions.Add(new RegionalDeltaRegionSnapshot<TRegionKey, TEntityPayload>(
                region,
                version,
                entities,
                removedOriginIds,
                transferredOutIds));
        }

        return new RegionalDeltaSnapshot<TRegionKey, TEntityPayload, TEventPayload>(
            snapshotVersion: _changeVersion,
            globalVersion: _globalVersion,
            timeline: timelineSnapshot,
            events: eventSnapshot,
            nextSequentialId: registry.NextSequentialId,
            permanentlyRemovedIds: tombstones,
            dirtyRegions: dirtyRegions is null ? [] : [.. dirtyRegions]);
    }

    /// <summary>
    /// Marks only the versions actually captured by <paramref name="snapshot"/> as committed.
    /// Any mutation recorded after <see cref="CaptureSnapshot{TEntityPayload, TEventPayload}"/>
    /// retains a higher version and stays dirty for the next save.
    /// </summary>
    public void AcknowledgeCommitted<TEntityPayload, TEventPayload>(
        RegionalDeltaSnapshot<TRegionKey, TEntityPayload, TEventPayload> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.GlobalVersion > _committedGlobalVersion)
            _committedGlobalVersion = snapshot.GlobalVersion;

        var dirtyRegions = snapshot.DirtyRegions;
        for (var i = 0; i < dirtyRegions.Length; i++)
        {
            var regionSnapshot = dirtyRegions[i];
            if (!_committedRegionVersions.TryGetValue(regionSnapshot.Region, out var committed) ||
                regionSnapshot.RegionVersion > committed)
            {
                _committedRegionVersions[regionSnapshot.Region] = regionSnapshot.RegionVersion;
            }
        }
    }

    internal void RestoreFromLoadedRegions(
        ReadOnlySpan<(TRegionKey Region, PersistentEntityId[] RemovedOriginIds, PersistentEntityId[] TransferredOutOriginIds)> regions)
    {
        _regionVersions.Clear();
        _committedRegionVersions.Clear();
        _removedOriginEntities.Clear();
        _transferredOutOriginEntities.Clear();
        _changeVersion = 0;
        _globalVersion = 0;
        _committedGlobalVersion = 0;

        for (var i = 0; i < regions.Length; i++)
        {
            var (region, removedIds, transferredOutIds) = regions[i];
            if (removedIds.Length > 0)
            {
                var set = new HashSet<PersistentEntityId>(removedIds.Length);
                for (var j = 0; j < removedIds.Length; j++)
                    set.Add(removedIds[j]);
                _removedOriginEntities[region] = set;
            }

            if (transferredOutIds.Length > 0)
            {
                var set = new HashSet<PersistentEntityId>(transferredOutIds.Length);
                for (var j = 0; j < transferredOutIds.Length; j++)
                    set.Add(transferredOutIds[j]);
                _transferredOutOriginEntities[region] = set;
            }
        }
    }

    private ulong NextVersion() => checked(++_changeVersion);

    private bool IsVersionDirty(TRegionKey region, ulong version)
    {
        if (version == 0)
            return false;

        return !_committedRegionVersions.TryGetValue(region, out var committed) || version > committed;
    }

    private void AddRemovedOriginEntity(TRegionKey originRegion, PersistentEntityId id)
    {
        if (!_removedOriginEntities.TryGetValue(originRegion, out var removed))
        {
            removed = [];
            _removedOriginEntities.Add(originRegion, removed);
        }

        removed.Add(id);
    }

    private static PersistentEntityId[] ToSortedArray(
        Dictionary<TRegionKey, HashSet<PersistentEntityId>> source,
        TRegionKey region)
    {
        if (!source.TryGetValue(region, out var set) || set.Count == 0)
            return [];

        var result = new PersistentEntityId[set.Count];
        var index = 0;
        foreach (var id in set)
            result[index++] = id;
        Array.Sort(result);
        return result;
    }
}
