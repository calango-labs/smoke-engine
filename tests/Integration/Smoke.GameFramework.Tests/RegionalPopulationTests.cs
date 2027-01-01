using System.Diagnostics;
using System.Numerics;
using Smoke.Core;
using Smoke.Persistence;
using Smoke.World;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed class RegionalPopulationTests
{
    private readonly record struct PopulationMemberPayload(int GroupTag, bool IsAggregateCarrier, int AggregateHeadcount);

    private static readonly IBinaryCodec<PopulationMemberPayload> MemberCodec = BinaryCodec.Create(
        static (writer, value) =>
        {
            writer.Write(value.GroupTag);
            writer.Write(value.IsAggregateCarrier);
            writer.Write(value.AggregateHeadcount);
        },
        static reader => new PopulationMemberPayload(reader.ReadInt32(), reader.ReadBoolean(), reader.ReadInt32()));

    [Fact]
    public void RejectsInsufficientOverflowSameRegionAndRollsBackFailedActivation()
    {
        var pop = new RegionalPopulation(3);
        Assert.Equal(RegionalPopulationStatus.Succeeded, pop.TryAddAggregate(0, 10));
        Assert.Equal(RegionalPopulationStatus.InsufficientAggregate, pop.TryTransferAggregate(0, 1, 11));
        Assert.Equal(RegionalPopulationStatus.SameRegion, pop.TryTransferAggregate(0, 0, 2));
        Assert.Equal(RegionalPopulationStatus.InvalidCount, pop.TryTransferAggregate(0, 1, 0));
        Assert.Equal(RegionalPopulationStatus.InvalidRegion, pop.TryTransferAggregate(0, 9, 1));

        // Overflow checks
        Assert.Equal(RegionalPopulationStatus.Succeeded, pop.TryAddAggregate(1, int.MaxValue - 5));
        Assert.Equal(RegionalPopulationStatus.Overflow, pop.TryAddAggregate(1, 6));
        Assert.Equal(RegionalPopulationStatus.Overflow, pop.TryTransferAggregate(0, 1, 6));
        Assert.Equal(RegionalPopulationStatus.Overflow, pop.TrySplitAggregate(0, [1, 2], [6, 2]));
        Assert.Equal(RegionalPopulationStatus.Overflow, pop.TryMergeAggregate([0, 2], 1, [6, 1]));

        // Counts untouched after all rejected operations
        Assert.Equal(10, pop[0]);
        Assert.Equal(int.MaxValue - 5, pop[1]);
        Assert.Equal(0, pop[2]);

        // Partial activation when fewer eligible positions than requested
        ReadOnlySpan<Vector3> twoPositions = [new(1, 0, 0), new(2, 0, 0)];
        var spawned = new List<PersistentEntityId>();
        ulong nextId = 100;
        var status = pop.TryActivate(
            region: 0,
            requestedCount: 5,
            eligiblePositions: twoPositions,
            spawnActive: (_, _) =>
            {
                var id = new PersistentEntityId(nextId++);
                spawned.Add(id);
                return id;
            },
            rollbackActive: id => spawned.Remove(id),
            out var activatedCount);

        Assert.Equal(RegionalPopulationStatus.Succeeded, status);
        Assert.Equal(2, activatedCount);
        Assert.Equal(8, pop.AggregateCount(0));
        Assert.Equal(2, pop.ActiveCount(0));
        Assert.Equal(10, pop[0]);

        // Partial activation with 0 eligible positions succeeds with 0 activated
        status = pop.TryActivate<Vector3>(
            region: 0,
            requestedCount: 3,
            eligiblePositions: ReadOnlySpan<Vector3>.Empty,
            spawnActive: (_, _) => throw new InvalidOperationException("Must not spawn when no positions."),
            rollbackActive: null,
            out activatedCount);
        Assert.Equal(RegionalPopulationStatus.Succeeded, status);
        Assert.Equal(0, activatedCount);
        Assert.Equal(8, pop.AggregateCount(0));

        // Rollback when spawn callback rejects on 2nd entity
        var rolledBack = new List<PersistentEntityId>();
        Vector3[] threePositions = [new(1, 0, 0), new(2, 0, 0), new(3, 0, 0)];
        status = pop.TryActivate(
            region: 0,
            requestedCount: 3,
            eligiblePositions: threePositions,
            spawnActive: (idx, _) => idx == 1 ? PersistentEntityId.Invalid : new PersistentEntityId(nextId++),
            rollbackActive: id => rolledBack.Add(id),
            out activatedCount);

        Assert.Equal(RegionalPopulationStatus.ActivationRejected, status);
        Assert.Equal(0, activatedCount);
        Assert.Single(rolledBack);
        Assert.Equal(8, pop.AggregateCount(0));
        Assert.Equal(2, pop.ActiveCount(0));
        Assert.Equal(10, pop[0]);

        // Rollback when spawn callback throws on 2nd entity
        rolledBack.Clear();
        Assert.Throws<InvalidOperationException>(() =>
            pop.TryActivate(
                region: 0,
                requestedCount: 3,
                eligiblePositions: threePositions,
                spawnActive: (idx, _) => idx == 1
                    ? throw new InvalidOperationException("Simulated spawn failure")
                    : new PersistentEntityId(nextId++),
                rollbackActive: id => rolledBack.Add(id),
                out _));

        Assert.Single(rolledBack);
        Assert.Equal(8, pop.AggregateCount(0));
        Assert.Equal(2, pop.ActiveCount(0));
        Assert.Equal(10, pop[0]);
    }

    [Fact]
    public void OneThousandSeededOperationsConserveTotalsAndRegionInvariants()
    {
        const int regionCount = 5;
        var pop = new RegionalPopulation(regionCount);
        var rng = new Random(4242);
        var activeIds = new List<PersistentEntityId>();
        ulong nextId = 1;

        for (var r = 0; r < regionCount; r++)
            Assert.Equal(RegionalPopulationStatus.Succeeded, pop.TryAddAggregate(r, 200));

        var initialTotal = pop.TotalCount;
        Assert.Equal(1000L, initialTotal);

        Span<int> splitDests = stackalloc int[2];
        Span<int> splitCounts = stackalloc int[2];
        Span<int> mergeSrcs = stackalloc int[2];
        Span<int> mergeCounts = stackalloc int[2];
        Span<Vector3> positions = stackalloc Vector3[4];
        for (var i = 0; i < positions.Length; i++)
            positions[i] = new Vector3(i, 0, 0);

        for (var op = 0; op < 1000; op++)
        {
            var kind = rng.Next(6);
            switch (kind)
            {
                case 0: // transfer aggregate
                {
                    var src = rng.Next(regionCount);
                    var dst = rng.Next(regionCount);
                    var amount = rng.Next(1, 25);
                    pop.TryTransferAggregate(src, dst, amount);
                    break;
                }
                case 1: // split aggregate
                {
                    var src = rng.Next(regionCount);
                    splitDests[0] = (src + 1) % regionCount;
                    splitDests[1] = (src + 2) % regionCount;
                    splitCounts[0] = rng.Next(1, 10);
                    splitCounts[1] = rng.Next(1, 10);
                    pop.TrySplitAggregate(src, splitDests, splitCounts);
                    break;
                }
                case 2: // merge aggregate
                {
                    var dst = rng.Next(regionCount);
                    mergeSrcs[0] = (dst + 1) % regionCount;
                    mergeSrcs[1] = (dst + 2) % regionCount;
                    mergeCounts[0] = rng.Next(1, 10);
                    mergeCounts[1] = rng.Next(1, 10);
                    pop.TryMergeAggregate(mergeSrcs, dst, mergeCounts);
                    break;
                }
                case 3: // activate
                {
                    var r = rng.Next(regionCount);
                    var req = rng.Next(1, 5);
                    var availPos = rng.Next(0, positions.Length + 1);
                    if (pop.TryActivate(
                            r,
                            req,
                            positions[..availPos],
                            (_, _) => new PersistentEntityId(nextId++),
                            null,
                            out var activated) == RegionalPopulationStatus.Succeeded && activated > 0)
                    {
                        for (var i = 0; i < activated; i++)
                            activeIds.Add(new PersistentEntityId(nextId - (ulong)activated + (ulong)i));
                    }
                    break;
                }
                case 4: // deactivate
                {
                    if (activeIds.Count > 0)
                    {
                        var idx = rng.Next(activeIds.Count);
                        var id = activeIds[idx];
                        if (pop.TryDeactivate(id, out _) == RegionalPopulationStatus.Succeeded)
                            activeIds.RemoveAt(idx);
                    }
                    break;
                }
                case 5: // transfer active
                {
                    if (activeIds.Count > 0)
                    {
                        var id = activeIds[rng.Next(activeIds.Count)];
                        var dst = rng.Next(regionCount);
                        pop.TryTransferActive(id, dst);
                    }
                    break;
                }
            }

            // Invariant check after EVERY operation
            Assert.Equal(initialTotal, pop.TotalCount);
            long sumRegions = 0;
            for (var r = 0; r < regionCount; r++)
            {
                Assert.Equal(pop.AggregateCount(r) + pop.ActiveCount(r), pop[r]);
                Assert.True(pop.AggregateCount(r) >= 0);
                Assert.True(pop.ActiveCount(r) >= 0);
                sumRegions += pop[r];
            }
            Assert.Equal(initialTotal, sumRegions);
        }
    }

    [Fact]
    public async Task PartiallyActiveGroupConservesTotalAcrossTransferSaveReloadWithoutSpawningAggregateMembers()
    {
        var ct = TestContext.Current.CancellationToken;
        var saveDir = Path.Combine(Path.GetTempPath(), $"smoke-pop-persist-{Guid.NewGuid():N}");
        try
        {
            const int totalGroupSize = 500;
            const int activeMemberCount = 5;
            var pop = new RegionalPopulation(2);
            pop.Add(0, totalGroupSize);

            var registry = new PersistentEntityRegistry<int>(capacity: 32);
            var timeline = new SimulationTimeline();
            var scheduler = new SimulationEventScheduler<int>();
            var tracker = new RegionalDeltaTracker<int>();
            var payloads = new Dictionary<PersistentEntityId, PopulationMemberPayload>();
            var representationsCreated = 0;

            var materializer = new EntityMaterializer<int, object, object>(
                registry,
                prepareAsync: (_, _) => Task.FromResult(new object()),
                publishOnOwnerThread: (_, _) =>
                {
                    representationsCreated++;
                    return new object();
                },
                preserveOnOwnerThread: null,
                disposePrepared: static _ => { },
                disposeRepresentation: static _ => { });

            // Activate only 5 individuals out of 500
            var spawnPositions = Enumerable.Range(0, activeMemberCount).Select(i => new Vector3(i * 2f, 0, 0)).ToArray();
            var activeIds = new List<PersistentEntityId>();
            Assert.Equal(
                RegionalPopulationStatus.Succeeded,
                pop.TryActivate(
                    region: 0,
                    requestedCount: activeMemberCount,
                    eligiblePositions: spawnPositions,
                    spawnActive: (_, _) =>
                    {
                        var id = registry.AllocateId();
                        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, 0, out _));
                        payloads[id] = new PopulationMemberPayload(GroupTag: 1, IsAggregateCarrier: false, AggregateHeadcount: 0);
                        activeIds.Add(id);
                        return id;
                    },
                    rollbackActive: id =>
                    {
                        registry.Unload(id);
                        payloads.Remove(id);
                        activeIds.Remove(id);
                    },
                    out var activated));

            Assert.Equal(activeMemberCount, activated);
            foreach (var id in activeIds)
                materializer.RequestMaterialize(id);
            for (var i = 0; i < 4; i++)
                materializer.Update();

            Assert.Equal(activeMemberCount, representationsCreated);

            // Transfer 2 active individuals + 150 aggregate members from region 0 to region 1
            for (var i = 0; i < 2; i++)
            {
                Assert.Equal(RegionalPopulationStatus.Succeeded, pop.TryTransferActive(activeIds[i], 1));
                Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(activeIds[i], 1));
                tracker.RecordTransfer(activeIds[i], 0, 0, 1);
            }
            Assert.Equal(RegionalPopulationStatus.Succeeded, pop.TryTransferAggregate(0, 1, 150));

            Assert.Equal(totalGroupSize, pop.TotalCount);
            Assert.Equal(345, pop.AggregateCount(0));
            Assert.Equal(3, pop.ActiveCount(0));
            Assert.Equal(150, pop.AggregateCount(1));
            Assert.Equal(2, pop.ActiveCount(1));

            // Persist aggregate headcounts as durable regional carriers (1 carrier per region, never 500 entities!)
            var carrier0 = PersistentEntityId.FromStableKey("region-0/pop-carrier");
            var carrier1 = PersistentEntityId.FromStableKey("region-1/pop-carrier");
            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(carrier0, 0, out _));
            Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(carrier1, 1, out _));
            payloads[carrier0] = new PopulationMemberPayload(1, IsAggregateCarrier: true, AggregateHeadcount: pop.AggregateCount(0));
            payloads[carrier1] = new PopulationMemberPayload(1, IsAggregateCarrier: true, AggregateHeadcount: pop.AggregateCount(1));
            tracker.MarkRegionDirty(0);
            tracker.MarkRegionDirty(1);

            var store = new RegionalDeltaSaveStore<int, PopulationMemberPayload, int>(
                saveDir, BinaryCodec.Int32, MemberCodec, BinaryCodec.Int32);
            var snap = tracker.CaptureSnapshot(registry, timeline, scheduler, id => payloads[id]);
            await materializer.DisposeAsync();
            await store.CommitAsync(snap, ct);
            tracker.AcknowledgeCommitted(snap);

            // Recreate fresh state and reload
            var restoredRegistry = new PersistentEntityRegistry<int>(capacity: 32);
            var restoredTimeline = new SimulationTimeline();
            var restoredScheduler = new SimulationEventScheduler<int>();
            var restoredTracker = new RegionalDeltaTracker<int>();
            var restoredPayloads = new Dictionary<PersistentEntityId, PopulationMemberPayload>();
            var reloadStore = new RegionalDeltaSaveStore<int, PopulationMemberPayload, int>(
                saveDir, BinaryCodec.Int32, MemberCodec, BinaryCodec.Int32);

            reloadStore.LoadInto(restoredRegistry, restoredTimeline, restoredScheduler, restoredTracker, (id, p) => restoredPayloads[id] = p);

            var restoredPop = new RegionalPopulation(2);
            var restoredAgg = new int[2];
            foreach (var (id, payload) in restoredPayloads)
            {
                Assert.Equal(EntityResolutionStatus.Alive, restoredRegistry.Resolve(id, out var rec));
                if (payload.IsAggregateCarrier)
                    restoredAgg[rec.CurrentRegion] = payload.AggregateHeadcount;
                else
                    Assert.Equal(RegionalPopulationStatus.Succeeded, restoredPop.TryRegisterActive(id, rec.CurrentRegion));
            }
            Assert.Equal(RegionalPopulationStatus.Succeeded, restoredPop.TryRestoreAggregateCounts(restoredAgg));

            Assert.Equal(totalGroupSize, restoredPop.TotalCount);
            Assert.Equal(345, restoredPop.AggregateCount(0));
            Assert.Equal(3, restoredPop.ActiveCount(0));
            Assert.Equal(150, restoredPop.AggregateCount(1));
            Assert.Equal(2, restoredPop.ActiveCount(1));
            // Only active individuals were materialized as scene representations (never 500)
            Assert.Equal(activeMemberCount, representationsCreated);
        }
        finally
        {
            if (Directory.Exists(saveDir))
                Directory.Delete(saveDir, recursive: true);
        }
    }

    [Fact]
    public void ThreePopulationSizesWithIdenticalActiveCountHaveConstantMemoryAndStepWork()
    {
        int[] sizes = [100, 10_000, 1_000_000];
        const int activeCount = 10;
        var positions = Enumerable.Range(0, activeCount).Select(i => new Vector3(i, 0, 0)).ToArray();

        long[] allocBytes = new long[sizes.Length];
        double[] elapsedMs = new double[sizes.Length];

        for (var s = 0; s < sizes.Length; s++)
        {
            var pop = new RegionalPopulation(4);
            pop.Add(0, sizes[s]);
            ulong nextId = 1;
            Assert.Equal(
                RegionalPopulationStatus.Succeeded,
                pop.TryActivate(0, activeCount, positions, (_, _) => new PersistentEntityId(nextId++), null, out var activated));
            Assert.Equal(activeCount, activated);

            // Warmup
            for (var w = 0; w < 100; w++)
            {
                pop.TryTransferAggregate(0, 1, 5);
                pop.TryTransferAggregate(1, 0, 5);
            }

            var beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
            var startTicks = Stopwatch.GetTimestamp();
            for (var i = 0; i < 10_000; i++)
            {
                pop.TryTransferAggregate(0, 1, 10);
                pop.TryTransferAggregate(1, 2, 10);
                pop.TryTransferAggregate(2, 0, 10);
            }
            var elapsed = Stopwatch.GetElapsedTime(startTicks);
            allocBytes[s] = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
            elapsedMs[s] = elapsed.TotalMilliseconds;

            Assert.Equal(sizes[s], pop.TotalCount);
            Assert.Equal(activeCount, pop.TotalActiveCount);
        }

        // Zero managed allocations during steady-state transfers for all 3 sizes
        Assert.Equal(0L, allocBytes[0]);
        Assert.Equal(0L, allocBytes[1]);
        Assert.Equal(0L, allocBytes[2]);
        // Work does not scale linearly with 10,000x population growth
        Assert.True(elapsedMs[2] < Math.Max(50.0, elapsedMs[0] * 10.0),
            $"Expected O(1) work across sizes, got 100={elapsedMs[0]:F3}ms, 10k={elapsedMs[1]:F3}ms, 1M={elapsedMs[2]:F3}ms");
    }
}
