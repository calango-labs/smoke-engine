using Smoke.Assets;
using Smoke.Assets.World;
using Smoke.Diagnostics;
using Smoke.Navigation;
using Smoke.Physics;
using Smoke.World;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Cli.World;

public sealed record SimulationLegEvent(
    string LegName,
    string RegionId,
    string GoalSemanticId,
    int StartTick,
    int EndTick,
    float[] StartPosition,
    float[] EndPosition,
    bool Reached,
    int ReplanCount,
    string? BlockingEntityId,
    string? FailureLayer,
    string? FailureReason);

public sealed record WorldSimulationReport(
    int Version,
    bool Passed,
    string WorldHash,
    int Seed,
    int MaxResidentRegions,
    int TotalTicks,
    double WallTimeMs,
    double SimulationCpuMs,
    int PeakResidentRegions,
    long PeakAccountedBytes,
    int RegionActivations,
    int RegionEvictions,
    int SharedAssetsLoaded,
    int SharedAssetsDisposed,
    string? FailureLayer,
    string? BlockingSemanticId,
    string? BlockingRegionId,
    float[]? BlockingCoordinates,
    string? FailureReason,
    SimulationLegEvent[] Legs)
{
    public string ToJson() => JsonSerializer.Serialize(this, WorldToolJsonContext.Default.WorldSimulationReport);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(WorldSimulationReport))]
[JsonSerializable(typeof(SimulationLegEvent))]
internal sealed partial class WorldToolJsonContext : JsonSerializerContext;

/// <summary>Walks a cooked world headlessly along a route.</summary>
public static class CookedWorldSimulator
{
    private const float FixedDt = 1f / 60f;
    private const float WalkSpeed = 5f;

