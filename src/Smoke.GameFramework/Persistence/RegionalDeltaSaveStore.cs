using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Smoke.Core;
using Smoke.World;

namespace Smoke.Persistence;

/// <summary>Summary returned after committing a <see cref="RegionalDeltaSnapshot{TRegionKey, TEntityPayload, TEventPayload}"/>.</summary>
public sealed class RegionalSaveCommitResult<TRegionKey>
    where TRegionKey : notnull
{
    public RegionalSaveCommitResult(
        ulong commitGeneration,
        IReadOnlyList<TRegionKey> writtenRegions,
        IReadOnlyList<TRegionKey> preservedRegions,
        IReadOnlyList<TRegionKey> removedRegions)
    {
        CommitGeneration = commitGeneration;
        WrittenRegions = writtenRegions;
        PreservedRegions = preservedRegions;
        RemovedRegions = removedRegions;
    }

    public ulong CommitGeneration { get; }
    public IReadOnlyList<TRegionKey> WrittenRegions { get; }
    public IReadOnlyList<TRegionKey> PreservedRegions { get; }
    public IReadOnlyList<TRegionKey> RemovedRegions { get; }
}

/// <summary>Summary returned after loading a regional delta save into live simulation state.</summary>
public sealed class RegionalSaveLoadResult<TRegionKey>
    where TRegionKey : notnull
{
    public RegionalSaveLoadResult(
        ulong commitGeneration,
        bool recoveredFromBackup,
        int loadedRegionCount,
        int loadedEntityCount,
        int loadedEventCount,
        int loadedTombstoneCount,
        IReadOnlyList<TRegionKey> loadedRegions)
    {
        CommitGeneration = commitGeneration;
        RecoveredFromBackup = recoveredFromBackup;
        LoadedRegionCount = loadedRegionCount;
        LoadedEntityCount = loadedEntityCount;
        LoadedEventCount = loadedEventCount;
        LoadedTombstoneCount = loadedTombstoneCount;
        LoadedRegions = loadedRegions;
    }

    public ulong CommitGeneration { get; }
    public bool RecoveredFromBackup { get; }
    public int LoadedRegionCount { get; }
    public int LoadedEntityCount { get; }
    public int LoadedEventCount { get; }
    public int LoadedTombstoneCount { get; }
    public IReadOnlyList<TRegionKey> LoadedRegions { get; }
}

