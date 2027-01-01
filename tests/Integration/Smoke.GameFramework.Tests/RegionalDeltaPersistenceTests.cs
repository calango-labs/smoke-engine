using Smoke.Core;
using Smoke.Persistence;
using Smoke.World;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed class RegionalDeltaPersistenceTests
{
    private readonly record struct SyntheticEntityPayload(int Health, int Tag, float Charge);
    private readonly record struct SyntheticEventPayload(int Kind, PersistentEntityId TargetId, int Magnitude);
    private readonly record struct SyntheticChunkKey(int X, int Z);

    private static readonly IBinaryCodec<SyntheticEntityPayload> EntityPayloadCodec = BinaryCodec.Create(
        static (writer, value) =>
        {
            writer.Write(value.Health);
            writer.Write(value.Tag);
            writer.Write(value.Charge);
        },
        static reader => new SyntheticEntityPayload(
            reader.ReadInt32(),
            reader.ReadInt32(),
            reader.ReadSingle()));

    private static readonly IBinaryCodec<SyntheticEventPayload> EventPayloadCodec = BinaryCodec.Create(
        static (writer, value) =>
        {
            writer.Write(value.Kind);
            writer.Write(value.TargetId.Value);
            writer.Write(value.Magnitude);
        },
        static reader => new SyntheticEventPayload(
            reader.ReadInt32(),
            new PersistentEntityId(reader.ReadUInt64()),
            reader.ReadInt32()));

    private static readonly IBinaryCodec<SyntheticChunkKey> ChunkKeyCodec = BinaryCodec.Create(
        static (writer, value) =>
        {
            writer.Write(value.X);
            writer.Write(value.Z);
        },
        static reader => new SyntheticChunkKey(reader.ReadInt32(), reader.ReadInt32()));

    [Fact]
    public async Task ConsecutiveSavesWriteOnlyDirtyRegionsAndLeaveUntouchedRegionsUnmodified()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var writtenPaths = new List<string>();
            var store = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                dir,
                BinaryCodec.String,
                EntityPayloadCodec,
                EventPayloadCodec,
                StringComparer.Ordinal,
                atomicWriteAsync: (path, bytes, token) =>
                {
                    writtenPaths.Add(path);
                    return AtomicFile.ReplaceAsync(
                        path,
                        (stream, t) => stream.WriteAsync(bytes, t).AsTask(),
                        cancellationToken: token);
                });

            var registry = new PersistentEntityRegistry<string>(capacity: 32, StringComparer.Ordinal);
            var timeline = new SimulationTimeline();
            var scheduler = new SimulationEventScheduler<SyntheticEventPayload>();
            var tracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
            var payloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

            var authoredCrateA = PersistentEntityId.FromStableKey("region-a/crate-01");
            var actorA = registry.AllocateId();
            var actorB = registry.AllocateId();
            var actorC = registry.AllocateId();
            var unloadedRemovedOrigin = PersistentEntityId.FromStableKey("region-a/barrier-09");

            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(authoredCrateA, "region-a", out var oldHandleCrate));
            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(actorA, "region-a", out var oldHandleA));
            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(actorB, "region-b", out _));
            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(actorC, "region-c", out _));

            payloads[authoredCrateA] = new SyntheticEntityPayload(50, 1, 0.25f);
            payloads[actorA] = new SyntheticEntityPayload(100, 2, 1.0f);
            payloads[actorB] = new SyntheticEntityPayload(80, 3, 0.5f);
            payloads[actorC] = new SyntheticEntityPayload(120, 4, 0.75f);

            tracker.MarkRegionDirty("region-a");
            tracker.MarkRegionDirty("region-b");
            tracker.MarkRegionDirty("region-c");

            // Save 1: all three regions written.
            var snap1 = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);
            Directory.CreateDirectory(store.RegionsDirectoryPath);
            var unrelated = Path.Combine(store.RegionsDirectoryPath, "unrelated.smkr");
            await File.WriteAllTextAsync(unrelated, "preserve", ct);
            var commit1 = await store.CommitAsync(snap1, ct);
            Assert.Equal("preserve", await File.ReadAllTextAsync(unrelated, ct));
            tracker.AcknowledgeCommitted(snap1);

            Assert.Equal(1UL, commit1.CommitGeneration);
            Assert.Equal(3, commit1.WrittenRegions.Count);
            Assert.Empty(commit1.PreservedRegions);
            Assert.False(tracker.HasPendingChanges);

            var regionBPathBefore = store.TryGetCommittedRegionFilePath("region-b");
            var regionCPathBefore = store.TryGetCommittedRegionFilePath("region-c");
            Assert.NotNull(regionBPathBefore);
            Assert.NotNull(regionCPathBefore);
            var regionBWriteTimeBefore = File.GetLastWriteTimeUtc(regionBPathBefore!);
            var regionCWriteTimeBefore = File.GetLastWriteTimeUtc(regionCPathBefore!);

            // Mutate ONLY region-a: update actorA, permanently remove authoredCrateA and an unloaded origin object.
            writtenPaths.Clear();
            payloads[actorA] = new SyntheticEntityPayload(65, 2, 0.4f);
            Assert.True(registry.RemovePermanently(authoredCrateA));
            payloads.Remove(authoredCrateA);
            tracker.RecordPermanentRemoval(authoredCrateA, originRegion: "region-a", currentRegion: "region-a");

            Assert.True(registry.RemovePermanently(unloadedRemovedOrigin));
            tracker.RecordOriginObjectRemoval(unloadedRemovedOrigin, originRegion: "region-a");

            // Advance sequential ID cursor via an allocation + permanent removal.
            var ephemeralId = registry.AllocateId();
            Assert.True(registry.RemovePermanently(ephemeralId));
            tracker.MarkGlobalDirty();
            var expectedNextSequentialId = registry.NextSequentialId;

            // Save 2: ONLY region-a is written; region-b and region-c are preserved untouched.
            var snap2 = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);
            var commit2 = await store.CommitAsync(snap2, ct);
            tracker.AcknowledgeCommitted(snap2);

            Assert.Equal(2UL, commit2.CommitGeneration);
            Assert.Single(commit2.WrittenRegions);
            Assert.Equal("region-a", commit2.WrittenRegions[0]);
            Assert.Equal(2, commit2.PreservedRegions.Count);
            Assert.Contains("region-b", commit2.PreservedRegions);
            Assert.Contains("region-c", commit2.PreservedRegions);

            // Verify only 1 region file was written during Save 2 (plus backup manifest + manifest).
            var regionWritesOnSave2 = writtenPaths.Where(p => p.EndsWith(".smkr", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Single(regionWritesOnSave2);
            Assert.Equal(regionBPathBefore, store.TryGetCommittedRegionFilePath("region-b"));
            Assert.Equal(regionCPathBefore, store.TryGetCommittedRegionFilePath("region-c"));
            Assert.Equal(regionBWriteTimeBefore, File.GetLastWriteTimeUtc(regionBPathBefore!));
            Assert.Equal(regionCWriteTimeBefore, File.GetLastWriteTimeUtc(regionCPathBefore!));

            // Reload into a brand-new store & simulation state.
            var reloadedStore = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                dir, BinaryCodec.String, EntityPayloadCodec, EventPayloadCodec, StringComparer.Ordinal);
            var restoredRegistry = new PersistentEntityRegistry<string>(capacity: 32, StringComparer.Ordinal);
            var restoredTimeline = new SimulationTimeline();
            var restoredScheduler = new SimulationEventScheduler<SyntheticEventPayload>();
            var restoredTracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
            var restoredPayloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

            var loadResult = reloadedStore.LoadInto(
                restoredRegistry,
                restoredTimeline,
                restoredScheduler,
                restoredTracker,
                (id, payload) => restoredPayloads[id] = payload);

            Assert.Equal(2UL, loadResult.CommitGeneration);
            Assert.False(loadResult.RecoveredFromBackup);
            Assert.Equal(3, loadResult.LoadedRegionCount);
            Assert.Equal(3, loadResult.LoadedEntityCount);
            Assert.Equal(3, loadResult.LoadedTombstoneCount);
            Assert.Equal(expectedNextSequentialId, restoredRegistry.NextSequentialId);
            Assert.Equal(expectedNextSequentialId, restoredRegistry.AllocateId().Value);

            // Permanent removals and origin suppression survived.
            Assert.Equal(EntityResolutionStatus.PermanentlyRemoved, restoredRegistry.Resolve(authoredCrateA));
            Assert.Equal(EntityResolutionStatus.PermanentlyRemoved, restoredRegistry.Resolve(unloadedRemovedOrigin));
            Assert.True(restoredTracker.IsOriginEntityRemoved("region-a", authoredCrateA));
            Assert.True(restoredTracker.IsOriginEntityRemoved("region-a", unloadedRemovedOrigin));
            Assert.True(restoredTracker.IsOriginEntitySuppressed("region-a", authoredCrateA));

            // Live entities and payloads survived without serializing SlotHandle.
            Assert.Equal(EntityResolutionStatus.Alive, restoredRegistry.Resolve(actorA, out var restoredRecordA));
            Assert.Equal("region-a", restoredRecordA.OriginRegion);
            Assert.Equal("region-a", restoredRecordA.CurrentRegion);
            Assert.Equal(0u, restoredRecordA.TransferCount);
            Assert.Equal(new SyntheticEntityPayload(65, 2, 0.4f), restoredPayloads[actorA]);
            Assert.Equal(new SyntheticEntityPayload(80, 3, 0.5f), restoredPayloads[actorB]);
            Assert.Equal(new SyntheticEntityPayload(120, 4, 0.75f), restoredPayloads[actorC]);
            Assert.False(restoredTracker.HasPendingChanges);
            Assert.True(oldHandleCrate.IsValid && oldHandleA.IsValid);
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    [Fact]
    public async Task MigrationAToBPublishesAtomicallyWithoutOriginDuplicateEvenUnderWriteFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var failOnSecondRegionWrite = false;
            var failOnManifestWrite = false;
            var regionWriteCounter = 0;

            var store = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                dir,
                BinaryCodec.String,
                EntityPayloadCodec,
                EventPayloadCodec,
                StringComparer.Ordinal,
                atomicWriteAsync: (path, bytes, token) =>
                {
                    if (path.EndsWith(".smkr", StringComparison.OrdinalIgnoreCase))
                    {
                        regionWriteCounter++;
                        if (failOnSecondRegionWrite && regionWriteCounter == 2)
                            throw new IOException("Simulated interrupted write during second region blob.");
                    }

                    if (failOnManifestWrite && path.EndsWith("manifest.smkm", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Simulated interrupted write during manifest publish.");

                    return AtomicFile.ReplaceAsync(
                        path,
                        (stream, t) => stream.WriteAsync(bytes, t).AsTask(),
                        cancellationToken: token);
                });

            var registry = new PersistentEntityRegistry<string>(capacity: 16, StringComparer.Ordinal);
            var timeline = new SimulationTimeline();
            var scheduler = new SimulationEventScheduler<SyntheticEventPayload>();
            var tracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
            var payloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

            var moverId = PersistentEntityId.FromStableKey("region-a/courier-01");
            var anchorBId = PersistentEntityId.FromStableKey("region-b/pillar-01");

            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(moverId, "region-a", out _));
            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(anchorBId, "region-b", out _));
            payloads[moverId] = new SyntheticEntityPayload(90, 11, 2.5f);
            payloads[anchorBId] = new SyntheticEntityPayload(500, 22, 0.0f);
            tracker.MarkRegionDirty("region-a");
            tracker.MarkRegionDirty("region-b");

            // Commit 1: mover in region-a, anchor in region-b.
            var snap1 = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);
            await store.CommitAsync(snap1, ct);
            tracker.AcknowledgeCommitted(snap1);

            // Transfer mover from region-a -> region-b.
            Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(moverId, "region-b"));
            tracker.RecordTransfer(moverId, originRegion: "region-a", fromRegion: "region-a", toRegion: "region-b");
            var snapTransfer = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);

            // Failure mode 1: crash after writing first dirty region, before writing second dirty region.
            regionWriteCounter = 0;
            failOnSecondRegionWrite = true;
            await Assert.ThrowsAsync<IOException>(() => store.CommitAsync(snapTransfer, ct));
            failOnSecondRegionWrite = false;
            AssertStillConsistentInRegionA(dir, moverId, anchorBId);

            // Failure mode 2: both dirty regions written, crash during manifest publish.
            regionWriteCounter = 0;
            failOnManifestWrite = true;
            await Assert.ThrowsAsync<IOException>(() => store.CommitAsync(snapTransfer, ct));
            failOnManifestWrite = false;
            AssertStillConsistentInRegionA(dir, moverId, anchorBId);

            // Retry commit cleanly: A -> B transfer publishes atomically.
            regionWriteCounter = 0;
            var commit2 = await store.CommitAsync(snapTransfer, ct);
            tracker.AcknowledgeCommitted(snapTransfer);
            Assert.Equal(2UL, commit2.CommitGeneration);

            // Verify restored state: mover is ONLY in region-b, never duplicated in region-a.
            var restoredStore = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                dir, BinaryCodec.String, EntityPayloadCodec, EventPayloadCodec, StringComparer.Ordinal);
            var restoredRegistry = new PersistentEntityRegistry<string>(capacity: 16, StringComparer.Ordinal);
            var restoredTimeline = new SimulationTimeline();
            var restoredScheduler = new SimulationEventScheduler<SyntheticEventPayload>();
            var restoredTracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
            var restoredPayloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

            var loadResult = restoredStore.LoadInto(
                restoredRegistry,
                restoredTimeline,
                restoredScheduler,
                restoredTracker,
                (id, p) => restoredPayloads[id] = p);

            Assert.Equal(2UL, loadResult.CommitGeneration);
            Assert.False(loadResult.RecoveredFromBackup);
            Assert.Equal(0, restoredRegistry.GetRegionEntityCount("region-a"));
            Assert.Equal(2, restoredRegistry.GetRegionEntityCount("region-b"));

            Assert.Equal(EntityResolutionStatus.Alive, restoredRegistry.Resolve(moverId, out var movedRecord));
            Assert.Equal("region-a", movedRecord.OriginRegion);
            Assert.Equal("region-b", movedRecord.CurrentRegion);
            Assert.Equal(1u, movedRecord.TransferCount);
            Assert.Equal(new SyntheticEntityPayload(90, 11, 2.5f), restoredPayloads[moverId]);

            // Origin region explicitly records the departure and rejects duplicate spawn.
            Assert.True(restoredTracker.IsOriginEntityTransferredOut("region-a", moverId));
            Assert.True(restoredTracker.IsOriginEntitySuppressed("region-a", moverId));
            Assert.Equal(
                EntityRegistrationStatus.DuplicateInOtherRegion,
                restoredRegistry.TryRegister(moverId, "region-a", out _));
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    [Fact]
    public async Task TruncatedManifestOrRegionRecoversFromBackupAndRejectsUnrecoverableWithoutMutatingLiveState()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var store = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                dir, BinaryCodec.String, EntityPayloadCodec, EventPayloadCodec, StringComparer.Ordinal);

            var registry = new PersistentEntityRegistry<string>(capacity: 16, StringComparer.Ordinal);
            var timeline = new SimulationTimeline();
            var scheduler = new SimulationEventScheduler<SyntheticEventPayload>();
            var tracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
            var payloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

            var id = registry.AllocateId();
            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, "region-a", out _));
            payloads[id] = new SyntheticEntityPayload(100, 1, 1.0f);
            tracker.MarkRegionDirty("region-a");

            // Commit 1 (becomes backup after Commit 2).
            var snap1 = tracker.CaptureSnapshot(registry, timeline, scheduler, key => payloads[key]);
            await store.CommitAsync(snap1, ct);
            tracker.AcknowledgeCommitted(snap1);

            // Commit 2 (mutates region-a).
            timeline.Advance(SimulationTime.FromSeconds(5));
            payloads[id] = new SyntheticEntityPayload(42, 1, 0.2f);
            tracker.MarkRegionDirty("region-a");
            var snap2 = tracker.CaptureSnapshot(registry, timeline, scheduler, key => payloads[key]);
            await store.CommitAsync(snap2, ct);
            tracker.AcknowledgeCommitted(snap2);

            var intactManifestBytes = await File.ReadAllBytesAsync(store.ManifestPath, ct);
            var gen2RegionPath = store.TryGetCommittedRegionFilePath("region-a")!;
            var intactRegionBytes = await File.ReadAllBytesAsync(gen2RegionPath, ct);

            // Case 1: Truncated primary manifest -> recovers cleanly from manifest.smkm.bak (gen 1).
            await File.WriteAllBytesAsync(store.ManifestPath, intactManifestBytes[..(intactManifestBytes.Length / 2)], ct);
            {
                var loader = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                    dir, BinaryCodec.String, EntityPayloadCodec, EventPayloadCodec, StringComparer.Ordinal);
                var rReg = new PersistentEntityRegistry<string>(16, StringComparer.Ordinal);
                var rTime = new SimulationTimeline();
                var rSched = new SimulationEventScheduler<SyntheticEventPayload>();
                var rPayloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

                var loadResult = loader.LoadInto(rReg, rTime, rSched, tracker: null, (k, v) => rPayloads[k] = v);
                Assert.True(loadResult.RecoveredFromBackup);
                Assert.Equal(1UL, loadResult.CommitGeneration);
                Assert.Equal(100, rPayloads[id].Health);
                Assert.Equal(SimulationTime.Zero, rTime.CurrentTime);
            }

            // Case 2: Valid primary manifest, but truncated gen-2 region file -> recovers cleanly from backup (gen 1).
            await File.WriteAllBytesAsync(store.ManifestPath, intactManifestBytes, ct);
            await File.WriteAllBytesAsync(gen2RegionPath, intactRegionBytes[..(intactRegionBytes.Length / 2)], ct);
            {
                var loader = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                    dir, BinaryCodec.String, EntityPayloadCodec, EventPayloadCodec, StringComparer.Ordinal);
                var rReg = new PersistentEntityRegistry<string>(16, StringComparer.Ordinal);
                var rTime = new SimulationTimeline();
                var rSched = new SimulationEventScheduler<SyntheticEventPayload>();
                var rPayloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

                var loadResult = loader.LoadInto(rReg, rTime, rSched, tracker: null, (k, v) => rPayloads[k] = v);
                Assert.True(loadResult.RecoveredFromBackup);
                Assert.Equal(1UL, loadResult.CommitGeneration);
                Assert.Equal(100, rPayloads[id].Health);
            }

            // Case 3: Both primary and backup truncated -> throws InvalidDataException without mutating live state.
            await File.WriteAllBytesAsync(store.ManifestPath, intactManifestBytes[..8], ct);
            await File.WriteAllBytesAsync(store.BackupManifestPath, intactManifestBytes[..8], ct);
            {
                var loader = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                    dir, BinaryCodec.String, EntityPayloadCodec, EventPayloadCodec, StringComparer.Ordinal);
                var liveReg = new PersistentEntityRegistry<string>(16, StringComparer.Ordinal);
                var sentinelId = liveReg.AllocateId();
                Assert.Equal(EntityRegistrationStatus.Registered, liveReg.TryRegister(sentinelId, "sentinel", out _));
                var liveTime = new SimulationTimeline(SimulationTime.FromSeconds(77));
                var liveSched = new SimulationEventScheduler<SyntheticEventPayload>();
                var sentinelEventId = liveSched.ScheduleOnce(SimulationTime.FromSeconds(99), new SyntheticEventPayload(9, sentinelId, 3));
                var livePayloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>
                {
                    [sentinelId] = new SyntheticEntityPayload(777, 7, 7.0f)
                };

                Assert.Throws<InvalidDataException>(() =>
                    loader.LoadInto(liveReg, liveTime, liveSched, tracker: null, (k, v) => livePayloads[k] = v));

                // Live state must remain completely untouched.
                Assert.Equal(EntityResolutionStatus.Alive, liveReg.Resolve(sentinelId));
                Assert.Equal(SimulationTime.FromSeconds(77), liveTime.CurrentTime);
                Assert.True(liveSched.Contains(sentinelEventId));
                Assert.Equal(777, livePayloads[sentinelId].Health);
            }
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    [Fact]
    public async Task EarlierCaptureCommitDoesNotClearLaterMutationMadeDuringCapture()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowWriteFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gateFirstCommit = true;

            var store = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                dir,
                BinaryCodec.String,
                EntityPayloadCodec,
                EventPayloadCodec,
                StringComparer.Ordinal,
                atomicWriteAsync: async (path, bytes, token) =>
                {
                    if (gateFirstCommit && path.EndsWith("manifest.smkm", StringComparison.OrdinalIgnoreCase))
                    {
                        writeStarted.TrySetResult();
                        await allowWriteFinish.Task.WaitAsync(token);
                    }

                    await AtomicFile.ReplaceAsync(
                        path,
                        (stream, t) => stream.WriteAsync(bytes, t).AsTask(),
                        cancellationToken: token);
                });

            var registry = new PersistentEntityRegistry<string>(capacity: 16, StringComparer.Ordinal);
            var timeline = new SimulationTimeline();
            var scheduler = new SimulationEventScheduler<SyntheticEventPayload>();
            var tracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
            var payloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

            var entityA = registry.AllocateId();
            var entityToRemoveDuringCapture = PersistentEntityId.FromStableKey("region-a/destructible-01");
            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(entityA, "region-a", out _));
            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(entityToRemoveDuringCapture, "region-a", out _));
            payloads[entityA] = new SyntheticEntityPayload(100, 1, 1.0f);
            payloads[entityToRemoveDuringCapture] = new SyntheticEntityPayload(10, 2, 0.0f);
            tracker.MarkRegionDirty("region-a");

            // Capture snap1 (health = 100) and start committing asynchronously.
            var snap1 = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);
            var commit1Task = store.CommitAsync(snap1, ct);
            await writeStarted.Task.WaitAsync(ct);

            // While snap1 is still writing, mutate region-a again (health = 35) and remove destructible-01.
            payloads[entityA] = new SyntheticEntityPayload(35, 1, 0.1f);
            Assert.True(registry.RemovePermanently(entityToRemoveDuringCapture));
            payloads.Remove(entityToRemoveDuringCapture);
            tracker.RecordPermanentRemoval(entityToRemoveDuringCapture, originRegion: "region-a", currentRegion: "region-a");

            // Allow snap1 to finish and acknowledge snap1.
            allowWriteFinish.SetResult();
            await commit1Task;
            tracker.AcknowledgeCommitted(snap1);

            // Earlier capture MUST NOT clear the later mutation!
            Assert.True(tracker.IsRegionDirty("region-a"));
            Assert.True(tracker.IsGlobalDirty);
            Assert.True(tracker.HasPendingChanges);

            // Commit snap2 and verify the later mutation is persisted and then cleared.
            gateFirstCommit = false;
            var snap2 = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);
            Assert.Single(snap2.DirtyRegions);
            Assert.Equal("region-a", snap2.DirtyRegions[0].Region);

            await store.CommitAsync(snap2, ct);
            tracker.AcknowledgeCommitted(snap2);
            Assert.False(tracker.IsRegionDirty("region-a"));
            Assert.False(tracker.HasPendingChanges);

            // Reload and confirm later mutation survived.
            var loader = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                dir, BinaryCodec.String, EntityPayloadCodec, EventPayloadCodec, StringComparer.Ordinal);
            var restoredReg = new PersistentEntityRegistry<string>(16, StringComparer.Ordinal);
            var restoredTime = new SimulationTimeline();
            var restoredSched = new SimulationEventScheduler<SyntheticEventPayload>();
            var restoredPayloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

            loader.LoadInto(restoredReg, restoredTime, restoredSched, tracker: null, (k, v) => restoredPayloads[k] = v);

            Assert.Equal(35, restoredPayloads[entityA].Health);
            Assert.Equal(EntityResolutionStatus.PermanentlyRemoved, restoredReg.Resolve(entityToRemoveDuringCapture));
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    [Fact]
    public async Task RestoredTimelineAndSchedulerMatchContinuousExecutionAcrossFractionalAdvancesWithoutEventDuplication()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var store = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                dir, BinaryCodec.String, EntityPayloadCodec, EventPayloadCodec, StringComparer.Ordinal);

            // Set up two identical worlds: continuous vs saved+restored, with 3 regions.
            var contTimeline = new SimulationTimeline();
            var contScheduler = new SimulationEventScheduler<SyntheticEventPayload>();

            var saveRegistry = new PersistentEntityRegistry<string>(16, StringComparer.Ordinal);
            var saveTimeline = new SimulationTimeline();
            var saveScheduler = new SimulationEventScheduler<SyntheticEventPayload>();
            var saveTracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
            var savePayloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

            var e1 = saveRegistry.AllocateId();
            var e2 = saveRegistry.AllocateId();
            var e3 = saveRegistry.AllocateId();
            Assert.Equal(EntityRegistrationStatus.Registered, saveRegistry.TryRegister(e1, "region-a", out _));
            Assert.Equal(EntityRegistrationStatus.Registered, saveRegistry.TryRegister(e2, "region-b", out _));
            Assert.Equal(EntityRegistrationStatus.Registered, saveRegistry.TryRegister(e3, "region-c", out _));
            savePayloads[e1] = new SyntheticEntityPayload(10, 1, 0f);
            savePayloads[e2] = new SyntheticEntityPayload(20, 2, 0f);
            savePayloads[e3] = new SyntheticEntityPayload(30, 3, 0f);
            saveTracker.MarkRegionDirty("region-a");
            saveTracker.MarkRegionDirty("region-b");
            saveTracker.MarkRegionDirty("region-c");

            static void ScheduleTestEvents(SimulationEventScheduler<SyntheticEventPayload> sched, PersistentEntityId target)
            {
                sched.ScheduleOnce(SimulationTime.FromMicroseconds(5), new SyntheticEventPayload(1, target, 10));
                sched.ScheduleRecurring(SimulationTime.FromMicroseconds(10), SimulationTime.FromMicroseconds(10), new SyntheticEventPayload(2, target, 20), SimulationEventBacklogPolicy.FireAll);
                sched.ScheduleRecurring(SimulationTime.FromMicroseconds(7), SimulationTime.FromMicroseconds(7), new SyntheticEventPayload(3, target, 30), SimulationEventBacklogPolicy.Coalesce);
                sched.ScheduleRecurring(SimulationTime.FromMicroseconds(8), SimulationTime.FromMicroseconds(8), new SyntheticEventPayload(4, target, 40), SimulationEventBacklogPolicy.SkipToLatest);
                var cancelled = sched.ScheduleOnce(SimulationTime.FromMicroseconds(15), new SyntheticEventPayload(99, target, 99));
                sched.ScheduleRecurring(SimulationTime.FromMicroseconds(12), SimulationTime.FromMicroseconds(12), new SyntheticEventPayload(5, target, 50), SimulationEventBacklogPolicy.RescheduleFromNow);
                Assert.True(sched.Cancel(cancelled));
            }

            ScheduleTestEvents(contScheduler, e1);
            ScheduleTestEvents(saveScheduler, e1);

            // First 0.6 microsecond advance on both timelines.
            var contDelta1 = contTimeline.AdvanceSeconds(0.0000006);
            var saveDelta1 = saveTimeline.AdvanceSeconds(0.0000006);
            Assert.Equal(SimulationTime.Zero, contDelta1);
            Assert.Equal(contDelta1, saveDelta1);

            // Save right between the two 0.6 microsecond advances, while paused = false.
            var snap1 = saveTracker.CaptureSnapshot(saveRegistry, saveTimeline, saveScheduler, id => savePayloads[id]);
            await store.CommitAsync(snap1, ct);
            saveTracker.AcknowledgeCommitted(snap1);

            // Restore into fresh instances.
            var restoredRegistry = new PersistentEntityRegistry<string>(16, StringComparer.Ordinal);
            var restoredTimeline = new SimulationTimeline();
            var restoredScheduler = new SimulationEventScheduler<SyntheticEventPayload>();
            var restoredTracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
            var restoredPayloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

            var load1 = store.LoadInto(
                restoredRegistry,
                restoredTimeline,
                restoredScheduler,
                restoredTracker,
                (k, v) => restoredPayloads[k] = v);

            // Global events must NOT be duplicated across the 3 regions.
            Assert.Equal(3, load1.LoadedRegionCount);
            Assert.Equal(5, load1.LoadedEventCount);
            Assert.Equal(contScheduler.PendingCount, restoredScheduler.PendingCount);
            Assert.Equal(contScheduler.NextEventId, restoredScheduler.NextEventId);
            Assert.Equal(contTimeline.CaptureSnapshot(), restoredTimeline.CaptureSnapshot());

            // Second 0.6 microsecond advance after restore: 0.6 + 0.6 = 1.2 us -> +1 us and 0.2 us remainder!
            var contDelta2 = contTimeline.AdvanceSeconds(0.0000006);
            var restoredDelta2 = restoredTimeline.AdvanceSeconds(0.0000006);
            Assert.Equal(SimulationTime.FromMicroseconds(1), contDelta2);
            Assert.Equal(contDelta2, restoredDelta2);
            Assert.Equal(contTimeline.CaptureSnapshot(), restoredTimeline.CaptureSnapshot());

            // Verify paused state also round-trips cleanly.
            contTimeline.Pause();
            restoredTimeline.Pause();
            var snapPaused = restoredTracker.CaptureSnapshot(restoredRegistry, restoredTimeline, restoredScheduler, id => restoredPayloads[id]);
            await store.CommitAsync(snapPaused, ct);
            restoredTracker.AcknowledgeCommitted(snapPaused);

            var restoredPausedTimeline = new SimulationTimeline();
            var restoredPausedScheduler = new SimulationEventScheduler<SyntheticEventPayload>();
            var restoredPausedRegistry = new PersistentEntityRegistry<string>(16, StringComparer.Ordinal);
            store.LoadInto(restoredPausedRegistry, restoredPausedTimeline, restoredPausedScheduler, tracker: null, (_, _) => { });

            Assert.True(restoredPausedTimeline.IsPaused);
            Assert.Equal(SimulationTime.Zero, restoredPausedTimeline.Advance(SimulationTime.FromMicroseconds(50)));
            Assert.Equal(contTimeline.CaptureSnapshot(), restoredPausedTimeline.CaptureSnapshot());

            // Resume both and run identical continuation with exact steps, fast-forward, and new event scheduling.
            contTimeline.Resume();
            restoredPausedTimeline.Resume();

            var contFired = new List<SimulationEvent<SyntheticEventPayload>>();
            var restoredFired = new List<SimulationEvent<SyntheticEventPayload>>();

            long[] steps = [4, 2, 18, 15, 30];
            for (var i = 0; i < steps.Length; i++)
            {
                contTimeline.Advance(SimulationTime.FromMicroseconds(steps[i]));
                restoredPausedTimeline.Advance(SimulationTime.FromMicroseconds(steps[i]));

                contScheduler.ProcessDue(contTimeline.CurrentTime, contFired.Add);
                restoredPausedScheduler.ProcessDue(restoredPausedTimeline.CurrentTime, restoredFired.Add);
            }

            // Schedule a new event on both and verify identical NextEventId and issued ID.
            var contNewId = contScheduler.ScheduleOnce(contTimeline.CurrentTime + SimulationTime.FromMicroseconds(5), new SyntheticEventPayload(7, e2, 70));
            var restoredNewId = restoredPausedScheduler.ScheduleOnce(restoredPausedTimeline.CurrentTime + SimulationTime.FromMicroseconds(5), new SyntheticEventPayload(7, e2, 70));
            Assert.Equal(contNewId, restoredNewId);
            Assert.Equal(contScheduler.NextEventId, restoredPausedScheduler.NextEventId);

            contTimeline.FastForward(SimulationTime.FromMicroseconds(10));
            restoredPausedTimeline.FastForward(SimulationTime.FromMicroseconds(10));
            contScheduler.ProcessDue(contTimeline.CurrentTime, contFired.Add);
            restoredPausedScheduler.ProcessDue(restoredPausedTimeline.CurrentTime, restoredFired.Add);

            Assert.Equal(contTimeline.CaptureSnapshot(), restoredPausedTimeline.CaptureSnapshot());
            Assert.Equal(contFired, restoredFired);
            Assert.Equal(contScheduler.PendingCount, restoredPausedScheduler.PendingCount);
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    [Fact]
    public async Task SaveSessionDrainsQueuedRegionalDeltaCommitsAndWorksWithValueTypeRegionKeys()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var store = new RegionalDeltaSaveStore<SyntheticChunkKey, int, int>(
                dir, ChunkKeyCodec, BinaryCodec.Int32, BinaryCodec.Int32);

            var registry = new PersistentEntityRegistry<SyntheticChunkKey>(capacity: 16);
            var timeline = new SimulationTimeline();
            var scheduler = new SimulationEventScheduler<int>();
            var tracker = new RegionalDeltaTracker<SyntheticChunkKey>();
            var payloads = new Dictionary<PersistentEntityId, int>();

            var chunkA = new SyntheticChunkKey(0, 0);
            var chunkB = new SyntheticChunkKey(1, -2);
            var entityId = registry.AllocateId();
            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(entityId, chunkA, out _));
            payloads[entityId] = 1234;
            tracker.MarkRegionDirty(chunkA);
            scheduler.ScheduleOnce(SimulationTime.FromSeconds(10), 999);

            await using var session = new SaveSession<RegionalDeltaSnapshot<SyntheticChunkKey, int, int>>(
                store.ManifestPath,
                async (_, snapshot, token) =>
                {
                    await store.CommitAsync(snapshot, token);
                },
                _ =>
                {
                    // Return a reloaded snapshot proxy by loading into fresh state.
                    var loadedReg = new PersistentEntityRegistry<SyntheticChunkKey>(16);
                    var loadedTime = new SimulationTimeline();
                    var loadedSched = new SimulationEventScheduler<int>();
                    var loadedTracker = new RegionalDeltaTracker<SyntheticChunkKey>();
                    var loadedPayloads = new Dictionary<PersistentEntityId, int>();
                    store.LoadInto(loadedReg, loadedTime, loadedSched, loadedTracker, (k, v) => loadedPayloads[k] = v);
                    loadedTracker.MarkRegionDirty(chunkB);
                    return loadedTracker.CaptureSnapshot(loadedReg, loadedTime, loadedSched, id => loadedPayloads[id]);
                });

            var snap1 = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);
            var save1 = session.EnqueueSaveAsync(snap1, sequence: 1, ct);
            await save1;
            tracker.AcknowledgeCommitted(snap1);

            // Transfer chunkA -> chunkB, leaving chunkA with departed marker and chunkB with entity.
            Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(entityId, chunkB));
            tracker.RecordTransfer(entityId, originRegion: chunkA, fromRegion: chunkA, toRegion: chunkB);
            var snap2 = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);
            _ = session.EnqueueSaveAsync(snap2, sequence: 2, ct);

            // TryLoadAsync drains the pending save2 before loading.
            var loaded = await session.TryLoadAsync(ct);
            Assert.NotNull(loaded);
            Assert.Equal(1, loaded!.Events.PendingCount);
            Assert.Equal(999, loaded.Events.PendingEvents[0].Payload);
            Assert.Single(loaded.DirtyRegions);
            Assert.Single(loaded.DirtyRegions[0].Entities);
            Assert.Equal(entityId, loaded.DirtyRegions[0].Entities[0].Id);
            Assert.Equal(chunkA, loaded.DirtyRegions[0].Entities[0].OriginRegion);
            Assert.Equal(chunkB, loaded.DirtyRegions[0].Entities[0].CurrentRegion);
            Assert.Equal(1u, loaded.DirtyRegions[0].Entities[0].TransferCount);
            Assert.Equal(1234, loaded.DirtyRegions[0].Entities[0].Payload);
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    [Fact]
    public async Task EmptyRegionIsRemovedFromManifestAndUnsupportedVersionIsRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var store = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
                dir, BinaryCodec.String, EntityPayloadCodec, EventPayloadCodec, StringComparer.Ordinal, compressWithZstandard: false);

            var registry = new PersistentEntityRegistry<string>(16, StringComparer.Ordinal);
            var timeline = new SimulationTimeline();
            var scheduler = new SimulationEventScheduler<SyntheticEventPayload>();
            var tracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
            var payloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

            var entityId = PersistentEntityId.FromStableKey("region-a/nomad-01");
            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(entityId, "region-a", out _));
            payloads[entityId] = new SyntheticEntityPayload(50, 5, 1.0f);
            tracker.MarkRegionDirty("region-a");

            // Commit 1: nomad in region-a.
            var snap1 = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);
            await store.CommitAsync(snap1, ct);
            tracker.AcknowledgeCommitted(snap1);

            // Commit 2: transfer A -> B.
            Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(entityId, "region-b"));
            tracker.RecordTransfer(entityId, originRegion: "region-a", fromRegion: "region-a", toRegion: "region-b");
            var snap2 = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);
            await store.CommitAsync(snap2, ct);
            tracker.AcknowledgeCommitted(snap2);

            // Commit 3: transfer B -> C (region-b has neither entities nor origin markers -> removed from manifest).
            Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(entityId, "region-c"));
            tracker.RecordTransfer(entityId, originRegion: "region-a", fromRegion: "region-b", toRegion: "region-c");
            var snap3 = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);
            var commit3 = await store.CommitAsync(snap3, ct);
            tracker.AcknowledgeCommitted(snap3);

            Assert.Contains("region-b", commit3.RemovedRegions);
            Assert.Contains("region-c", commit3.WrittenRegions);
            Assert.Contains("region-a", commit3.PreservedRegions);

            // Reload and confirm nomad is in region-c with TransferCount = 2 and OriginRegion = region-a.
            var rReg = new PersistentEntityRegistry<string>(16, StringComparer.Ordinal);
            var rTime = new SimulationTimeline();
            var rSched = new SimulationEventScheduler<SyntheticEventPayload>();
            var rTracker = new RegionalDeltaTracker<string>(StringComparer.Ordinal);
            var rPayloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();
            var load = store.LoadInto(rReg, rTime, rSched, rTracker, (k, v) => rPayloads[k] = v);

            Assert.Equal(2, load.LoadedRegionCount); // region-a (departure marker) + region-c (live entity)
            Assert.Equal(EntityResolutionStatus.Alive, rReg.Resolve(entityId, out var rec));
            Assert.Equal("region-a", rec.OriginRegion);
            Assert.Equal("region-c", rec.CurrentRegion);
            Assert.Equal(2u, rec.TransferCount);
            Assert.True(rTracker.IsOriginEntityTransferredOut("region-a", entityId));

            // Tamper with manifest version (set version = 99) and delete backup -> must reject with InvalidDataException.
            var manifestBytes = await File.ReadAllBytesAsync(store.ManifestPath, ct);
            BitConverter.TryWriteBytes(manifestBytes.AsSpan(4, 4), 99u);
            await File.WriteAllBytesAsync(store.ManifestPath, manifestBytes, ct);
            if (File.Exists(store.BackupManifestPath))
                File.Delete(store.BackupManifestPath);

            var freshReg = new PersistentEntityRegistry<string>(16, StringComparer.Ordinal);
            Assert.Throws<InvalidDataException>(() =>
                store.LoadInto(freshReg, new SimulationTimeline(), new SimulationEventScheduler<SyntheticEventPayload>(), null, (_, _) => { }));
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    private static void AssertStillConsistentInRegionA(string dir, PersistentEntityId moverId, PersistentEntityId anchorBId)
    {
        var loader = new RegionalDeltaSaveStore<string, SyntheticEntityPayload, SyntheticEventPayload>(
            dir, BinaryCodec.String, EntityPayloadCodec, EventPayloadCodec, StringComparer.Ordinal);
        var reg = new PersistentEntityRegistry<string>(16, StringComparer.Ordinal);
        var time = new SimulationTimeline();
        var sched = new SimulationEventScheduler<SyntheticEventPayload>();
        var payloads = new Dictionary<PersistentEntityId, SyntheticEntityPayload>();

        var result = loader.LoadInto(reg, time, sched, tracker: null, (k, v) => payloads[k] = v);
        Assert.Equal(1UL, result.CommitGeneration);
        Assert.Equal(1, reg.GetRegionEntityCount("region-a"));
        Assert.Equal(1, reg.GetRegionEntityCount("region-b"));
        Assert.Equal(EntityResolutionStatus.Alive, reg.Resolve(moverId, out var mover));
        Assert.Equal("region-a", mover.OriginRegion);
        Assert.Equal("region-a", mover.CurrentRegion);
        Assert.Equal(0u, mover.TransferCount);
        Assert.Equal(EntityResolutionStatus.Alive, reg.Resolve(anchorBId, out var anchor));
        Assert.Equal("region-b", anchor.CurrentRegion);
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"smoke-regional-delta-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
}