    private sealed class RegionRuntime(CookedWorldRegion region, PhysicsWorld physics, NavMeshWorld navMesh, string[] assetHashes, Action onDispose)
    {
        private int _disposed;
        public CookedWorldRegion Region { get; } = region;
        public PhysicsWorld Physics { get; } = physics;
        public NavMeshWorld NavMesh { get; } = navMesh;
        public string[] AssetHashes { get; } = assetHashes;
        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposed) == 1)
            {
                Physics.Dispose();
                onDispose();
            }
        }
    }

    private sealed class TrackedModel(StaticModelAsset asset, Action onDispose) : IDisposable
    {
        private int _disposed;
        public StaticModelAsset Asset { get; } = asset;
        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposed) == 1)
                onDispose();
        }
    }

    public static async Task<WorldSimulationReport> RunAsync(
        string indexPath,
        string worldDir,
        SimulationRoute route,
        int seed,
        int maxResident,
        bool blockGate)
    {
        var swTotal = Stopwatch.StartNew();
        var index = CookedWorldIndex.Load(indexPath);
        var descriptors = index.Regions.Select(r => new WorldRegionDescriptor(
            r.RegionId, r.BoundsMin, r.BoundsMax, r.EstimatedCpuBytes, r.SharedAssetHashes)).ToArray();

        var loadedAssets = 0;
        var disposedAssets = 0;
        await using var assetPool = new SharedAssetLeasePool<string, TrackedModel>(
            load: async (hash, ct) =>
            {
                var entry = index.FindSharedAsset(hash)!;
                var full = index.ResolveSafePath(worldDir, entry.AssetRelativePath);
                var model = await Task.Run(() => StaticModelAsset.LoadCooked(full), ct).ConfigureAwait(false);
                Interlocked.Increment(ref loadedAssets);
                return new TrackedModel(model, () => Interlocked.Increment(ref disposedAssets));
            },
            comparer: StringComparer.Ordinal);

        var active = new Dictionary<string, RegionRuntime>(StringComparer.Ordinal);
        await using var streamer = new WorldRegionStreamer<RegionRuntime>(
            descriptors,
            loadAsync: async (desc, _, ct) =>
            {
                var rEntry = index.FindRegion(desc.RegionId)!;
                var rPath = index.ResolveSafePath(worldDir, rEntry.PayloadRelativePath);
                var region = await Task.Run(() => CookedWorldRegion.Load(rPath), ct).ConfigureAwait(false);
                var models = await assetPool.AcquireAllAsync(rEntry.SharedAssetHashes, ct).ConfigureAwait(false);
                var modelByHash = new Dictionary<string, StaticModelAsset>(StringComparer.Ordinal);
                for (var i = 0; i < rEntry.SharedAssetHashes.Length; i++)
                    modelByHash[rEntry.SharedAssetHashes[i]] = models[i].Asset;

                var (physics, navMesh) = await Task.Run(() => BuildRegionPhysicsAndNav(region, modelByHash), ct).ConfigureAwait(false);
                return new RegionRuntime(region, physics, navMesh, rEntry.SharedAssetHashes, () =>
                {
                    foreach (var h in rEntry.SharedAssetHashes)
                        assetPool.Release(h);
                });
            },
            publishOnOwnerThread: (desc, rt) => active[desc.RegionId] = rt,
            unpublishOnOwnerThread: (desc, _) => active.Remove(desc.RegionId),
            disposePayload: rt => rt.Dispose(),
            options: new WorldRegionStreamerOptions
            {
                MaxResidentRegions = maxResident,
                MaxConcurrentLoads = 2,
                MaxPublishPerUpdate = 1,
                EnterRadiusMeters = 8f,
                ExitRadiusMeters = 12f,
                EnforceStrictThreadAffinity = false
            });

        var legs = new (string Name, string RegionId, SimulationRoutePoint Start, SimulationRoutePoint Goal, bool TestDynamicGate)[route.Legs.Length];
        for (var i = 0; i < legs.Length; i++)
        {
            var leg = route.Legs[i];
            var name = leg.Name ?? $"leg {i + 1}";
            legs[i] = (name,
                leg.Region ?? (index.Regions.Length == 1 ? index.Regions[0].RegionId
                    : throw new InvalidDataException($"The route leg '{name}' needs a region, because the world has {index.Regions.Length}.")),
                leg.From ?? (i == 0 ? throw new InvalidDataException("The first leg of the route needs a 'from'.") : legs[i - 1].Goal),
                leg.To, blockGate && i == 0);
        }

        var recorder = new PerformanceRegionRecorder(["simulation.traversal"], maxSamplesPerRegion: 4096);
        var legEvents = new List<SimulationLegEvent>(legs.Length);
        var globalTick = 0;
        var simCpuSw = new Stopwatch();
        var passed = true;
        string? failLayer = null;
        string? blockingId = null;
        string? blockingRegion = null;
        float[]? blockingCoords = null;
        string? failReason = null;

        foreach (var leg in legs)
        {
            var rEntry = index.FindRegion(leg.RegionId);
            if (rEntry is null)
            {
                passed = false;
                failLayer = "world_index";
                failReason = $"Region '{leg.RegionId}' missing from cooked index.";
                break;
            }

            // Stream region in using its center/portal interest point
            var interest = ((Vector3)rEntry.BoundsMin + (Vector3)rEntry.BoundsMax) * 0.5f;
            var waitGuard = 0;
            while (!streamer.IsResident(leg.RegionId) && waitGuard++ < 400)
            {
                streamer.Update(interest);
                if (!streamer.IsResident(leg.RegionId))
                    await Task.Delay(5).ConfigureAwait(false);
            }

            if (!active.TryGetValue(leg.RegionId, out var rt))
            {
                passed = false;
                failLayer = "streaming";
                failReason = $"Region '{leg.RegionId}' did not become resident within budget.";
                break;
            }

            if (leg.Start.Resolve(rt.Region) is not { } start || leg.Goal.Resolve(rt.Region) is not { } goal)
            {
                passed = false;
                failLayer = "semantic_resolution";
                failReason = $"Missing start '{leg.Start}' or goal '{leg.Goal}' in region '{leg.RegionId}'.";
                break;
            }

            simCpuSw.Start();
            var legResult = SimulateLeg(
                leg.Name, rt, start, goal,
                leg.Goal.ToString(), leg.TestDynamicGate, recorder, ref globalTick);
            simCpuSw.Stop();

            legEvents.Add(legResult);
            if (!legResult.Reached)
            {
                passed = false;
                failLayer = legResult.FailureLayer ?? "gameplay_traversal";
                blockingId = legResult.BlockingEntityId;
                blockingRegion = leg.RegionId;
                blockingCoords = legResult.EndPosition;
                failReason = legResult.FailureReason;
                break;
            }
        }

        var stats = streamer.Stats;
        await streamer.DisposeAsync().ConfigureAwait(false);
        await assetPool.DisposeAsync().ConfigureAwait(false);
        swTotal.Stop();

        return new WorldSimulationReport(
            Version: 1,
            Passed: passed,
            WorldHash: index.WorldHash,
            Seed: seed,
            MaxResidentRegions: maxResident,
            TotalTicks: globalTick,
            WallTimeMs: swTotal.Elapsed.TotalMilliseconds,
            SimulationCpuMs: simCpuSw.Elapsed.TotalMilliseconds,
            PeakResidentRegions: stats.PeakResidentCount,
            PeakAccountedBytes: stats.PeakAccountedBytes,
            RegionActivations: stats.ActivationCount,
            RegionEvictions: stats.EvictionCount,
            SharedAssetsLoaded: loadedAssets,
            SharedAssetsDisposed: disposedAssets,
            FailureLayer: failLayer,
            BlockingSemanticId: blockingId,
            BlockingRegionId: blockingRegion,
            BlockingCoordinates: blockingCoords,
            FailureReason: failReason,
            Legs: [.. legEvents]);
    }

    private static SimulationLegEvent SimulateLeg(
        string legName,
        RegionRuntime rt,
        Vector3 startPos,
        Vector3 goalPos,
        string goalId,
        bool testDynamicGate,
        PerformanceRegionRecorder recorder,
        ref int globalTick)
    {
        var startTick = globalTick;
        var character = new CharacterController(rt.Physics, new CharacterControllerSettings
        {
            Radius = 0.4f,
            Height = 1.8f,
            MaxStepHeight = 0.35f,
            MaxSlopeDegrees = 45f
        }, startPos);

        var query = rt.NavMesh.CreateQuery();
        var waypoints = new Vector3[512];
        var halfExtents = new Vector3(1.5f, 2.0f, 1.5f);
        var plan = query.PlanPath(startPos, goalPos, waypoints, halfExtents);
        var replans = 1;
        var wpIndex = plan.Count > 1 ? 1 : 0;

        // If NavMesh cannot reach the goal at all, find nearest blocking obstacle by semanticId!
        if (!plan.IsComplete)
        {
            // A partial path ends at the closest place to the goal that the character can reach.
            var stop = plan.Count > 0 ? waypoints[plan.Count - 1] : startPos;
            var blocker = FindNearestObstacle(rt.Region, stop);
            return new SimulationLegEvent(
                legName, rt.Region.RegionId, goalId, startTick, globalTick,
                [startPos.X, startPos.Y, startPos.Z], [stop.X, stop.Y, stop.Z],
                Reached: false, ReplanCount: replans,
                BlockingEntityId: blocker?.SemanticId,
                FailureLayer: "gameplay_navigation",
                FailureReason: $"NavMesh PlanPath returned {plan.Status} (flags={plan.Flags}); the path stops at ({stop.X:F2}, {stop.Y:F2}, {stop.Z:F2}), nearest obstacle='{blocker?.SemanticId ?? "unknown"}'.");
        }

        var gateEntity = testDynamicGate ? rt.Region.FindBySemanticId("courtyard.gate") : null;
        var gateClosed = false;
        var gateObstacleAdded = false;
        var gateCommitted = false;
        var stallTicks = 0;

        // 15 seconds, or three times what the path takes at full speed.
        var length = 0f;
        for (var i = 1; i < plan.Count; i++)
            length += Vector3.Distance(waypoints[i - 1], waypoints[i]);
        var maxSteps = Math.Max(900, (int)(3f * length / WalkSpeed / FixedDt));
        for (var step = 0; step < maxSteps; step++)
        {
            globalTick++;
            var tok = recorder.BeginRegion(0);
            var pos = character.State.Position;

            if (testDynamicGate && !gateClosed && step == 25 && gateEntity is not null)
            {
                gateClosed = true;
                var gateSize = (Vector3)gateEntity.WorldBoundsMax - (Vector3)gateEntity.WorldBoundsMin;
                var gateCenter = ((Vector3)gateEntity.WorldBoundsMin + (Vector3)gateEntity.WorldBoundsMax) * 0.5f;
                rt.Physics.AddStaticBox(gateSize, gateCenter);
                // Intentionally wait for physical discovery before adding NavMesh obstacle
            }

            if (gateObstacleAdded && !gateCommitted && rt.NavMesh.UpdateDynamicObstacles(8))
            {
                gateCommitted = true;
                plan = query.PlanPath(pos, goalPos, waypoints, halfExtents);
                replans++;
                wpIndex = plan.Count > 1 ? 1 : 0;
            }

            var desiredVel = Vector2.Zero;
            if (wpIndex < plan.Count)
            {
                var target = waypoints[wpIndex];
                var toTarget = new Vector2(target.X - pos.X, target.Z - pos.Z);
                while (toTarget.Length() < 0.45f && wpIndex + 1 < plan.Count)
                {
                    wpIndex++;
                    target = waypoints[wpIndex];
                    toTarget = new Vector2(target.X - pos.X, target.Z - pos.Z);
                }
                if (toTarget.LengthSquared() > 1e-4f)
                    desiredVel = Vector2.Normalize(toTarget) * WalkSpeed;
            }

            character.Step(new CharacterInput(desiredVel, false), FixedDt);
            rt.Physics.Step(FixedDt);
            recorder.EndRegion(tok);

            var after = character.State.Position;
            var horizDist = Vector2.Distance(new Vector2(after.X, after.Z), new Vector2(goalPos.X, goalPos.Z));
            var vertDist = MathF.Abs(after.Y - goalPos.Y);
            if (horizDist <= 0.9f && vertDist <= 0.65f)
            {
                return new SimulationLegEvent(
                    legName, rt.Region.RegionId, goalId, startTick, globalTick,
                    [startPos.X, startPos.Y, startPos.Z], [after.X, after.Y, after.Z],
                    Reached: true, ReplanCount: replans,
                    BlockingEntityId: null, FailureLayer: null, FailureReason: null);
            }

            if (desiredVel.LengthSquared() > 1f && Vector3.Distance(pos, after) < 0.015f)
            {
                stallTicks++;
                if (stallTicks >= 12 && gateClosed && !gateObstacleAdded && gateEntity is not null)
                {
                    var gateSize = (Vector3)gateEntity.WorldBoundsMax - (Vector3)gateEntity.WorldBoundsMin;
                    var gateCenter = ((Vector3)gateEntity.WorldBoundsMin + (Vector3)gateEntity.WorldBoundsMax) * 0.5f;
                    rt.NavMesh.AddBoxObstacle(gateCenter, gateSize * 0.5f);
                    gateObstacleAdded = true;
                    stallTicks = 0;
                }
                else if (stallTicks >= 60)
                {
                    var blocker = FindNearestObstacle(rt.Region, after);
                    return new SimulationLegEvent(
                        legName, rt.Region.RegionId, goalId, startTick, globalTick,
                        [startPos.X, startPos.Y, startPos.Z], [after.X, after.Y, after.Z],
                        Reached: false, ReplanCount: replans,
                        BlockingEntityId: blocker?.SemanticId,
                        FailureLayer: "gameplay_physics_blockage",
                        FailureReason: $"Agent stalled physically near obstacle '{blocker?.SemanticId ?? "unknown"}' at ({after.X:F2}, {after.Y:F2}, {after.Z:F2}).");
                }
            }
            else
            {
                stallTicks = 0;
            }
        }

        var finalPos = character.State.Position;
        var nearestBlocker = FindNearestObstacle(rt.Region, finalPos);
        return new SimulationLegEvent(
            legName, rt.Region.RegionId, goalId, startTick, globalTick,
            [startPos.X, startPos.Y, startPos.Z], [finalPos.X, finalPos.Y, finalPos.Z],
            Reached: false, ReplanCount: replans,
            BlockingEntityId: nearestBlocker?.SemanticId,
            FailureLayer: "gameplay_timeout",
            FailureReason: $"Traversal budget exhausted in region '{rt.Region.RegionId}' near '{nearestBlocker?.SemanticId ?? "unknown"}'.");
    }

    private static CookedRegionEntity? FindNearestObstacle(CookedWorldRegion region, Vector3 point)
    {
        CookedRegionEntity? best = null;
        var bestDist = float.PositiveInfinity;
        foreach (var e in region.Entities)
        {
            if (!e.HasCollision || e.IsWalkable)
                continue;
            var clamped = Vector3.Clamp(point, e.WorldBoundsMin, e.WorldBoundsMax);
            var d = Vector3.DistanceSquared(point, clamped);
            if (d < bestDist)
            {
                bestDist = d;
                best = e;
            }
        }
        return best;
    }

    private static (PhysicsWorld Physics, NavMeshWorld NavMesh) BuildRegionPhysicsAndNav(
        CookedWorldRegion region,
        Dictionary<string, StaticModelAsset> modelsByHash)
    {
        var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        var nav = new NavMeshGeometryBuilder();

        foreach (var e in region.Entities)
        {
            if (!e.HasCollision)
                continue;

            var minW = (Vector3)e.WorldBoundsMin;
            var maxW = (Vector3)e.WorldBoundsMax;
            var sizeW = maxW - minW;
            var centerW = (minW + maxW) * 0.5f;

            if (e.HasMeshCollider)
            {
                if (e.AssetHash is null || !modelsByHash.TryGetValue(e.AssetHash, out var meshModel))
                    continue;

                // Cooked scales are positive here, as AuthoredWorld requires, so the winding holds.
                var source = meshModel.Mesh.Vertices.Span;
                var world = Matrix4x4.CreateScale(e.WorldScale) *
                            Matrix4x4.CreateFromQuaternion(e.WorldRotation.Value) *
                            Matrix4x4.CreateTranslation(e.WorldPosition);
                var vertices = new Vector3[source.Length];
                for (var i = 0; i < source.Length; i++)
                    vertices[i] = Vector3.Transform(new Vector3(source[i].X, source[i].Y, source[i].Z), world);
                var indices = meshModel.Mesh.Indices.Span;
                physics.AddStaticMesh(vertices, indices, Vector3.Zero, Quaternion.Identity, surfaceTag: e.SurfaceTag);
                var signedIndices = new int[indices.Length];
                for (var i = 0; i < indices.Length; i++)
                    signedIndices[i] = checked((int)indices[i]);
                nav.AddTriangles(vertices, signedIndices);
            }
            else if (e.IsWalkable && e.MeshName is not null &&
                e.MeshName.Contains("Ramp", StringComparison.OrdinalIgnoreCase) &&
                e.AssetHash is not null && modelsByHash.TryGetValue(e.AssetHash, out var rampModel))
            {
                var width = sizeW.X;
                var horizLen = sizeW.Z;
                var rise = sizeW.Y;
                var slopeLen = MathF.Sqrt(horizLen * horizLen + rise * rise);
                var pitch = MathF.Atan2(rise, horizLen);
                var orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch);
                var slabCenter = centerW - new Vector3(0f, 0.2f * MathF.Cos(pitch), 0f);
                physics.AddStaticBox(new Vector3(width, 0.4f, slopeLen), slabCenter, orientation);

                var world = Matrix4x4.CreateScale(e.WorldScale) *
                            Matrix4x4.CreateFromQuaternion(e.WorldRotation.Value) *
                            Matrix4x4.CreateTranslation(e.WorldPosition);
                var verts = rampModel.Mesh.Vertices.Span;
                var idxs = rampModel.Mesh.Indices.Span;
                var worldVerts = new Vector3[verts.Length];
                for (var i = 0; i < verts.Length; i++)
                    worldVerts[i] = Vector3.Transform(new Vector3(verts[i].X, verts[i].Y, verts[i].Z), world);
                var intIdxs = new int[idxs.Length];
                for (var i = 0; i < idxs.Length; i++)
                    intIdxs[i] = checked((int)idxs[i]);
                nav.AddTriangles(worldVerts, intIdxs);
            }
            else
            {
                physics.AddStaticBox(Vector3.Max(sizeW, new Vector3(0.05f)), centerW);
                nav.AddBox(centerW, Vector3.Max(sizeW, new Vector3(0.05f)), Quaternion.Identity);
            }
        }

        var settings = new NavMeshBuildSettings
        {
            CellSize = 0.25f,
            CellHeight = 0.2f,
            AgentRadius = 0.4f,
            AgentHeight = 1.8f,
            AgentMaxClimb = 0.4f,
            AgentMaxSlopeDegrees = 45f,
            TileSize = 32
        };

        var navMesh = NavMeshWorld.BuildTiled(nav, in settings, maxObstacles: 16);
        return (physics, navMesh);
    }
}