/// <summary>
/// Crash-safe, versioned regional incremental persistence store.
/// Writes only modified region blobs (<c>.smkr</c>) using generation-stamped files and publishes
/// global state (timeline, scheduler, tombstones, next sequential ID, and region table) atomically
/// through a single manifest (<c>manifest.smkm</c>) with automatic backup recovery (<c>manifest.smkm.bak</c>).
/// </summary>
public sealed class RegionalDeltaSaveStore<TRegionKey, TEntityPayload, TEventPayload>
    where TRegionKey : notnull
{
    public const uint ManifestFormatVersion = 1;
    public const uint RegionFormatVersion = 1;

    private const uint ManifestMagic = 0x4D4B4D53u; // "SMKM"
    private const uint RegionMagic = 0x524B4D53u;   // "SMKR"
    private const uint FlagCompressed = 1u;

    private const int MaxPayloadBytes = 64 * 1024 * 1024;
    private const int MaxCollectionEntries = 4 * 1024 * 1024;

    private const string ManifestFileName = "manifest.smkm";
    private const string BackupManifestFileName = "manifest.smkm.bak";
    private const string RegionsDirectoryName = "regions";

    private readonly IBinaryCodec<TRegionKey> _regionKeyCodec;
    private readonly IBinaryCodec<TEntityPayload> _entityPayloadCodec;
    private readonly IBinaryCodec<TEventPayload> _eventPayloadCodec;
    private readonly IEqualityComparer<TRegionKey> _regionComparer;
    private readonly Func<string, ReadOnlyMemory<byte>, CancellationToken, Task> _writeFileAsync;
    private readonly bool _compressWithZstandard;

    private int _commitInProgress;
    private ulong _lastCommittedGeneration;
    private Dictionary<TRegionKey, RegionFileEntry>? _lastCommittedRegions;
    private byte[]? _lastCommittedManifestBytes;

    public RegionalDeltaSaveStore(
        string directoryPath,
        IBinaryCodec<TRegionKey> regionKeyCodec,
        IBinaryCodec<TEntityPayload> entityPayloadCodec,
        IBinaryCodec<TEventPayload> eventPayloadCodec,
        IEqualityComparer<TRegionKey>? regionKeyComparer = null,
        bool compressWithZstandard = true,
        Func<string, ReadOnlyMemory<byte>, CancellationToken, Task>? atomicWriteAsync = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentNullException.ThrowIfNull(regionKeyCodec);
        ArgumentNullException.ThrowIfNull(entityPayloadCodec);
        ArgumentNullException.ThrowIfNull(eventPayloadCodec);

        DirectoryPath = Path.GetFullPath(directoryPath);
        ManifestPath = Path.Combine(DirectoryPath, ManifestFileName);
        BackupManifestPath = Path.Combine(DirectoryPath, BackupManifestFileName);
        RegionsDirectoryPath = Path.Combine(DirectoryPath, RegionsDirectoryName);

        _regionKeyCodec = regionKeyCodec;
        _entityPayloadCodec = entityPayloadCodec;
        _eventPayloadCodec = eventPayloadCodec;
        _regionComparer = regionKeyComparer ?? EqualityComparer<TRegionKey>.Default;
        _compressWithZstandard = compressWithZstandard;
        _writeFileAsync = atomicWriteAsync ?? DefaultAtomicWriteAsync;
    }

    public string DirectoryPath { get; }
    public string ManifestPath { get; }
    public string BackupManifestPath { get; }
    public string RegionsDirectoryPath { get; }

    public bool HasCommittedSave => File.Exists(ManifestPath) || File.Exists(BackupManifestPath);

    /// <summary>
    /// Commits <paramref name="snapshot"/> incrementally: writes only dirty region blobs to new
    /// generation-stamped files, preserves untouched region files on disk, updates the backup manifest,
    /// and atomically publishes the new manifest so cross-region transfers are all-or-nothing.
    /// </summary>
    public async Task<RegionalSaveCommitResult<TRegionKey>> CommitAsync(
        RegionalDeltaSnapshot<TRegionKey, TEntityPayload, TEventPayload> snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (Interlocked.CompareExchange(ref _commitInProgress, 1, 0) != 0)
            throw new InvalidOperationException("Another regional delta save commit is already in progress on this store.");

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(DirectoryPath);
            Directory.CreateDirectory(RegionsDirectoryPath);

            var (baseGeneration, baseRegions, baseManifestBytes) = EnsureBaseState();
            var nextGeneration = checked(baseGeneration + 1UL);
            var nextRegions = new Dictionary<TRegionKey, RegionFileEntry>(baseRegions, _regionComparer);

            var writtenRegions = new List<TRegionKey>(snapshot.DirtyRegions.Length);
            var removedRegions = new List<TRegionKey>();
            var dirtySet = new HashSet<TRegionKey>(_regionComparer);

            for (var i = 0; i < snapshot.DirtyRegions.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var regionSnapshot = snapshot.DirtyRegions[i];
                if (!dirtySet.Add(regionSnapshot.Region))
                    throw new InvalidOperationException($"Duplicate dirty region '{regionSnapshot.Region}' in snapshot.");

                if (regionSnapshot.IsEmpty)
                {
                    if (nextRegions.Remove(regionSnapshot.Region))
                        removedRegions.Add(regionSnapshot.Region);
                    continue;
                }

                var fileName = BuildRegionFileName(regionSnapshot.Region, nextGeneration);
                var filePath = Path.Combine(RegionsDirectoryPath, fileName);
                var regionBytes = EncodeRegionFile(regionSnapshot);
                await _writeFileAsync(filePath, regionBytes, cancellationToken).ConfigureAwait(false);

                nextRegions[regionSnapshot.Region] = new RegionFileEntry(regionSnapshot.Region, fileName, nextGeneration);
                writtenRegions.Add(regionSnapshot.Region);
            }

            var preservedRegions = new List<TRegionKey>();
            foreach (var region in nextRegions.Keys)
            {
                if (!dirtySet.Contains(region))
                    preservedRegions.Add(region);
            }

            var manifestBytes = EncodeManifestFile(nextGeneration, snapshot, nextRegions);

            if (baseManifestBytes is not null)
                await _writeFileAsync(BackupManifestPath, baseManifestBytes, cancellationToken).ConfigureAwait(false);

            await _writeFileAsync(ManifestPath, manifestBytes, cancellationToken).ConfigureAwait(false);

            _lastCommittedGeneration = nextGeneration;
            _lastCommittedRegions = nextRegions;
            _lastCommittedManifestBytes = manifestBytes;

            CleanupObsoleteRegionFiles(nextRegions, baseRegions);

            return new RegionalSaveCommitResult<TRegionKey>(
                nextGeneration,
                writtenRegions,
                preservedRegions,
                removedRegions);
        }
        finally
        {
            Volatile.Write(ref _commitInProgress, 0);
        }
    }

    /// <summary>
    /// Validates and loads the latest intact commit into <paramref name="registry"/>,
    /// <paramref name="timeline"/>, <paramref name="scheduler"/>, and optional <paramref name="tracker"/>.
    /// Automatically recovers from <c>manifest.smkm.bak</c> if the primary manifest or any of its
    /// referenced region files was truncated or corrupted. Never partially mutates live state on failure.
    /// </summary>
    public RegionalSaveLoadResult<TRegionKey> LoadInto(
        PersistentEntityRegistry<TRegionKey> registry,
        SimulationTimeline timeline,
        SimulationEventScheduler<TEventPayload> scheduler,
        RegionalDeltaTracker<TRegionKey>? tracker,
        Action<PersistentEntityId, TEntityPayload> applyEntityPayload)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(applyEntityPayload);

        var (loaded, recoveredFromBackup, rawManifestBytes) = LoadValidatedFromDisk(registry.Capacity);
        ApplyLoadedCommit(loaded, registry, timeline, scheduler, tracker, applyEntityPayload);

        _lastCommittedGeneration = loaded.Manifest.CommitGeneration;
        _lastCommittedRegions = BuildRegionTable(loaded.Manifest.Regions);
        _lastCommittedManifestBytes = rawManifestBytes;

        var loadedRegionKeys = new TRegionKey[loaded.Regions.Length];
        for (var i = 0; i < loaded.Regions.Length; i++)
            loadedRegionKeys[i] = loaded.Regions[i].Region;

        return new RegionalSaveLoadResult<TRegionKey>(
            loaded.Manifest.CommitGeneration,
            recoveredFromBackup,
            loaded.Regions.Length,
            loaded.TotalEntityCount,
            loaded.Manifest.Events.PendingCount,
            loaded.Manifest.PermanentlyRemovedIds.Length,
            loadedRegionKeys);
    }

    /// <summary>
    /// Attempts to load a committed save if present. Returns <see langword="null"/> only when neither
    /// <c>manifest.smkm</c> nor <c>manifest.smkm.bak</c> exists.
    /// </summary>
    public RegionalSaveLoadResult<TRegionKey>? TryLoadInto(
        PersistentEntityRegistry<TRegionKey> registry,
        SimulationTimeline timeline,
        SimulationEventScheduler<TEventPayload> scheduler,
        RegionalDeltaTracker<TRegionKey>? tracker,
        Action<PersistentEntityId, TEntityPayload> applyEntityPayload)
    {
        if (!HasCommittedSave)
            return null;

        return LoadInto(registry, timeline, scheduler, tracker, applyEntityPayload);
    }

    /// <summary>
    /// Returns the currently committed region file path on disk for <paramref name="region"/>, or
    /// <see langword="null"/> if the region has no committed blob. Useful for diagnostics and verification.
    /// </summary>
    public string? TryGetCommittedRegionFilePath(TRegionKey region)
    {
        ArgumentNullException.ThrowIfNull(region);
        var (_, regions, _) = EnsureBaseState();
        return regions.TryGetValue(region, out var entry)
            ? Path.Combine(RegionsDirectoryPath, entry.FileName)
            : null;
    }

    private (ulong Generation, Dictionary<TRegionKey, RegionFileEntry> Regions, byte[]? ManifestBytes) EnsureBaseState()
    {
        if (_lastCommittedRegions is not null)
            return (_lastCommittedGeneration, _lastCommittedRegions, _lastCommittedManifestBytes);

        if (File.Exists(ManifestPath))
        {
            try
            {
                var raw = File.ReadAllBytes(ManifestPath);
                var manifest = DecodeManifestFile(raw);
                var table = BuildRegionTable(manifest.Regions);
                _lastCommittedGeneration = manifest.CommitGeneration;
                _lastCommittedRegions = table;
                _lastCommittedManifestBytes = raw;
                return (manifest.CommitGeneration, table, raw);
            }
            catch (Exception ex) when (IsRecoverableLoadException(ex))
            {
                // Fall through to backup manifest if primary is truncated/corrupt.
            }
        }

        if (File.Exists(BackupManifestPath))
        {
            try
            {
                var raw = File.ReadAllBytes(BackupManifestPath);
                var manifest = DecodeManifestFile(raw);
                var table = BuildRegionTable(manifest.Regions);
                _lastCommittedGeneration = manifest.CommitGeneration;
                _lastCommittedRegions = table;
                _lastCommittedManifestBytes = raw;
                return (manifest.CommitGeneration, table, raw);
            }
            catch (Exception ex) when (IsRecoverableLoadException(ex))
            {
                // Treat as no valid prior commit.
            }
        }

        return (0UL, new Dictionary<TRegionKey, RegionFileEntry>(_regionComparer), null);
    }

    private (LoadedCommit Commit, bool RecoveredFromBackup, byte[] RawManifestBytes) LoadValidatedFromDisk(int registryCapacity)
    {
        Exception? primaryFailure = null;
        if (File.Exists(ManifestPath))
        {
            try
            {
                var raw = File.ReadAllBytes(ManifestPath);
                var commit = DecodeAndValidateCommit(raw, registryCapacity);
                return (commit, false, raw);
            }
            catch (Exception ex) when (IsRecoverableLoadException(ex))
            {
                primaryFailure = ex;
            }
        }

        if (File.Exists(BackupManifestPath))
        {
            try
            {
                var raw = File.ReadAllBytes(BackupManifestPath);
                var commit = DecodeAndValidateCommit(raw, registryCapacity);
                return (commit, true, raw);
            }
            catch (Exception backupFailure) when (IsRecoverableLoadException(backupFailure))
            {
                throw new InvalidDataException(
                    "Both primary and backup regional save manifests failed validation.",
                    primaryFailure ?? backupFailure);
            }
        }

        if (primaryFailure is not null)
        {
            throw primaryFailure is InvalidDataException or EndOfStreamException
                ? primaryFailure
                : new InvalidDataException("Primary regional save failed validation.", primaryFailure);
        }

        throw new FileNotFoundException("No regional save manifest was found.", ManifestPath);
    }

    private LoadedCommit DecodeAndValidateCommit(byte[] rawManifestBytes, int registryCapacity)
    {
        var manifest = DecodeManifestFile(rawManifestBytes);

        // Validate timeline snapshot invariants.
        if (manifest.Timeline.CurrentTime.Microseconds < 0)
            throw new InvalidDataException("Saved timeline has negative time.");
        if (!double.IsFinite(manifest.Timeline.FractionalMicroseconds) ||
            manifest.Timeline.FractionalMicroseconds < 0d ||
            manifest.Timeline.FractionalMicroseconds >= 1d)
        {
            throw new InvalidDataException("Saved timeline has out-of-range fractional microseconds.");
        }

        // Validate sequential ID cursor.
        if (manifest.NextSequentialId == 0UL || manifest.NextSequentialId >= PersistentEntityId.AuthoredKeyBit)
            throw new InvalidDataException($"Saved NextSequentialId {manifest.NextSequentialId} is out of range.");

        // Validate scheduler snapshot invariants.
        ValidateSchedulerSnapshot(manifest.Events);

        // Validate permanent removals.
        var tombstones = new HashSet<PersistentEntityId>(manifest.PermanentlyRemovedIds.Length);
        for (var i = 0; i < manifest.PermanentlyRemovedIds.Length; i++)
        {
            var id = manifest.PermanentlyRemovedIds[i];
            if (!id.IsValid || !tombstones.Add(id))
                throw new InvalidDataException($"Invalid or duplicate tombstone '{id}' in manifest.");
        }

        // Validate and decode all referenced region blobs before mutating any live state.
        var seenRegions = new HashSet<TRegionKey>(_regionComparer);
        var seenEntityIds = new HashSet<PersistentEntityId>();
        var decodedRegions = new DecodedRegion[manifest.Regions.Length];
        var totalEntities = 0;

        for (var i = 0; i < manifest.Regions.Length; i++)
        {
            var entry = manifest.Regions[i];
            if (!seenRegions.Add(entry.Region))
                throw new InvalidDataException($"Duplicate region '{entry.Region}' in manifest.");

            ValidateSafeRegionFileName(entry.FileName);
            var regionPath = Path.Combine(RegionsDirectoryPath, entry.FileName);
            if (!File.Exists(regionPath))
                throw new InvalidDataException($"Missing region file '{entry.FileName}' referenced by manifest.");

            var regionBytes = File.ReadAllBytes(regionPath);
            var decoded = DecodeRegionFile(regionBytes);

            if (!_regionComparer.Equals(decoded.Region, entry.Region))
                throw new InvalidDataException($"Region file '{entry.FileName}' declares region '{decoded.Region}', expected '{entry.Region}'.");

            for (var e = 0; e < decoded.Entities.Length; e++)
            {
                var entity = decoded.Entities[e];
                if (!entity.Id.IsValid)
                    throw new InvalidDataException($"Invalid entity ID in region '{entry.Region}'.");
                if (!_regionComparer.Equals(entity.CurrentRegion, entry.Region))
                    throw new InvalidDataException($"Entity '{entity.Id}' in region file '{entry.Region}' reports mismatched CurrentRegion '{entity.CurrentRegion}'.");
                if (tombstones.Contains(entity.Id))
                    throw new InvalidDataException($"Entity '{entity.Id}' is both live in region '{entry.Region}' and permanently removed.");
                if (!seenEntityIds.Add(entity.Id))
                    throw new InvalidDataException($"Duplicate live entity '{entity.Id}' across saved regions.");
            }

            totalEntities = checked(totalEntities + decoded.Entities.Length);
            decodedRegions[i] = decoded;
        }

        if (totalEntities > registryCapacity)
            throw new InvalidDataException($"Saved live entity count ({totalEntities}) exceeds registry capacity ({registryCapacity}).");

        return new LoadedCommit(manifest, decodedRegions, totalEntities);
    }

    private void ApplyLoadedCommit(
        LoadedCommit loaded,
        PersistentEntityRegistry<TRegionKey> registry,
        SimulationTimeline timeline,
        SimulationEventScheduler<TEventPayload> scheduler,
        RegionalDeltaTracker<TRegionKey>? tracker,
        Action<PersistentEntityId, TEntityPayload> applyEntityPayload)
    {
        registry.Clear();
        registry.AdvanceNextId(loaded.Manifest.NextSequentialId);

        for (var i = 0; i < loaded.Manifest.PermanentlyRemovedIds.Length; i++)
            registry.RemovePermanently(loaded.Manifest.PermanentlyRemovedIds[i]);

        for (var i = 0; i < loaded.Regions.Length; i++)
        {
            var region = loaded.Regions[i];
            for (var e = 0; e < region.Entities.Length; e++)
            {
                var entity = region.Entities[e];
                var status = registry.TryRegister(
                    entity.Id,
                    entity.OriginRegion,
                    entity.CurrentRegion,
                    entity.TransferCount,
                    out _);
                if (status != EntityRegistrationStatus.Registered)
                {
                    throw new InvalidOperationException(
                        $"Failed to register validated entity '{entity.Id}' into region '{entity.CurrentRegion}': {status}.");
                }

                applyEntityPayload(entity.Id, entity.Payload);
            }
        }

        timeline.Restore(loaded.Manifest.Timeline);
        scheduler.Restore(loaded.Manifest.Events);

        if (tracker is not null)
        {
            var regionMarkers = new (TRegionKey Region, PersistentEntityId[] RemovedOriginIds, PersistentEntityId[] TransferredOutOriginIds)[loaded.Regions.Length];
            for (var i = 0; i < loaded.Regions.Length; i++)
            {
                regionMarkers[i] = (
                    loaded.Regions[i].Region,
                    loaded.Regions[i].RemovedOriginIds,
                    loaded.Regions[i].TransferredOutOriginIds);
            }

            tracker.RestoreFromLoadedRegions(regionMarkers);
        }
    }

    private byte[] EncodeManifestFile(
        ulong commitGeneration,
        RegionalDeltaSnapshot<TRegionKey, TEntityPayload, TEventPayload> snapshot,
        Dictionary<TRegionKey, RegionFileEntry> regionTable)
    {
        using var payload = new MemoryStream(1024);
        using (var writer = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(commitGeneration);
            writer.Write(snapshot.Timeline.CurrentTime.Microseconds);
            writer.Write(snapshot.Timeline.IsPaused);
            writer.Write(BitConverter.DoubleToInt64Bits(snapshot.Timeline.FractionalMicroseconds));
            writer.Write(snapshot.NextSequentialId);

            // Global scheduled events (stored once in the manifest, never duplicated per region).
            writer.Write(snapshot.Events.NextEventId);
            var pendingEvents = snapshot.Events.PendingEvents;
            writer.Write(pendingEvents.Length);
            for (var i = 0; i < pendingEvents.Length; i++)
            {
                ref readonly var ev = ref pendingEvents[i];
                writer.Write(ev.Id.Value);
                writer.Write(ev.DueAt.Microseconds);
                writer.Write(ev.Interval.Microseconds);
                writer.Write((byte)ev.BacklogPolicy);
                _eventPayloadCodec.Write(writer, ev.Payload);
            }

            // Global permanent removals (tombstones).
            writer.Write(snapshot.PermanentlyRemovedIds.Length);
            for (var i = 0; i < snapshot.PermanentlyRemovedIds.Length; i++)
                writer.Write(snapshot.PermanentlyRemovedIds[i].Value);

            // Region file table in deterministic order by filename.
            var orderedEntries = new RegionFileEntry[regionTable.Count];
            var idx = 0;
            foreach (var entry in regionTable.Values)
                orderedEntries[idx++] = entry;
            Array.Sort(orderedEntries, static (a, b) => string.CompareOrdinal(a.FileName, b.FileName));

            writer.Write(orderedEntries.Length);
            for (var i = 0; i < orderedEntries.Length; i++)
            {
                _regionKeyCodec.Write(writer, orderedEntries[i].Region);
                writer.Write(orderedEntries[i].FileName);
                writer.Write(orderedEntries[i].Generation);
            }
        }

        return WrapFramedFile(ManifestMagic, ManifestFormatVersion, payload.GetBuffer(), (int)payload.Length);
    }

    private DecodedManifest DecodeManifestFile(byte[] rawBytes)
    {
        var payload = UnwrapFramedFile(rawBytes, ManifestMagic, ManifestFormatVersion, "manifest");
        using var stream = new MemoryStream(payload, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);

        var commitGeneration = reader.ReadUInt64();
        var currentTimeMicroseconds = reader.ReadInt64();
        var isPaused = reader.ReadBoolean();
        var fractionalBits = reader.ReadInt64();
        var fractionalMicroseconds = BitConverter.Int64BitsToDouble(fractionalBits);
        var nextSequentialId = reader.ReadUInt64();

        var nextEventId = reader.ReadUInt64();
        var eventCount = reader.ReadBoundedCount(MaxCollectionEntries, "scheduled events");
        var pendingEvents = eventCount == 0
            ? []
            : new ScheduledSimulationEvent<TEventPayload>[eventCount];
        for (var i = 0; i < eventCount; i++)
        {
            var id = new SimulationEventId(reader.ReadUInt64());
            var dueAt = SimulationTime.FromMicroseconds(reader.ReadInt64());
            var interval = SimulationTime.FromMicroseconds(reader.ReadInt64());
            var backlogPolicy = (SimulationEventBacklogPolicy)reader.ReadByte();
            var eventPayload = _eventPayloadCodec.Read(reader);
            pendingEvents[i] = new ScheduledSimulationEvent<TEventPayload>(
                id, dueAt, interval, backlogPolicy, eventPayload);
        }

        var tombstoneCount = reader.ReadBoundedCount(MaxCollectionEntries, "permanent removals");
        var tombstones = tombstoneCount == 0 ? [] : new PersistentEntityId[tombstoneCount];
        for (var i = 0; i < tombstoneCount; i++)
            tombstones[i] = new PersistentEntityId(reader.ReadUInt64());

        var regionCount = reader.ReadBoundedCount(MaxCollectionEntries, "region entries");
        var regions = regionCount == 0 ? [] : new RegionFileEntry[regionCount];
        for (var i = 0; i < regionCount; i++)
        {
            var regionKey = _regionKeyCodec.Read(reader);
            var fileName = reader.ReadString();
            var generation = reader.ReadUInt64();
            regions[i] = new RegionFileEntry(regionKey, fileName, generation);
        }

        if (stream.Position != stream.Length)
            throw new InvalidDataException("Unexpected trailing bytes in regional save manifest.");

        if (nextEventId == 0UL)
            throw new InvalidDataException("Saved scheduler NextEventId cannot be zero.");

        return new DecodedManifest(
            commitGeneration,
            new SimulationTimelineSnapshot(
                SimulationTime.FromMicroseconds(currentTimeMicroseconds),
                isPaused,
                fractionalMicroseconds),
            new SimulationEventSchedulerSnapshot<TEventPayload>(nextEventId, pendingEvents),
            nextSequentialId,
            tombstones,
            regions);
    }

    private byte[] EncodeRegionFile(RegionalDeltaRegionSnapshot<TRegionKey, TEntityPayload> regionSnapshot)
    {
        using var payload = new MemoryStream(1024);
        using (var writer = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true))
        {
            _regionKeyCodec.Write(writer, regionSnapshot.Region);

            writer.Write(regionSnapshot.Entities.Length);
            for (var i = 0; i < regionSnapshot.Entities.Length; i++)
            {
                ref readonly var entity = ref regionSnapshot.Entities[i];
                writer.Write(entity.Id.Value);
                _regionKeyCodec.Write(writer, entity.OriginRegion);
                _regionKeyCodec.Write(writer, entity.CurrentRegion);
                writer.Write(entity.TransferCount);
                _entityPayloadCodec.Write(writer, entity.Payload);
            }

            writer.Write(regionSnapshot.RemovedOriginIds.Length);
            for (var i = 0; i < regionSnapshot.RemovedOriginIds.Length; i++)
                writer.Write(regionSnapshot.RemovedOriginIds[i].Value);

            writer.Write(regionSnapshot.TransferredOutOriginIds.Length);
            for (var i = 0; i < regionSnapshot.TransferredOutOriginIds.Length; i++)
                writer.Write(regionSnapshot.TransferredOutOriginIds[i].Value);
        }

        return WrapFramedFile(RegionMagic, RegionFormatVersion, payload.GetBuffer(), (int)payload.Length);
    }

    private DecodedRegion DecodeRegionFile(byte[] rawBytes)
    {
        var payload = UnwrapFramedFile(rawBytes, RegionMagic, RegionFormatVersion, "region");
        using var stream = new MemoryStream(payload, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);

        var region = _regionKeyCodec.Read(reader);

        var entityCount = reader.ReadBoundedCount(MaxCollectionEntries, "region entities");
        var entities = entityCount == 0 ? [] : new PersistedEntityRecord<TRegionKey, TEntityPayload>[entityCount];
        for (var i = 0; i < entityCount; i++)
        {
            var id = new PersistentEntityId(reader.ReadUInt64());
            var originRegion = _regionKeyCodec.Read(reader);
            var currentRegion = _regionKeyCodec.Read(reader);
            var transferCount = reader.ReadUInt32();
            var entityPayload = _entityPayloadCodec.Read(reader);
            entities[i] = new PersistedEntityRecord<TRegionKey, TEntityPayload>(
                id, originRegion, currentRegion, transferCount, entityPayload);
        }

        var removedCount = reader.ReadBoundedCount(MaxCollectionEntries, "removed origin entities");
        var removedIds = removedCount == 0 ? [] : new PersistentEntityId[removedCount];
        for (var i = 0; i < removedCount; i++)
            removedIds[i] = new PersistentEntityId(reader.ReadUInt64());

        var transferredCount = reader.ReadBoundedCount(MaxCollectionEntries, "transferred-out origin entities");
        var transferredIds = transferredCount == 0 ? [] : new PersistentEntityId[transferredCount];
        for (var i = 0; i < transferredCount; i++)
            transferredIds[i] = new PersistentEntityId(reader.ReadUInt64());

        if (stream.Position != stream.Length)
            throw new InvalidDataException("Unexpected trailing bytes in regional save file.");

        return new DecodedRegion(region, entities, removedIds, transferredIds);
    }

    private byte[] WrapFramedFile(uint magic, uint formatVersion, byte[] payloadBuffer, int payloadLength)
    {
        var crc = ComputeCrc32(payloadBuffer.AsSpan(0, payloadLength));
        var flags = _compressWithZstandard ? FlagCompressed : 0u;

        using var output = new MemoryStream(payloadLength + 32);
        using (var headerWriter = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true))
        {
            headerWriter.Write(magic);
            headerWriter.Write(formatVersion);
            headerWriter.Write(flags);
            headerWriter.Write(payloadLength);
            headerWriter.Write(crc);
            headerWriter.Flush();
        }

        if (_compressWithZstandard)
        {
            using var zstd = new ZstandardStream(
                output,
                new ZstandardCompressionOptions { Quality = 3, AppendChecksum = true },
                leaveOpen: true);
            zstd.Write(payloadBuffer, 0, payloadLength);
        }
        else
        {
            output.Write(payloadBuffer, 0, payloadLength);
        }

        return output.ToArray();
    }

    private static byte[] UnwrapFramedFile(byte[] rawBytes, uint expectedMagic, uint expectedVersion, string kind)
    {
        if (rawBytes.Length < 20)
            throw new EndOfStreamException($"Truncated {kind} file header.");

        using var input = new MemoryStream(rawBytes, writable: false);
        uint magic;
        uint version;
        uint flags;
        int uncompressedLength;
        uint expectedCrc;
        using (var headerReader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true))
        {
            magic = headerReader.ReadUInt32();
            version = headerReader.ReadUInt32();
            flags = headerReader.ReadUInt32();
            uncompressedLength = headerReader.ReadInt32();
            expectedCrc = headerReader.ReadUInt32();
        }

        if (magic != expectedMagic)
            throw new InvalidDataException($"Invalid {kind} magic 0x{magic:X8} (expected 0x{expectedMagic:X8}).");
        if (version != expectedVersion)
            throw new InvalidDataException($"Unsupported {kind} format version {version}.");
        if ((flags & ~FlagCompressed) != 0u)
            throw new InvalidDataException($"Unsupported {kind} flags 0x{flags:X8}.");
        if (uncompressedLength < 0 || uncompressedLength > MaxPayloadBytes)
            throw new InvalidDataException($"Invalid {kind} uncompressed length {uncompressedLength}.");

        var payload = new byte[uncompressedLength];
        if ((flags & FlagCompressed) != 0u)
        {
            using var zstd = new ZstandardStream(input, CompressionMode.Decompress, leaveOpen: true);
            ReadExactBytes(zstd, payload, kind);
            if (zstd.ReadByte() != -1)
                throw new InvalidDataException($"Unexpected trailing compressed data in {kind} file.");
        }
        else
        {
            ReadExactBytes(input, payload, kind);
            if (input.Position != input.Length)
                throw new InvalidDataException($"Unexpected trailing raw data in {kind} file.");
        }

        var actualCrc = ComputeCrc32(payload);
        if (actualCrc != expectedCrc)
            throw new InvalidDataException($"Checksum mismatch in {kind} file (expected 0x{expectedCrc:X8}, actual 0x{actualCrc:X8}).");

        return payload;
    }

    private static void ReadExactBytes(Stream source, byte[] destination, string kind)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            var read = source.Read(destination, offset, destination.Length - offset);
            if (read == 0)
                throw new EndOfStreamException($"Truncated {kind} payload (read {offset} of {destination.Length} bytes).");
            offset += read;
        }
    }

    private string BuildRegionFileName(TRegionKey region, ulong generation)
    {
        using var keyStream = new MemoryStream(64);
        using (var writer = new BinaryWriter(keyStream, Encoding.UTF8, leaveOpen: true))
            _regionKeyCodec.Write(writer, region);

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(keyStream.GetBuffer().AsSpan(0, (int)keyStream.Length), hash);
        var hex = Convert.ToHexStringLower(hash[..16]);
        return $"r-{hex}.g{generation}.smkr";
    }

    private Dictionary<TRegionKey, RegionFileEntry> BuildRegionTable(RegionFileEntry[] entries)
    {
        var table = new Dictionary<TRegionKey, RegionFileEntry>(entries.Length, _regionComparer);
        for (var i = 0; i < entries.Length; i++)
            table[entries[i].Region] = entries[i];
        return table;
    }

    private void CleanupObsoleteRegionFiles(
        Dictionary<TRegionKey, RegionFileEntry> activeRegions,
        Dictionary<TRegionKey, RegionFileEntry> backupRegions)
    {
        if (!Directory.Exists(RegionsDirectoryPath))
            return;

        var keep = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in activeRegions.Values)
            keep.Add(entry.FileName);
        foreach (var entry in backupRegions.Values)
            keep.Add(entry.FileName);

        try
        {
            foreach (var filePath in Directory.EnumerateFiles(RegionsDirectoryPath, "*.smkr"))
            {
                var name = Path.GetFileName(filePath);
                // Only collect files in this store's generated region namespace.
                if (name.Length >= 42 && name.StartsWith("r-", StringComparison.Ordinal) &&
                    name.AsSpan(34, 2).SequenceEqual(".g") &&
                    name.EndsWith(".smkr", StringComparison.Ordinal) &&
                    !name.AsSpan(2, 32).ContainsAnyExcept("0123456789abcdef") &&
                    !name.AsSpan(36, name.Length - 41).ContainsAnyExceptInRange('0', '9') &&
                    !keep.Contains(name))
                {
                    try
                    {
                        File.Delete(filePath);
                    }
                    catch
                    {
                        // Best-effort garbage collection of unreferenced region blobs.
                    }
                }
            }
        }
        catch
        {
            // Directory enumeration failures during cleanup must not fail a committed save.
        }
    }

    private static void ValidateSchedulerSnapshot(in SimulationEventSchedulerSnapshot<TEventPayload> snapshot)
    {
        if (snapshot.NextEventId == 0UL)
            throw new InvalidDataException("Saved scheduler NextEventId must be non-zero.");

        var pending = snapshot.PendingEvents;
        ulong maxId = 0;
        var seen = pending.Length > 1 ? new HashSet<ulong>(pending.Length) : null;
        for (var i = 0; i < pending.Length; i++)
        {
            ref readonly var ev = ref pending[i];
            if (!ev.Id.IsValid)
                throw new InvalidDataException("Saved pending event has invalid ID.");
            if (ev.DueAt.Microseconds < 0)
                throw new InvalidDataException($"Saved pending event {ev.Id} has negative deadline.");
            if (ev.Interval.Microseconds < 0)
                throw new InvalidDataException($"Saved pending event {ev.Id} has negative interval.");
            if ((uint)ev.BacklogPolicy > (uint)SimulationEventBacklogPolicy.RescheduleFromNow)
                throw new InvalidDataException($"Saved pending event {ev.Id} has unsupported backlog policy {ev.BacklogPolicy}.");
            if (seen is not null && !seen.Add(ev.Id.Value))
                throw new InvalidDataException($"Duplicate saved pending event ID {ev.Id}.");
            if (ev.Id.Value > maxId)
                maxId = ev.Id.Value;
        }

        if (snapshot.NextEventId <= maxId)
            throw new InvalidDataException($"Saved scheduler NextEventId ({snapshot.NextEventId}) must exceed max pending event ID ({maxId}).");
    }

    private static void ValidateSafeRegionFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Contains('/') ||
            fileName.Contains('\\') ||
            fileName.Contains("..", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Invalid region file name '{fileName}' in manifest.");
        }
    }

    private static bool IsRecoverableLoadException(Exception ex) =>
        ex is InvalidDataException or EndOfStreamException or IOException or ArgumentException;

    private static Task DefaultAtomicWriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) =>
        AtomicFile.ReplaceAsync(
            path,
            (stream, ct) => stream.WriteAsync(bytes, ct).AsTask(),
            cancellationToken: cancellationToken);

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var crc = i;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1u) != 0u ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            table[i] = crc;
        }

        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        var table = Crc32Table;
        for (var i = 0; i < data.Length; i++)
            crc = table[(crc ^ data[i]) & 0xFFu] ^ (crc >> 8);
        return ~crc;
    }

    private readonly record struct RegionFileEntry(TRegionKey Region, string FileName, ulong Generation);

    private sealed record DecodedManifest(
        ulong CommitGeneration,
        SimulationTimelineSnapshot Timeline,
        SimulationEventSchedulerSnapshot<TEventPayload> Events,
        ulong NextSequentialId,
        PersistentEntityId[] PermanentlyRemovedIds,
        RegionFileEntry[] Regions);

    private sealed record DecodedRegion(
        TRegionKey Region,
        PersistedEntityRecord<TRegionKey, TEntityPayload>[] Entities,
        PersistentEntityId[] RemovedOriginIds,
        PersistentEntityId[] TransferredOutOriginIds);

    private sealed record LoadedCommit(
        DecodedManifest Manifest,
        DecodedRegion[] Regions,
        int TotalEntityCount);
}
