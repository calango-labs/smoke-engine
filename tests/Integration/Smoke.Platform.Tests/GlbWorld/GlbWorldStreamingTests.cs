using Smoke.Assets;
using Smoke.Assets.Authoring.World;
using Smoke.Assets.World;
using Smoke.Navigation;
using Smoke.Physics;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>
/// Stage 4 proofs: 3-region A -> B -> C -> B -> A streamed traversal from cooked GLB output with at most
/// 2 resident regions, 3D hysteresis, zero steady-state allocations, deterministic concurrency/stale-generation
/// rejection, shared-asset reference counting, partial failure rollback, and owner-thread enforcement.
/// </summary>
public sealed class GlbWorldStreamingTests
{
    private sealed class TrackedResource(string key, Action onDispose) : IDisposable
    {
        private int _disposed;
        public string Key { get; } = key;
        public int DisposeCount => _disposed;
        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposed) == 1)
                onDispose();
        }
    }

    private sealed class LoadedRegionPayload(
        CookedWorldRegion region,
        string[] sharedAssetHashes,
        int generation,
        Action<LoadedRegionPayload> onDispose)
    {
        private int _disposed;
        public CookedWorldRegion Region { get; } = region;
        public string[] SharedAssetHashes { get; } = sharedAssetHashes;
        public int Generation { get; } = generation;
        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposed) == 1)
                onDispose(this);
        }
    }

    [Fact]
    public async Task WalkABCBA_StreamsCookedRegionsWithMaxTwoResident_PreservesIdsAndDoorState()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"smoke-stage4-abcba-{Guid.NewGuid():N}");
        var srcDir = Path.Combine(root, "src");
        var outDir = Path.Combine(root, "cooked");
        try
        {
            var paths = GlbReferenceWorldFactory.WriteReferenceWorld(srcDir);
            var cook = await GlbWorldPipeline.CookWorldAsync(paths.IndexGlbPath, outDir, cancellationToken: token);
            Assert.True(cook.Published);

            // Remove source GLBs so streaming proves it reads ONLY cooked output
            Directory.Delete(srcDir, recursive: true);

            var index = CookedWorldIndex.Load(cook.IndexPath!);
            var descriptors = index.Regions.Select(r => new WorldRegionDescriptor(
                r.RegionId, r.BoundsMin, r.BoundsMax, r.EstimatedCpuBytes, r.SharedAssetHashes)).ToArray();

            var loadedModels = 0;
            var disposedModels = 0;
            await using var sharedPool = new SharedAssetLeasePool<string, TrackedResource>(
                load: async (assetHash, ct) =>
                {
                    var entry = index.FindSharedAsset(assetHash)!;
                    var path = index.ResolveSafePath(outDir, entry.AssetRelativePath);
                    var model = await Task.Run(() => StaticModelAsset.LoadCooked(path), ct);
                    Assert.True(model.Mesh.Vertices.Length > 0);
                    Interlocked.Increment(ref loadedModels);
                    return new TrackedResource(assetHash, () => Interlocked.Increment(ref disposedModels));
                },
                comparer: StringComparer.Ordinal);

            // Consumer-owned persistent logical state (engine does not know door rules)
            var doorOpenState = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [GlbReferenceWorldFactory.IdGalleryDoor] = true
            };
            var appliedDoorStates = new List<(string RegionId, string DoorId, bool IsOpen)>();
            var activeRegions = new Dictionary<string, CookedWorldRegion>(StringComparer.Ordinal);
            var payloadDisposals = 0;

            await using var streamer = new WorldRegionStreamer<LoadedRegionPayload>(
                descriptors,
                loadAsync: async (desc, gen, ct) =>
                {
                    var rEntry = index.FindRegion(desc.RegionId)!;
                    var rPath = index.ResolveSafePath(outDir, rEntry.PayloadRelativePath);
                    var region = await Task.Run(() => CookedWorldRegion.Load(rPath), ct);
                    await sharedPool.AcquireAllAsync(rEntry.SharedAssetHashes, ct);
                    return new LoadedRegionPayload(region, rEntry.SharedAssetHashes, (int)gen, payload =>
                    {
                        foreach (var h in payload.SharedAssetHashes)
                            sharedPool.Release(h);
                        Interlocked.Increment(ref payloadDisposals);
                    });
                },
                publishOnOwnerThread: (desc, payload) =>
                {
                    activeRegions[desc.RegionId] = payload.Region;
                    foreach (var entity in payload.Region.Entities)
                    {
                        if (entity.SemanticId is { } id && doorOpenState.TryGetValue(id, out var isOpen))
                            appliedDoorStates.Add((desc.RegionId, id, isOpen));
                    }
                },
                unpublishOnOwnerThread: (desc, _) => activeRegions.Remove(desc.RegionId),
                disposePayload: p => p.Dispose(),
                options: new WorldRegionStreamerOptions
                {
                    MaxResidentRegions = 2,
                    MaxConcurrentLoads = 2,
                    MaxPublishPerUpdate = 1,
                    EnterRadiusMeters = 8f,
                    ExitRadiusMeters = 12f,
                    EnforceStrictThreadAffinity = false
                });

            // Route A (courtyard) -> B (rampway) -> C (gallery) -> B (rampway) -> A (courtyard)
            var routeCheckpoints = new (string ExpectedRegion, Vector3 Position)[]
            {
                (GlbReferenceWorldFactory.RegionCourtyard, new Vector3(0f, 0f, 6f)),
                (GlbReferenceWorldFactory.RegionCourtyard, new Vector3(0f, 0f, -8f)),
                (GlbReferenceWorldFactory.RegionRampway,   new Vector3(0f, 0f, -14f)),
                (GlbReferenceWorldFactory.RegionRampway,   new Vector3(0f, 3f, -28f)),
                (GlbReferenceWorldFactory.RegionGallery,   new Vector3(0f, 3f, -44f)),
                (GlbReferenceWorldFactory.RegionRampway,   new Vector3(0f, 3f, -26f)),
                (GlbReferenceWorldFactory.RegionCourtyard, new Vector3(0f, 0f, 5f)),
            };

            var totalAllRegionsBytes = descriptors.Sum(static d => d.EstimatedBytes);

            foreach (var (expectedRegion, pos) in routeCheckpoints)
            {
                // Bounded wait until mandatory target region is resident (observable wait, never teleporting across unloaded void)
                var guard = 0;
                while (!streamer.IsResident(expectedRegion) && guard++ < 200)
                {
                    streamer.Update(pos);
                    if (!streamer.IsResident(expectedRegion))
                        await Task.Delay(5, token);
                }

                Assert.True(streamer.IsResident(expectedRegion), $"Region '{expectedRegion}' failed to become resident at {pos}.");
                Assert.True(streamer.Stats.ResidentCount <= 2);
                Assert.True(activeRegions.ContainsKey(expectedRegion));
            }

            // Confirm Courtyard reloaded cleanly with original semantic IDs intact
            var reloadedCourtyard = activeRegions[GlbReferenceWorldFactory.RegionCourtyard];
            Assert.NotNull(reloadedCourtyard.FindBySemanticId(GlbReferenceWorldFactory.IdSpawn));
            Assert.NotNull(reloadedCourtyard.FindBySemanticId(GlbReferenceWorldFactory.IdPillarA));

            // Confirm consumer logical door state was applied when Gallery loaded
            Assert.Contains(appliedDoorStates, s => s.DoorId == GlbReferenceWorldFactory.IdGalleryDoor && s.IsOpen);

            // Confirm streaming budgets & peak savings vs all-resident
            var stats = streamer.Stats;
            Assert.True(stats.PeakResidentCount <= 2);
            Assert.True(stats.EvictionCount >= 2); // Courtyard and Gallery evicted along A->B->C->B->A
            Assert.True(stats.PeakAccountedBytes < totalAllRegionsBytes);

            // Dispose streamer and shared pool explicitly before temp directory cleanup
            await streamer.DisposeAsync();
            await sharedPool.DisposeAsync();
            Assert.Equal(0, sharedPool.ActiveResourceCount);
            Assert.Equal(loadedModels, disposedModels);
            Assert.Equal(stats.ActivationCount, payloadDisposals);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task StableInterestAndBoundaryOscillation_ZeroSteadyStateAllocationsAndNoChurn()
    {
        var regions = new WorldRegionDescriptor[]
        {
            new("A", new Vector3(-8, 0, -10), new Vector3(8, 6, 10), 1024),
            new("B", new Vector3(-8, 0, -30), new Vector3(8, 6, -10), 1024),
            new("C", new Vector3(-8, 0, -50), new Vector3(8, 6, -30), 1024),
        };

        await using var streamer = new WorldRegionStreamer<string>(
            regions,
            loadAsync: (d, _, _) => Task.FromResult(d.RegionId),
            publishOnOwnerThread: (_, _) => { },
            unpublishOnOwnerThread: (_, _) => { },
            disposePayload: _ => { },
            options: new WorldRegionStreamerOptions
            {
                MaxResidentRegions = 2,
                EnterRadiusMeters = 5f,
                ExitRadiusMeters = 10f
            });

        // Warm up at (0, 0, 0) -> A is resident
        var pos = new Vector3(0f, 0f, 0f);
        streamer.Update(pos);
        streamer.Update(pos);
        Assert.True(streamer.IsResident("A"));
        var activationsAfterWarmup = streamer.Stats.ActivationCount;

        // Measure synchronous steady-state path on owner thread (never crossing awaits!)
        var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            streamer.Update(pos);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;
        Assert.Equal(0L, allocated);
        Assert.Equal(activationsAfterWarmup, streamer.Stats.ActivationCount);

        // Oscillate near boundary between EnterRadius (5m from B at z=-10 -> z=-5) and ExitRadius (10m -> z=0)
        streamer.Update(new Vector3(0f, 0f, -6f)); // Enters B (dist = 4 <= 5)
        streamer.Update(new Vector3(0f, 0f, -6f));
        Assert.True(streamer.IsResident("B"));
        var evictionsBeforeOsc = streamer.Stats.EvictionCount;

        for (var i = 0; i < 20; i++)
        {
            streamer.Update(new Vector3(0f, 0f, -4f)); // dist to B = 6 (between 5 and 10 -> stays resident!)
            streamer.Update(new Vector3(0f, 0f, -6f)); // dist to B = 4
        }
        Assert.Equal(evictionsBeforeOsc, streamer.Stats.EvictionCount);
        Assert.True(streamer.IsResident("B"));
    }

    [Fact]
    public async Task StaleGenerationAndUnresponsiveCancellation_NeverOverwritesCurrentAndDisposesAll()
    {
        var regions = new WorldRegionDescriptor[]
        {
            new("A", new Vector3(-5, 0, -5), new Vector3(5, 5, 5), 512),
            new("B", new Vector3(-5, 0, -45), new Vector3(5, 5, -35), 512),
        };

        var loadCalls = new List<(string RegionId, ulong Gen, TaskCompletionSource<TrackedResource> Tcs)>();
        var disposedCount = 0;
        var publishedGenByRegion = new Dictionary<string, ulong>();

        await using var streamer = new WorldRegionStreamer<TrackedResource>(
            regions,
            loadAsync: (desc, gen, _) =>
            {
                // Intentionally ignores CancellationToken until completed to verify stale-completion safety!
                var tcs = new TaskCompletionSource<TrackedResource>(TaskCreationOptions.RunContinuationsAsynchronously);
                loadCalls.Add((desc.RegionId, gen, tcs));
                return tcs.Task;
            },
            publishOnOwnerThread: (desc, res) => publishedGenByRegion[desc.RegionId] = ulong.Parse(res.Key),
            unpublishOnOwnerThread: (desc, _) => publishedGenByRegion.Remove(desc.RegionId),
            disposePayload: r => r.Dispose(),
            options: new WorldRegionStreamerOptions
            {
                MaxResidentRegions = 1,
                MaxConcurrentLoads = 2,
                EnterRadiusMeters = 5f,
                ExitRadiusMeters = 6f
            });

        // 1. Request A (gen 1)
        streamer.Update(Vector3.Zero);
        Assert.Single(loadCalls);
        var aGen1 = loadCalls[0];

        // 2. Jump far to B -> cancels A (gen 1), starts B
        streamer.Update(new Vector3(0f, 0f, -40f));
        Assert.Equal(2, loadCalls.Count);
        var bCall = loadCalls[1];
        bCall.Tcs.SetResult(new TrackedResource(bCall.Gen.ToString(), () => Interlocked.Increment(ref disposedCount)));
        streamer.Update(new Vector3(0f, 0f, -40f));
        Assert.True(streamer.IsResident("B"));

        // 3. Jump back to A -> evicts B, starts A (gen 2)
        streamer.Update(Vector3.Zero);
        Assert.Equal(3, loadCalls.Count);
        var aGen2 = loadCalls[2];

        // 4. Complete A (gen 2) first, publish it
        aGen2.Tcs.SetResult(new TrackedResource(aGen2.Gen.ToString(), () => Interlocked.Increment(ref disposedCount)));
        streamer.Update(Vector3.Zero);
        Assert.True(streamer.IsResident("A"));
        Assert.Equal(aGen2.Gen, publishedGenByRegion["A"]);

        // 5. Now stale A (gen 1) finally completes AFTER gen 2 is resident!
        aGen1.Tcs.SetResult(new TrackedResource(aGen1.Gen.ToString(), () => Interlocked.Increment(ref disposedCount)));
        // Wait synchronously on owner thread for retired disposal continuation without switching threads
        SpinWait.SpinUntil(() => Volatile.Read(ref disposedCount) >= 2, TimeSpan.FromSeconds(2));
        streamer.Update(Vector3.Zero);

        // Gen 2 must remain resident; stale Gen 1 must have been disposed
        Assert.Equal(aGen2.Gen, publishedGenByRegion["A"]);
        await streamer.DisposeAsync();
        Assert.Equal(3, disposedCount); // A gen1 + B + A gen2 all disposed exactly once!
    }

    [Fact]
    public async Task FailuresRetriesMemoryBudgetAndOwnerThreadEnforcement()
    {
        var regions = new WorldRegionDescriptor[]
        {
            new("Flaky", new Vector3(-5, 0, -5), new Vector3(5, 5, 5), 500),
            new("TooBig", new Vector3(-5, 0, -15), new Vector3(5, 5, -6), 2000),
        };

        var attempts = 0;
        await using var streamer = new WorldRegionStreamer<string>(
            regions,
            loadAsync: (desc, _, _) =>
            {
                attempts++;
                if (attempts <= 2)
                    return Task.FromException<string>(new IOException("Simulated disk error"));
                return Task.FromResult("ok");
            },
            publishOnOwnerThread: (_, _) => { },
            unpublishOnOwnerThread: (_, _) => { },
            disposePayload: _ => { },
            options: new WorldRegionStreamerOptions
            {
                MaxResidentRegions = 2,
                MemoryBudgetBytes = 1000,
                EnterRadiusMeters = 20f,
                ExitRadiusMeters = 25f,
                MaxRetries = 1,
                RetryCooldownUpdates = 2
            });

        // Initial load fails (attempt 1) -> enters Failed state, does NOT retry every tick
        streamer.Update(Vector3.Zero);
        streamer.Update(Vector3.Zero);
        Assert.Equal(WorldRegionState.Failed, streamer.GetState("Flaky"));
        Assert.Equal(WorldRegionState.ExceedsMemoryBudget, streamer.GetState("TooBig"));
        Assert.Equal(1, attempts);

        // Cooldown expires -> retry #1 fails (attempt 2), hits MaxRetries cap
        streamer.Update(Vector3.Zero);
        streamer.Update(Vector3.Zero);
        streamer.Update(Vector3.Zero);
        Assert.Equal(2, attempts);
        Assert.Equal(WorldRegionState.Failed, streamer.GetState("Flaky"));

        // Further updates do NOT hammer retries
        for (var i = 0; i < 10; i++)
            streamer.Update(Vector3.Zero);
        Assert.Equal(2, attempts);

        // Explicit RequestRetry recovers (attempt 3 succeeds)
        streamer.RequestRetry("Flaky");
        streamer.Update(Vector3.Zero);
        streamer.Update(Vector3.Zero);
        Assert.Equal(3, attempts);
        Assert.True(streamer.IsResident("Flaky"));

        // A pool worker can resume its own queued work after yielding. Require a distinct thread.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.Factory.StartNew(() => streamer.Update(Vector3.Zero), TestContext.Current.CancellationToken,
                TaskCreationOptions.LongRunning, TaskScheduler.Default));
    }

    [Fact]
    public async Task SharedAssetLeasePool_PartialFailureRollsBackOnlyAttemptedKeys()
    {
        var token = TestContext.Current.CancellationToken;
        var disposed = new List<string>();
        await using var pool = new SharedAssetLeasePool<string, TrackedResource>(
            load: (key, _) =>
            {
                if (key == "bad")
                    return Task.FromException<TrackedResource>(new InvalidDataException("corrupt"));
                return Task.FromResult(new TrackedResource(key, () => disposed.Add(key)));
            },
            comparer: StringComparer.Ordinal);

        // Pre-acquire "shared_ok" by Region 1
        _ = await pool.AcquireAsync("shared_ok", token);
        Assert.Equal(1, pool.ActiveResourceCount);

        // Region 2 attempts to acquire ["shared_ok", "exclusive_r2", "bad"] -> fails on "bad"
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            pool.AcquireAllAsync(["shared_ok", "exclusive_r2", "bad"], token));

        // "exclusive_r2" must have been disposed, while "shared_ok" remains alive for Region 1!
        Assert.Contains("exclusive_r2", disposed);
        Assert.DoesNotContain("shared_ok", disposed);
        Assert.Equal(1, pool.ActiveResourceCount);

        // Releasing Region 1 disposes "shared_ok" exactly once
        pool.Release("shared_ok");
        Assert.Contains("shared_ok", disposed);
        Assert.Equal(0, pool.ActiveResourceCount);
        Assert.Equal(2, pool.TotalDisposals);
    }
}
