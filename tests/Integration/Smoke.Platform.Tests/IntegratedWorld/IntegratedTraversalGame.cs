using Smoke.Animation;
using Smoke.Assets;
using Smoke.Assets.World;
using Smoke.Navigation;
using Smoke.Physics;
using Smoke.World;
using System.Collections.Concurrent;
using System.Numerics;

namespace Smoke.Platform.Tests.IntegratedWorld;

internal enum ObstacleActivationMode
{
    None,
    CorridorGateSynced,
    CorridorGatePhysicalOnly,
    FullSealTemporary,
    FullSealPermanent
}

internal sealed class IntegratedTraversalOptions
{
    public required string CookedWorldDirectory { get; init; }
    public required string WorldIndexPath { get; init; }
    public int Seed { get; init; } = 1337;
    public int MaxResidentRegions { get; init; } = 2;
    public float EnterRadiusMeters { get; init; } = 6.0f;
    public float ExitRadiusMeters { get; init; } = 9.0f;
    public int MaxLoadRetries { get; init; } = 1;
    public int RetryCooldownUpdates { get; init; } = 4;
    public bool ExplicitRetryOnFailure { get; init; }
    public IReadOnlyDictionary<string, RegionLoadDirective>? LoadDirectives { get; init; }

    public ObstacleActivationMode ObstacleMode { get; init; } = ObstacleActivationMode.None;
    public float ObstacleTriggerWhenAgentZLessOrEqual { get; init; } = -1.5f;
    public int TemporaryUnblockAfterSteps { get; init; } = 60;

    public int InitialWaypointCapacity { get; init; } = 64;
    public bool AllowBufferExpansion { get; init; } = true;
    public int InitialMaxSearchNodes { get; init; } = NavMeshQuery.DefaultMaxSearchNodes;
    public int RetryMaxSearchNodes { get; init; } = NavMeshQuery.DefaultMaxSearchNodes;
    public int MaxReplans { get; init; } = 20;
    public int MaxUnreachableWaitSteps { get; init; } = 150;
    public int MaxLoadFailureWaitSteps { get; init; } = 60;
    public int PhysicalBlockDetectionSteps { get; init; } = 10;

    public bool PauseAnimationWhenBlocked { get; init; }
    public float AnimationTimeScale { get; init; } = 1.0f;

    /// <summary>Optional scripted retreat after a region starts loading (to test cancellation when no longer needed).</summary>
    public bool RetreatAfterRegionBStartsLoading { get; init; }
    public Vector3? OverrideInterestPositionAfterRetreat { get; init; }
}

internal sealed class TrackedCookedAsset : IDisposable
{
    private int _disposed;
    private readonly Action<string> _onDispose;

    public TrackedCookedAsset(string assetHash, StaticModelAsset model, Action<string> onDispose)
    {
        AssetHash = assetHash;
        Model = model;
        _onDispose = onDispose;
    }

    public string AssetHash { get; }
    public StaticModelAsset Model { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) > 0;

    public void Dispose()
    {
        if (Interlocked.Increment(ref _disposed) == 1)
            _onDispose(AssetHash);
    }
}

internal sealed class LoadedIntegratedRegion
{
    private int _disposed;
    private readonly Action<LoadedIntegratedRegion> _onDispose;

    public LoadedIntegratedRegion(
        CookedWorldRegion region,
        NavMeshTileSet tileSet,
        string[] sharedAssetHashes,
        ulong generation,
        Action<LoadedIntegratedRegion> onDispose)
    {
        Region = region;
        TileSet = tileSet;
        SharedAssetHashes = sharedAssetHashes;
        Generation = generation;
        _onDispose = onDispose;
    }

    public CookedWorldRegion Region { get; }
    public NavMeshTileSet TileSet { get; }
    public string[] SharedAssetHashes { get; }
    public ulong Generation { get; }
    public PhysicsStaticId[] ActiveStatics { get; set; } = [];
    public NavMeshTileHandle? NavTileHandle { get; set; }
    public bool IsPublished { get; set; }
    public bool IsDisposed => Volatile.Read(ref _disposed) > 0;

    public void Dispose()
    {
        if (Interlocked.Increment(ref _disposed) == 1)
            _onDispose(this);
    }
}

/// <summary>
/// Headless multi-system integration consumer combining real GLB cooked world streaming,
/// shared asset reference counting, Bepu PhysicsWorld + CharacterController, streaming NavMeshWorld + NavMeshQuery,
/// relative 3D RootMotionExtractor, and PoseInjectionHub animation events in a single fixed-step session.
/// </summary>
internal sealed class IntegratedTraversalGame : Game
{
    public const float CapsuleRadius = 0.40f;
    public const float CapsuleHeight = 1.80f;
    private static readonly Vector3 QueryHalfExtents = new(1.5f, 2.0f, 1.5f);

    private static readonly NavMeshBuildSettings NavSettings = new()
    {
        CellSize = 0.25f,
        CellHeight = 0.20f,
        AgentRadius = 0.40f,
        AgentHeight = 1.80f,
        AgentMaxClimb = 0.40f,
        AgentMaxSlopeDegrees = 45f,
        TileSize = 32
    };

    private readonly IntegratedTraversalOptions _options;
    private readonly DeterministicRegionLoadController _loadController;
    private readonly Dictionary<string, LoadedIntegratedRegion> _activeRegions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _assetLoadCounts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _assetDisposeCounts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _visitedRegions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unloadedRegions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _crossedZones = new(StringComparer.Ordinal);

    private CookedWorldIndex? _worldIndex;
    private WorldRegionDescriptor[] _regionDescriptors = [];
    private SharedAssetLeasePool<string, TrackedCookedAsset>? _sharedPool;
    private WorldRegionStreamer<LoadedIntegratedRegion>? _streamer;
    private PhysicsWorld? _physics;
    private CharacterController? _character;
    private NavMeshWorld? _navMesh;
    private NavMeshQuery? _navQuery;
    private int _lastNavStructureVersion = -1;

    private Skeleton? _skeleton;
    private AnimationClip? _walkClip;
    private AnimationEventTrack? _eventTrack;
    private PoseInjectionHub? _poseHub;
    private JointTransform[] _poseBuffer = [];
    private readonly PoseActionEvent[] _eventScratch = new PoseActionEvent[16];
    private float _clipTime;
    private float _yawRadians = MathF.PI; // Facing -Z initially
    private int _clipCycleCount;

    private bool _streamingInitialized;
    private bool _characterSpawned;
    private Vector3 _spawnPosition;
    private Vector3 _finalGoalPosition;
    private bool _hasFinalGoal;

    private Vector3[] _waypoints = [];
    private int _waypointCount;
    private int _waypointIndex;
    private Vector3 _plannedTarget;
    private bool _planTargetsFinalGoal;
    private bool _regionTopologyDirty;

    private PhysicsStaticId _dynamicGateStatic;
    private NavMeshObstacleId _dynamicGateNavObstacle;
    private bool _dynamicGatePhysicsClosed;
    private bool _dynamicGateNavAdded;
    private bool _dynamicGateNavCommitted;
    private Vector3 _dynamicGateCenter;
    private Vector3 _dynamicGateSize;

    private PhysicsStaticId _fullSealStatic;
    private NavMeshObstacleId _fullSealNavObstacle;
    private bool _fullSealActive;
    private bool _fullSealRemoved;
    private int _fullSealActivatedStep = -1;
    private bool _navObstacleUpdatePending;

    private int _consecutiveBlockedSteps;
    private bool _animationPausedDueToBlock;
    private int _unreachableWaitSteps;
    private int _loadFailureWaitSteps;
    private int _replanCooldownSteps;
    private bool _retreatTriggered;
    private Vector3 _lastProgressAnchor;
    private double _observedSpatialProgress;
    private bool _streamingDisposed;

    public IntegratedTraversalGame(IntegratedTraversalOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _loadController = new DeterministicRegionLoadController(options.LoadDirectives);
    }

    public IntegratedDiagnosticsLog Diagnostics { get; } = new();
    public int FixedStepCount { get; private set; }
    public Vector3 AgentPosition => _character?.State.Position ?? Vector3.Zero;
    public float AgentYawRadians => _yawRadians;
    public bool IsAgentGrounded => _character?.State.IsGrounded ?? false;
    public string CurrentRegionId { get; private set; } = IntegratedGlbWorldFactory.RegionA;
    public double ObservedSpatialProgress => _observedSpatialProgress;
    public NavMeshPathResult LastPlanResult { get; private set; }
    public int PlanQueryCount { get; private set; }
    public int ReplanCount { get; private set; }
    public int ClipCycleCount => _clipCycleCount;
    public int BoundaryWaitSteps { get; private set; }
    public int BlockedRefusalSteps { get; private set; }
    public int PhysicalBlockDiscoveryCount { get; private set; }
    public float MaxSingleStepDisplacement { get; private set; }
    public float MaxAcceptedToRequestedRatio { get; private set; }
    public float MinObservedElevationY { get; private set; } = float.PositiveInfinity;
    public float MaxObservedElevationY { get; private set; } = float.NegativeInfinity;
    public bool ReachedGoal { get; private set; }
    public bool TerminatedWithFailure { get; private set; }
    public string TerminationReason { get; private set; } = "running";
    public bool IsTerminal => ReachedGoal || TerminatedWithFailure;
    public bool InvariantViolated { get; private set; }
    public string? InvariantViolationMessage { get; private set; }
    public bool SawRegionBLoadingWhileWaiting { get; private set; }
    public bool SawRegionAUnloadedWhileRegionBResident { get; private set; }
    public bool SawRegionANavMeshGoneAfterUnload { get; private set; }
    public bool SharedAssetAliveAfterRegionAUnload { get; private set; }
    public bool SawBufferExpansion { get; private set; }
    public bool SawIterationBudgetExhausted { get; private set; }
    public bool SawTemporaryBlockageRecovered { get; private set; }
    public bool SawLoadFailureRecovered { get; private set; }
    public bool SawRetreatCancellation { get; private set; }
    public int PendingLoadCount => _loadController.PendingLoadCount;

    public IReadOnlyCollection<string> VisitedRegions => _visitedRegions;
    public IReadOnlyCollection<string> UnloadedRegions => _unloadedRegions;
    public IReadOnlyCollection<string> CrossedZones => _crossedZones;
    public WorldRegionStreamerStats StreamerStats => _streamer?.Stats ?? default;
    public int ActiveSharedAssetCount => _sharedPool?.ActiveResourceCount ?? 0;
    public int TotalSharedAssetDisposals => _sharedPool?.TotalDisposals ?? 0;
    public int TotalSharedAssetLoads => _sharedPool?.TotalLoads ?? 0;

    public bool IsRegionResident(string regionId) => _streamer?.IsResident(regionId) ?? false;
    public WorldRegionState GetRegionState(string regionId) => _streamer?.GetState(regionId) ?? WorldRegionState.Unloaded;
    public int GetAssetLoadCount(string assetHash) => _assetLoadCounts.TryGetValue(assetHash, out var c) ? c : 0;
    public int GetAssetDisposeCount(string assetHash) => _assetDisposeCounts.TryGetValue(assetHash, out var c) ? c : 0;

    public string? FindSharedPillarHash()
    {
        if (_worldIndex is null) return null;
        var a = _worldIndex.FindRegion(IntegratedGlbWorldFactory.RegionA);
        var b = _worldIndex.FindRegion(IntegratedGlbWorldFactory.RegionB);
        if (a is null || b is null) return null;
        return a.SharedAssetHashes.Intersect(b.SharedAssetHashes, StringComparer.Ordinal).FirstOrDefault();
    }

    public string? FindRegionCExclusiveAssetHash()
    {
        if (_worldIndex is null) return null;
        var a = _worldIndex.FindRegion(IntegratedGlbWorldFactory.RegionA);
        var b = _worldIndex.FindRegion(IntegratedGlbWorldFactory.RegionB);
        var c = _worldIndex.FindRegion(IntegratedGlbWorldFactory.RegionC);
        if (a is null || b is null || c is null) return null;
        var ab = new HashSet<string>(a.SharedAssetHashes.Concat(b.SharedAssetHashes), StringComparer.Ordinal);
        return c.SharedAssetHashes.FirstOrDefault(h => !ab.Contains(h));
    }

    protected override void Load()
    {
        _worldIndex = CookedWorldIndex.Load(_options.WorldIndexPath);
        _regionDescriptors = _worldIndex.Regions
            .Select(r => new WorldRegionDescriptor(
                r.RegionId,
                r.BoundsMin,
                r.BoundsMax,
                r.EstimatedCpuBytes,
                r.SharedAssetHashes))
            .ToArray();

        _physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1, deterministic: true);
        _navMesh = NavMeshWorld.CreateStreaming(
            IntegratedGlbWorldFactory.TileGridOriginXZ,
            in NavSettings,
            maxResidentTiles: 64,
            maxObstacles: 16);
        _navQuery = _navMesh.CreateQuery();
        _navQuery.MaxSearchNodes = _options.InitialMaxSearchNodes;

        _waypoints = new Vector3[Math.Max(1, _options.InitialWaypointCapacity)];

        CreateSyntheticRootMotionRig();
    }

    private void CreateSyntheticRootMotionRig()
    {
        var restPose = new[] { JointTransform.Identity };
        var invBind = new[] { Matrix4x4.Identity };
        var rootParents = new[] { Matrix4x4.Identity };
        _skeleton = new Skeleton(["Root"], [-1], restPose, invBind, rootParents);

        // 0.5 s walk cycle: +2.0 m along +Z (4.0 m/s) with subtle 3D vertical stride and smooth yaw oscillation.
        var times = new[] { 0f, 0.25f, 0.50f };
        var translations = new[]
        {
            new Vector4(0f, 0.00f, 0.0f, 0f),
            new Vector4(0f, 0.04f, 1.0f, 0f),
            new Vector4(0f, 0.00f, 2.0f, 0f)
        };
        var q0 = Quaternion.Identity;
        var qMid = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.02f);
        var rotations = new[]
        {
            new Vector4(q0.X, q0.Y, q0.Z, q0.W),
            new Vector4(qMid.X, qMid.Y, qMid.Z, qMid.W),
            new Vector4(q0.X, q0.Y, q0.Z, q0.W)
        };

        var transTrack = new AnimationTrack(0, AnimationPath.Translation, AnimationInterpolation.Linear, times, translations);
        var rotTrack = new AnimationTrack(0, AnimationPath.Rotation, AnimationInterpolation.Linear, times, rotations);
        _walkClip = new AnimationClip("IntegratedWalkCycle", 1, [transTrack, rotTrack]);

        _eventTrack = new AnimationEventTrack(
        [
            new AnimationEvent(0.02f, "cycle_start"),
            new AnimationEvent(0.25f, "foot_mid"),
            new AnimationEvent(0.48f, "cycle_end")
        ]);

        _poseHub = new PoseInjectionHub(1);
        _poseBuffer = [JointTransform.Identity];
        var actionSpec = new PoseActionSpec(
            Name: "WalkCycle",
            Clip: _walkClip,
            Site: PoseInjectionSite.BaseLocomotion,
            BlendInSeconds: 0f,
            BlendOutSeconds: 0f,
            Loops: true,
            Events: _eventTrack);
        _poseHub.TryInject(in actionSpec);
    }

    private void InitializeStreamingOnOwnerThread()
    {
        if (_streamingInitialized || _worldIndex is null)
            return;
        _streamingInitialized = true;

        _sharedPool = new SharedAssetLeasePool<string, TrackedCookedAsset>(
            load: (assetHash, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var entry = _worldIndex.FindSharedAsset(assetHash)
                    ?? throw new InvalidDataException($"Unknown shared asset hash '{assetHash}'.");
                var path = _worldIndex.ResolveSafePath(_options.CookedWorldDirectory, entry.AssetRelativePath);
                var model = StaticModelAsset.LoadCooked(path);
                _assetLoadCounts.AddOrUpdate(assetHash, 1, static (_, c) => c + 1);
                return Task.FromResult(new TrackedCookedAsset(
                    assetHash,
                    model,
                    h => _assetDisposeCounts.AddOrUpdate(h, 1, static (_, c) => c + 1)));
            },
            comparer: StringComparer.Ordinal);

        _streamer = new WorldRegionStreamer<LoadedIntegratedRegion>(
            _regionDescriptors,
            loadAsync: (desc, gen, ct) => _loadController.GateLoadAsync(
                desc.RegionId,
                gen,
                FixedStepCount,
                innerCt => LoadRegionPayloadAsync(desc, gen, innerCt),
                ct),
            publishOnOwnerThread: PublishRegionOnOwnerThread,
            unpublishOnOwnerThread: UnpublishRegionOnOwnerThread,
            disposePayload: payload => payload.Dispose(),
            options: new WorldRegionStreamerOptions
            {
                MaxResidentRegions = _options.MaxResidentRegions,
                MaxConcurrentLoads = 2,
                MaxPublishPerUpdate = 1,
                EnterRadiusMeters = _options.EnterRadiusMeters,
                ExitRadiusMeters = _options.ExitRadiusMeters,
                MaxRetries = _options.MaxLoadRetries,
                RetryCooldownUpdates = _options.RetryCooldownUpdates,
                EnforceStrictThreadAffinity = true
            });

        // Initial interest at Region A's spawn location (0, 0, 12) — only Region A is within EnterRadiusMeters.
        var initialInterest = new Vector3(0f, 0f, 12f);
        _streamer.Update(initialInterest);
        _loadController.Pump(FixedStepCount);
        _streamer.Update(initialInterest);

        if (_activeRegions.TryGetValue(IntegratedGlbWorldFactory.RegionA, out var regionA))
        {
            var spawnEntity = regionA.Region.FindBySemanticId(IntegratedGlbWorldFactory.IdSpawn)
                ?? throw new InvalidDataException($"Spawn '{IntegratedGlbWorldFactory.IdSpawn}' missing in Region A.");
            _spawnPosition = spawnEntity.WorldPosition;
            _character = new CharacterController(_physics!, new CharacterControllerSettings
            {
                Radius = CapsuleRadius,
                Height = CapsuleHeight,
                MaxStepHeight = 0.35f,
                MaxSlopeDegrees = 45f
            }, _spawnPosition);
            _characterSpawned = true;
            _lastProgressAnchor = _spawnPosition;
            _visitedRegions.Add(IntegratedGlbWorldFactory.RegionA);
            _crossedZones.Add("region_a:spawn");
        }
    }

    private async Task<LoadedIntegratedRegion> LoadRegionPayloadAsync(
        WorldRegionDescriptor desc,
        ulong generation,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var regionEntry = _worldIndex!.FindRegion(desc.RegionId)
            ?? throw new InvalidDataException($"Region '{desc.RegionId}' not found in index.");
        var regionPath = _worldIndex.ResolveSafePath(_options.CookedWorldDirectory, regionEntry.PayloadRelativePath);
        var cookedRegion = CookedWorldRegion.Load(regionPath);

        await _sharedPool!.AcquireAllAsync(regionEntry.SharedAssetHashes, ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var tileSet = BakeRegionNavTiles(cookedRegion);
            return new LoadedIntegratedRegion(
                cookedRegion,
                tileSet,
                regionEntry.SharedAssetHashes,
                generation,
                payload =>
                {
                    foreach (var hash in payload.SharedAssetHashes)
                        _sharedPool.Release(hash);
                    Diagnostics.StreamingEvents.Add(new StreamingLifecycleRecord(
                        FixedStepCount,
                        payload.Region.RegionId,
                        "disposed",
                        WorldRegionState.Unloaded,
                        _activeRegions.Count,
                        _sharedPool.ActiveResourceCount));
                });
        }
        catch
        {
            foreach (var hash in regionEntry.SharedAssetHashes)
                _sharedPool.Release(hash);
            throw;
        }
    }

    private static NavMeshTileSet BakeRegionNavTiles(CookedWorldRegion region)
    {
        var navGeom = new NavMeshGeometryBuilder();
        foreach (var entity in region.Entities)
        {
            if (entity.HasCollision)
            {
                var min = (Vector3)entity.WorldBoundsMin;
                var max = (Vector3)entity.WorldBoundsMax;
                var size = Vector3.Max(max - min, new Vector3(0.05f));
                var center = (min + max) * 0.5f;

                if (IsRampEntity(entity))
                {
                    AddRampTriangles(navGeom, min, max);
                }
                else
                {
                    navGeom.AddBox(center, size, Quaternion.Identity);
                }
            }
            else if (string.Equals(entity.Role, "portal", StringComparison.Ordinal))
            {
                // Seam apron extending across the portal plane so Recast border erosion sees continuity;
                // FixedBoundsGeometry clips baked tiles strictly to this region's tile bounds.
                var p = (Vector3)entity.WorldPosition;
                navGeom.AddBox(new Vector3(0f, p.Y - 0.5f, p.Z), new Vector3(20f, 1.0f, 3.0f), Quaternion.Identity);
            }
        }

        var minXZ = new Vector2(region.BoundsMin.X, region.BoundsMin.Z);
        var sizeXZ = new Vector2(region.BoundsMax.X - region.BoundsMin.X, region.BoundsMax.Z - region.BoundsMin.Z);
        return NavMeshWorld.BakeTiles(navGeom, in NavSettings, IntegratedGlbWorldFactory.TileGridOriginXZ, minXZ, sizeXZ);
    }

    private void PublishRegionOnOwnerThread(WorldRegionDescriptor desc, LoadedIntegratedRegion payload)
    {
        var statics = new List<PhysicsStaticId>();
        foreach (var entity in payload.Region.Entities)
        {
            var min = (Vector3)entity.WorldBoundsMin;
            var max = (Vector3)entity.WorldBoundsMax;
            var size = Vector3.Max(max - min, new Vector3(0.05f));
            var center = (min + max) * 0.5f;

            if (string.Equals(entity.SemanticId, IntegratedGlbWorldFactory.IdCorridorGate, StringComparison.Ordinal))
            {
                _dynamicGateCenter = center;
                _dynamicGateSize = size;
            }

            if (string.Equals(entity.SemanticId, IntegratedGlbWorldFactory.IdSanctuaryGoal, StringComparison.Ordinal))
            {
                _finalGoalPosition = entity.WorldPosition;
                _hasFinalGoal = true;
            }

            if (!entity.HasCollision)
                continue;

            if (IsRampEntity(entity))
            {
                var width = size.X;
                var horizLen = size.Z;
                var rise = size.Y;
                var slopeLen = MathF.Sqrt(horizLen * horizLen + rise * rise);
                var pitch = MathF.Atan2(rise, horizLen);
                var orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch);
                var topCenter = new Vector3(center.X, (min.Y + max.Y) * 0.5f, (min.Z + max.Z) * 0.5f);
                var rotatedNormal = Vector3.Transform(Vector3.UnitY, orientation);
                var slabCenter = topCenter - rotatedNormal * 0.20f;
                statics.Add(_physics!.AddStaticBox(new Vector3(width, 0.40f, slopeLen), slabCenter, orientation));
            }
            else
            {
                statics.Add(_physics!.AddStaticBox(size, center));
            }
        }

        payload.ActiveStatics = [.. statics];
        payload.NavTileHandle = _navMesh!.AddTiles(payload.TileSet);
        while (_navMesh.PumpTileBuilds(32) > 0) { }
        EnsureQueryPrewarmed();

        payload.IsPublished = true;
        _activeRegions[desc.RegionId] = payload;
        _regionTopologyDirty = true;

        Diagnostics.StreamingEvents.Add(new StreamingLifecycleRecord(
            FixedStepCount,
            desc.RegionId,
            "published",
            WorldRegionState.Resident,
            _activeRegions.Count,
            _sharedPool!.ActiveResourceCount));
    }

    private void UnpublishRegionOnOwnerThread(WorldRegionDescriptor desc, LoadedIntegratedRegion payload)
    {
        if (payload.ActiveStatics.Length > 0)
        {
            _physics!.RemoveStatics(payload.ActiveStatics);
            payload.ActiveStatics = [];
        }

        if (payload.NavTileHandle is not null)
        {
            _navMesh!.RemoveTiles(payload.NavTileHandle);
            payload.NavTileHandle = null;
            EnsureQueryPrewarmed();
        }

        if (string.Equals(desc.RegionId, IntegratedGlbWorldFactory.RegionB, StringComparison.Ordinal))
        {
            if (_dynamicGateStatic.IsValid)
            {
                _physics!.RemoveStatic(_dynamicGateStatic);
                _dynamicGateStatic = default;
            }
            if (_dynamicGateNavObstacle.IsValid)
            {
                _navMesh!.RemoveObstacle(_dynamicGateNavObstacle);
                _dynamicGateNavObstacle = default;
            }
            if (_fullSealStatic.IsValid)
            {
                _physics!.RemoveStatic(_fullSealStatic);
                _fullSealStatic = default;
            }
            if (_fullSealNavObstacle.IsValid)
            {
                _navMesh!.RemoveObstacle(_fullSealNavObstacle);
                _fullSealNavObstacle = default;
            }
        }

        payload.IsPublished = false;
        _activeRegions.Remove(desc.RegionId);
        _unloadedRegions.Add(desc.RegionId);
        _regionTopologyDirty = true;

        if (string.Equals(desc.RegionId, IntegratedGlbWorldFactory.RegionA, StringComparison.Ordinal) &&
            _activeRegions.ContainsKey(IntegratedGlbWorldFactory.RegionB))
        {
            SawRegionAUnloadedWhileRegionBResident = true;
            var sharedHash = FindSharedPillarHash();
            if (sharedHash is not null && GetAssetDisposeCount(sharedHash) == 0)
                SharedAssetAliveAfterRegionAUnload = true;
            if (_navQuery is not null && !_navQuery.TryFindNearestPoint(_spawnPosition, new Vector3(1.0f, 1.0f, 1.0f), out _))
                SawRegionANavMeshGoneAfterUnload = true;
        }

        Diagnostics.StreamingEvents.Add(new StreamingLifecycleRecord(
            FixedStepCount,
            desc.RegionId,
            "unpublished",
            WorldRegionState.Unloaded,
            _activeRegions.Count,
            _sharedPool!.ActiveResourceCount));
    }

    protected override void Update(float deltaTime)
    {
        FixedStepCount++;
        if (!_streamingInitialized)
            InitializeStreamingOnOwnerThread();

        if (_streamer is null || _physics is null || _navMesh is null || _navQuery is null || _character is null || !_characterSpawned)
            return;

        if (IsTerminal)
            return;

        string? stepInvalidation = null;
        string? stepObstacleEvent = null;
        string? stepStreamingEvent = null;
        string? stepAnimEvents = null;

        var posBefore = _character.State.Position;
        if (!IsFinite(posBefore) || !float.IsFinite(_yawRadians))
        {
            RecordInvariantViolation($"Non-finite agent transform at step {FixedStepCount}: pos={posBefore}, yaw={_yawRadians}.");
            return;
        }

        // 1. Pump deterministic load controller and update WorldRegionStreamer
        _loadController.Pump(FixedStepCount);

        var interestPos = posBefore;
        if (_options.RetreatAfterRegionBStartsLoading &&
            !_retreatTriggered &&
            _streamer.GetState(IntegratedGlbWorldFactory.RegionB) == WorldRegionState.Loading)
        {
            _retreatTriggered = true;
            stepStreamingEvent = "retreat_triggered";
        }
        if (_retreatTriggered && _options.OverrideInterestPositionAfterRetreat is { } retreatPos)
        {
            interestPos = retreatPos;
        }

        var prevCancellations = _streamer.Stats.CancellationCount;
        var prevFailures = _streamer.Stats.LoadFailureCount;
        _streamer.Update(interestPos);

        if (_streamer.Stats.CancellationCount > prevCancellations && _retreatTriggered)
        {
            SawRetreatCancellation = true;
            stepStreamingEvent = "load_canceled_after_retreat";
        }

        // Handle region load failure policy
        var nextNeededRegion = DetermineNextNeededRegion(posBefore);
        if (nextNeededRegion is not null)
        {
            var nextState = _streamer.GetState(nextNeededRegion);
            if (nextState == WorldRegionState.Failed)
            {
                _loadFailureWaitSteps++;
                if (_options.ExplicitRetryOnFailure && _loadFailureWaitSteps == 2)
                {
                    _streamer.RequestRetry(nextNeededRegion);
                    stepStreamingEvent = $"explicit_retry:{nextNeededRegion}";
                }
                else if (_loadFailureWaitSteps >= _options.MaxLoadFailureWaitSteps)
                {
                    TerminatedWithFailure = true;
                    TerminationReason = $"region_load_failed:{nextNeededRegion}";
                    RecordStepDiagnostic(posBefore, Vector3.Zero, Vector3.Zero, null, null, TerminationReason, null);
                    return;
                }
            }
            else if (nextState == WorldRegionState.Resident && prevFailures > 0 && _loadFailureWaitSteps > 0)
            {
                SawLoadFailureRecovered = true;
                _loadFailureWaitSteps = 0;
            }
        }

        // 2. Evaluate scheduled dynamic obstacles in Region B
        stepObstacleEvent = UpdateScheduledObstacles(posBefore);

        // 3. Pump dynamic obstacle NavMesh rebuilds until committed
        if (_navObstacleUpdatePending)
        {
            if (_navMesh.UpdateDynamicObstacles(maxUpdates: 8))
            {
                _navObstacleUpdatePending = false;
                if (_dynamicGateNavAdded && !_dynamicGateNavCommitted)
                    _dynamicGateNavCommitted = true;

                stepObstacleEvent ??= "nav_obstacle_committed";
                Diagnostics.ObstacleEvents.Add(new ObstacleLifecycleRecord(
                    FixedStepCount,
                    _fullSealActive ? IntegratedGlbWorldFactory.IdCorridorFullSeal : IntegratedGlbWorldFactory.IdCorridorGate,
                    "nav_committed",
                    _fullSealActive ? new Vector3(0f, 1.5f, -10.8f) : _dynamicGateCenter,
                    _fullSealActive ? new Vector3(20f, 3.0f, 1.2f) : _dynamicGateSize));

                stepInvalidation = "dynamic_obstacle_committed";
                Replan(posBefore, stepInvalidation);
            }
        }

        // 4. Plan / replan on topology change or initial step
        if (_replanCooldownSteps > 0)
            _replanCooldownSteps--;

        if (_regionTopologyDirty || PlanQueryCount == 0)
        {
            var reason = PlanQueryCount == 0 ? "initial_plan" : "region_topology_changed";
            _regionTopologyDirty = false;
            stepInvalidation ??= reason;
            Replan(posBefore, reason);
            if (IsTerminal)
                return;
        }

        // 5. Check boundary residency safety: never step into an unloaded region!
        var waitingAtBoundary = IsWaitingAtUnloadedBoundary(posBefore, out var waitingRegionId);
        if (waitingAtBoundary)
        {
            BoundaryWaitSteps++;
            if (string.Equals(waitingRegionId, IntegratedGlbWorldFactory.RegionB, StringComparison.Ordinal) &&
                _streamer.GetState(IntegratedGlbWorldFactory.RegionB) == WorldRegionState.Loading)
            {
                SawRegionBLoadingWhileWaiting = true;
            }

            _character.Step(new CharacterInput(Vector2.Zero, false), deltaTime);
            _physics.Step(deltaTime);
            var afterWait = _character.State.Position;
            UpdateObservedMetrics(posBefore, afterWait);
            RecordStepDiagnostic(afterWait, Vector3.Zero, afterWait - posBefore, stepInvalidation, stepObstacleEvent, $"waiting_boundary:{waitingRegionId}", null);
            return;
        }

        // 6. If current plan is blocked/partial/no-path while targeting final goal, wait finitely without spamming queries
        if (LastPlanResult.Status is NavMeshPathStatus.NoPath or NavMeshPathStatus.Partial &&
            !LastPlanResult.DestinationBufferTooSmall &&
            !LastPlanResult.IterationBudgetExhausted &&
            _planTargetsFinalGoal &&
            !_navObstacleUpdatePending &&
            (_fullSealActive || LastPlanResult.IsCorridorPartial))
        {
            _unreachableWaitSteps++;
            if (_unreachableWaitSteps >= _options.MaxUnreachableWaitSteps)
            {
                TerminatedWithFailure = true;
                TerminationReason = "permanently_unreachable";
                RecordStepDiagnostic(posBefore, Vector3.Zero, Vector3.Zero, "unreachable_budget_exhausted", stepObstacleEvent, stepStreamingEvent, null);
                return;
            }

            // Hold position safely while blocked
            _character.Step(new CharacterInput(Vector2.Zero, false), deltaTime);
            _physics.Step(deltaTime);
            var afterHold = _character.State.Position;
            UpdateObservedMetrics(posBefore, afterHold);
            RecordStepDiagnostic(afterHold, Vector3.Zero, afterHold - posBefore, stepInvalidation, stepObstacleEvent, stepStreamingEvent, null);
            return;
        }

        // 7. Follow planned waypoints using relative 3D Root Motion + CharacterController
        var worldRequestedDelta = Vector3.Zero;
        var hasMoveIntent = TryGetWaypointDirection(posBefore, out var desiredDirXZ);

        if (hasMoveIntent)
        {
            // Rotate yaw smoothly toward planned direction
            var targetYaw = MathF.Atan2(desiredDirXZ.X, desiredDirXZ.Y);
            _yawRadians = MoveAngleToward(_yawRadians, targetYaw, maxStepRadians: 10.0f * deltaTime);

            var shouldAdvanceAnim = !(_options.PauseAnimationWhenBlocked && _animationPausedDueToBlock);
            if (shouldAdvanceAnim)
            {
                var animDt = deltaTime * _options.AnimationTimeScale;
                var clipBefore = _clipTime;
                var rmDelta = RootMotionExtractor.SampleRelativeAdvance(
                    _skeleton!,
                    _walkClip!,
                    rootJointIndex: 0,
                    startTime: _clipTime,
                    deltaTime: animDt,
                    loop: true,
                    out var nextClipTime);

                if (nextClipTime < clipBefore || animDt >= _walkClip!.Duration)
                    _clipCycleCount++;
                _clipTime = nextClipTime;

                // Collect animation events via real PoseInjectionHub
                var evCount = _poseHub!.StepAndApply(
                    _skeleton!,
                    animDt,
                    posBefore,
                    _yawRadians,
                    _poseBuffer,
                    _eventScratch,
                    out _,
                    out _);

                if (evCount > 0)
                {
                    var names = new List<string>(evCount);
                    for (var i = 0; i < evCount; i++)
                    {
                        Diagnostics.AnimationEvents.Add(new AnimationEventOccurrence(
                            FixedStepCount,
                            clipBefore,
                            nextClipTime,
                            _eventScratch[i].EventName,
                            _eventScratch[i].EventTimeSeconds));
                        names.Add(_eventScratch[i].EventName);
                    }
                    stepAnimEvents = string.Join(',', names);
                }

                // Transform relative root motion into world space using current yaw (applied ONCE, zero extra steering!)
                worldRequestedDelta = Vector3.Transform(
                    rmDelta.TranslationDelta,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, _yawRadians));
                _yawRadians = WrapAngle(_yawRadians + rmDelta.YawDeltaRadians);
            }
        }

        var desiredHorizVel = hasMoveIntent
            ? new Vector2(worldRequestedDelta.X / deltaTime, worldRequestedDelta.Z / deltaTime)
            : Vector2.Zero;

        _character.Step(new CharacterInput(desiredHorizVel, false), deltaTime);
        _physics.Step(deltaTime);

        var posAfter = _character.State.Position;
        var acceptedDelta = posAfter - posBefore;

        // Verify invariants after physics resolution
        VerifyStepInvariants(posBefore, posAfter, worldRequestedDelta, acceptedDelta);
        UpdateObservedMetrics(posBefore, posAfter);

        // 8. Detect physical blockage (collision refusal) and publish to NavMesh if discovered
        var reqHoriz = new Vector2(worldRequestedDelta.X, worldRequestedDelta.Z).Length();
        var accHoriz = new Vector2(acceptedDelta.X, acceptedDelta.Z).Length();
        var isRefusedThisStep = hasMoveIntent && reqHoriz > 0.02f && accHoriz < 0.008f;
        if (isRefusedThisStep || (_options.PauseAnimationWhenBlocked && _animationPausedDueToBlock))
        {
            if (isRefusedThisStep)
                BlockedRefusalSteps++;
            _consecutiveBlockedSteps++;
            if (_options.PauseAnimationWhenBlocked && _consecutiveBlockedSteps >= 2)
                _animationPausedDueToBlock = true;

            if (_consecutiveBlockedSteps >= _options.PhysicalBlockDetectionSteps && !_navObstacleUpdatePending)
            {
                _consecutiveBlockedSteps = 0;
                _animationPausedDueToBlock = false;
                var discovered = TryDiscoverAndPublishPhysicalObstacle(posAfter);
                if (discovered)
                {
                    PhysicalBlockDiscoveryCount++;
                    stepObstacleEvent = "physical_obstacle_discovered_and_published";
                }
                else if (_replanCooldownSteps == 0)
                {
                    stepInvalidation = "physical_block_replan";
                    Replan(posAfter, stepInvalidation);
                    _replanCooldownSteps = 15;
                }
            }
        }
        else
        {
            _consecutiveBlockedSteps = 0;
            _animationPausedDueToBlock = false;
        }

        // 9. Check 3D goal arrival
        if (_hasFinalGoal && IsAtPosition3D(posAfter, _finalGoalPosition, horizTol: 0.90f, vertTol: 0.55f))
        {
            ReachedGoal = true;
            TerminationReason = "reached_goal";
        }

        RecordStepDiagnostic(posAfter, worldRequestedDelta, acceptedDelta, stepInvalidation, stepObstacleEvent, stepStreamingEvent, stepAnimEvents);
    }

    private string? UpdateScheduledObstacles(Vector3 agentPos)
    {
        if (!_activeRegions.ContainsKey(IntegratedGlbWorldFactory.RegionB))
            return null;

        switch (_options.ObstacleMode)
        {
            case ObstacleActivationMode.CorridorGateSynced:
            case ObstacleActivationMode.CorridorGatePhysicalOnly:
                if (!_dynamicGatePhysicsClosed && agentPos.Z <= _options.ObstacleTriggerWhenAgentZLessOrEqual)
                {
                    _dynamicGatePhysicsClosed = true;
                    _dynamicGateStatic = _physics!.AddStaticBox(_dynamicGateSize, _dynamicGateCenter);
                    Diagnostics.ObstacleEvents.Add(new ObstacleLifecycleRecord(
                        FixedStepCount,
                        IntegratedGlbWorldFactory.IdCorridorGate,
                        "physics_closed",
                        _dynamicGateCenter,
                        _dynamicGateSize));

                    if (_options.ObstacleMode == ObstacleActivationMode.CorridorGateSynced)
                    {
                        _dynamicGateNavObstacle = _navMesh!.AddBoxObstacle(_dynamicGateCenter, _dynamicGateSize * 0.5f);
                        _dynamicGateNavAdded = true;
                        _navObstacleUpdatePending = true;
                        Diagnostics.ObstacleEvents.Add(new ObstacleLifecycleRecord(
                            FixedStepCount,
                            IntegratedGlbWorldFactory.IdCorridorGate,
                            "nav_published_immediate",
                            _dynamicGateCenter,
                            _dynamicGateSize));
                        return "gate_closed_synced";
                    }

                    return "gate_closed_physical_only";
                }
                break;

            case ObstacleActivationMode.FullSealTemporary:
            case ObstacleActivationMode.FullSealPermanent:
                if (!_fullSealActive && !_fullSealRemoved && agentPos.Z <= _options.ObstacleTriggerWhenAgentZLessOrEqual)
                {
                    var sealCenter = new Vector3(0f, 1.5f, -10.8f);
                    var sealSize = new Vector3(20.0f, 3.0f, 1.2f);
                    _fullSealActive = true;
                    _fullSealActivatedStep = FixedStepCount;
                    _fullSealStatic = _physics!.AddStaticBox(sealSize, sealCenter);
                    _fullSealNavObstacle = _navMesh!.AddBoxObstacle(sealCenter, sealSize * 0.5f);
                    _navObstacleUpdatePending = true;
                    Diagnostics.ObstacleEvents.Add(new ObstacleLifecycleRecord(
                        FixedStepCount,
                        IntegratedGlbWorldFactory.IdCorridorFullSeal,
                        "full_seal_closed",
                        sealCenter,
                        sealSize));
                    return "full_seal_closed";
                }

                if (_options.ObstacleMode == ObstacleActivationMode.FullSealTemporary &&
                    _fullSealActive &&
                    !_fullSealRemoved &&
                    FixedStepCount >= _fullSealActivatedStep + _options.TemporaryUnblockAfterSteps)
                {
                    _fullSealActive = false;
                    _fullSealRemoved = true;
                    if (_fullSealStatic.IsValid)
                    {
                        _physics!.RemoveStatic(_fullSealStatic);
                        _fullSealStatic = default;
                    }
                    if (_fullSealNavObstacle.IsValid)
                    {
                        _navMesh!.RemoveObstacle(_fullSealNavObstacle);
                        _fullSealNavObstacle = default;
                    }
                    _navObstacleUpdatePending = true;
                    _unreachableWaitSteps = 0;
                    SawTemporaryBlockageRecovered = true;
                    Diagnostics.ObstacleEvents.Add(new ObstacleLifecycleRecord(
                        FixedStepCount,
                        IntegratedGlbWorldFactory.IdCorridorFullSeal,
                        "full_seal_removed",
                        new Vector3(0f, 1.5f, -10.8f),
                        new Vector3(20.0f, 3.0f, 1.2f)));
                    return "full_seal_removed";
                }
                break;
        }

        return null;
    }

    private bool TryDiscoverAndPublishPhysicalObstacle(Vector3 agentPos)
    {
        var forward = new Vector3(MathF.Sin(_yawRadians), 0f, MathF.Cos(_yawRadians));
        if (!_character!.TryGetPathObstacle(agentPos, agentPos + forward * 1.35f, out var hitBounds))
            return false;

        var center = (hitBounds.Min + hitBounds.Max) * 0.5f;
        var size = hitBounds.Max - hitBounds.Min;

        // If this matches the un-published dynamic gate, publish it to NavMeshWorld
        if (_dynamicGatePhysicsClosed && !_dynamicGateNavAdded &&
            Vector3.Distance(center, _dynamicGateCenter) < 2.0f)
        {
            _dynamicGateNavObstacle = _navMesh!.AddBoxObstacle(_dynamicGateCenter, _dynamicGateSize * 0.5f + new Vector3(0.05f));
            _dynamicGateNavAdded = true;
            _navObstacleUpdatePending = true;
            Diagnostics.ObstacleEvents.Add(new ObstacleLifecycleRecord(
                FixedStepCount,
                IntegratedGlbWorldFactory.IdCorridorGate,
                "discovered_physically_and_published",
                _dynamicGateCenter,
                _dynamicGateSize));
            return true;
        }

        // Generic discovered obstacle fallback
        _navMesh!.AddBoxObstacle(center, size * 0.5f + new Vector3(0.05f));
        _navObstacleUpdatePending = true;
        Diagnostics.ObstacleEvents.Add(new ObstacleLifecycleRecord(
            FixedStepCount,
            "discovered.unknown",
            "discovered_physically_and_published",
            center,
            size));
        return true;
    }

    private void Replan(Vector3 startPos, string reason)
    {
        if (ReplanCount >= _options.MaxReplans)
        {
            TerminatedWithFailure = true;
            TerminationReason = "replan_budget_exhausted";
            return;
        }

        EnsureQueryPrewarmed();

        // Determine current navigation target based on resident regions:
        // If Region C is resident, plan directly to sanctuary.goal; otherwise plan to the next portal seam.
        Vector3 target;
        if (_hasFinalGoal && IsRegionResident(IntegratedGlbWorldFactory.RegionC))
        {
            target = _finalGoalPosition;
            _planTargetsFinalGoal = true;
        }
        else if (IsRegionResident(IntegratedGlbWorldFactory.RegionB))
        {
            // Head toward Portal B->C (stay slightly inside Region B if C isn't resident yet)
            target = new Vector3(0f, IntegratedGlbWorldFactory.ElevationUpperY, -23.0f);
            _planTargetsFinalGoal = false;
        }
        else
        {
            // Head toward Portal A->B (stay slightly inside Region A if B isn't resident yet)
            target = new Vector3(0f, 0f, 1.0f);
            _planTargetsFinalGoal = false;
        }

        _plannedTarget = target;
        ReplanCount++;

        const int maxRetriesPerDecision = 3;
        NavMeshPathResult result = default;

        for (var attempt = 0; attempt < maxRetriesPerDecision; attempt++)
        {
            PlanQueryCount++;
            result = _navQuery!.PlanPath(startPos, target, _waypoints, QueryHalfExtents);
            LastPlanResult = result;

            Diagnostics.PlanEvents.Add(new PlanLifecycleRecord(
                FixedStepCount,
                PlanQueryCount,
                attempt == 0 ? reason : $"{reason}:retry_{attempt}",
                startPos,
                target,
                result.Status,
                result.Flags,
                result.Count,
                result.VisitedNodes,
                _waypoints.Length,
                _navQuery.MaxSearchNodes));

            if (result.DestinationBufferTooSmall)
            {
                if (_options.AllowBufferExpansion && _waypoints.Length < 256)
                {
                    SawBufferExpansion = true;
                    _waypoints = new Vector3[Math.Min(256, Math.Max(_waypoints.Length * 4, 8))];
                    continue;
                }
                break;
            }

            if (result.IterationBudgetExhausted)
            {
                SawIterationBudgetExhausted = true;
                if (_options.RetryMaxSearchNodes > _navQuery.MaxSearchNodes)
                {
                    _navQuery.MaxSearchNodes = _options.RetryMaxSearchNodes;
                    continue;
                }

                TerminatedWithFailure = true;
                TerminationReason = "search_budget_exhausted";
                break;
            }

            break;
        }

        _waypointCount = result.Count;
        _waypointIndex = _waypointCount > 1 ? 1 : 0;
        _animationPausedDueToBlock = false;
    }

    private bool TryGetWaypointDirection(Vector3 pos, out Vector2 dirXZ)
    {
        dirXZ = Vector2.Zero;
        if (_waypointCount <= 0 || _waypointIndex >= _waypointCount)
            return false;

        var wp = _waypoints[_waypointIndex];
        var toWp = new Vector2(wp.X - pos.X, wp.Z - pos.Z);
        while (toWp.Length() < 0.45f && _waypointIndex + 1 < _waypointCount)
        {
            _waypointIndex++;
            wp = _waypoints[_waypointIndex];
            toWp = new Vector2(wp.X - pos.X, wp.Z - pos.Z);
        }

        if (toWp.LengthSquared() <= 1e-4f)
            return false;

        dirXZ = Vector2.Normalize(toWp);
        return true;
    }

    private bool IsWaitingAtUnloadedBoundary(Vector3 pos, out string? waitingRegionId)
    {
        waitingRegionId = null;
        if (pos.Z <= 1.35f && pos.Z >= -0.5f && !IsRegionResident(IntegratedGlbWorldFactory.RegionB))
        {
            waitingRegionId = IntegratedGlbWorldFactory.RegionB;
            return true;
        }

        if (pos.Z <= -22.65f && pos.Z >= -24.5f && !IsRegionResident(IntegratedGlbWorldFactory.RegionC))
        {
            waitingRegionId = IntegratedGlbWorldFactory.RegionC;
            return true;
        }

        return false;
    }

    private string? DetermineNextNeededRegion(Vector3 pos)
    {
        if (pos.Z >= -0.5f && !IsRegionResident(IntegratedGlbWorldFactory.RegionB))
            return IntegratedGlbWorldFactory.RegionB;
        if (pos.Z < -0.5f && !IsRegionResident(IntegratedGlbWorldFactory.RegionC))
            return IntegratedGlbWorldFactory.RegionC;
        return null;
    }

    private void VerifyStepInvariants(Vector3 before, Vector3 after, Vector3 requested, Vector3 accepted)
    {
        if (!IsFinite(after) || !float.IsFinite(_yawRadians))
        {
            RecordInvariantViolation($"Non-finite post-step transform at step {FixedStepCount}: pos={after}, yaw={_yawRadians}.");
            return;
        }

        // Verify agent never steps into an unloaded region
        var regionNow = ClassifyRegion(after);
        CurrentRegionId = regionNow;
        _visitedRegions.Add(regionNow);
        if (!IsRegionResident(regionNow))
        {
            RecordInvariantViolation($"Agent entered non-resident region '{regionNow}' at step {FixedStepCount}, pos={after}.");
            return;
        }

        // Verify agent did not tunnel through closed corridor gate (gate at Z = -6.0, X in [-2.4, 2.4])
        if (_dynamicGatePhysicsClosed &&
            before.Z > -5.5f && after.Z < -6.5f &&
            MathF.Abs(after.X) < 2.2f)
        {
            RecordInvariantViolation($"Agent tunneled through closed corridor gate at step {FixedStepCount}: before={before}, after={after}.");
            return;
        }

        // Verify root motion was not double-applied
        var stepDist = Vector3.Distance(before, after);
        if (stepDist > MaxSingleStepDisplacement)
            MaxSingleStepDisplacement = stepDist;

        var reqHoriz = new Vector2(requested.X, requested.Z).Length();
        var accHoriz = new Vector2(accepted.X, accepted.Z).Length();
        if (reqHoriz > 0.01f)
        {
            var ratio = accHoriz / reqHoriz;
            if (ratio > MaxAcceptedToRequestedRatio)
                MaxAcceptedToRequestedRatio = ratio;
            if (accHoriz > reqHoriz * 1.25f + 0.02f)
            {
                RecordInvariantViolation($"Accepted horizontal motion ({accHoriz:F4}m) exceeded requested root motion ({reqHoriz:F4}m) at step {FixedStepCount}.");
            }
        }
    }

    private void UpdateObservedMetrics(Vector3 before, Vector3 after)
    {
        if (after.Y < MinObservedElevationY) MinObservedElevationY = after.Y;
        if (after.Y > MaxObservedElevationY) MaxObservedElevationY = after.Y;

        var anchorDist = Vector3.Distance(after, _lastProgressAnchor);
        if (anchorDist >= 0.40f)
        {
            _observedSpatialProgress += anchorDist;
            _lastProgressAnchor = after;
        }

        if (after.Z < 0f) _crossedZones.Add("region_b:entered");
        if (after.X < -3.8f && after.Z < -2.0f && after.Z > -11.0f) _crossedZones.Add("region_b:west_detour");
        if (after.Y > 1.8f) _crossedZones.Add("region_b:ramp_climbed");
        if (after.Z < -24.0f) _crossedZones.Add("region_c:entered");
    }

    private void RecordStepDiagnostic(
        Vector3 pos,
        Vector3 requested,
        Vector3 accepted,
        string? invalidation,
        string? obstacleEvent,
        string? streamingEvent,
        string? animEvents)
    {
        var requestedRegs = string.Join(',', _regionDescriptors
            .Where(d => _streamer!.GetState(d.RegionId) is WorldRegionState.Loading or WorldRegionState.Queued or WorldRegionState.ReadyToPublish)
            .Select(d => d.RegionId));
        var residentRegs = string.Join(',', _activeRegions.Keys.OrderBy(static k => k, StringComparer.Ordinal));

        Diagnostics.RecordStep(new StepDiagnosticRecord(
            FixedStepCount,
            pos,
            _yawRadians,
            IsAgentGrounded,
            CurrentRegionId,
            requestedRegs,
            residentRegs,
            requested,
            accepted,
            LastPlanResult.Status,
            LastPlanResult.Flags,
            _waypointIndex,
            _waypointCount,
            invalidation,
            obstacleEvent,
            streamingEvent,
            animEvents));
    }

    private void RecordInvariantViolation(string message)
    {
        if (!InvariantViolated)
        {
            InvariantViolated = true;
            InvariantViolationMessage = message;
            TerminatedWithFailure = true;
            TerminationReason = $"invariant_violated:{message}";
        }
    }

    private void EnsureQueryPrewarmed()
    {
        if (_navMesh is null || _navQuery is null)
            return;
        if (_navMesh.StructureVersion != _lastNavStructureVersion)
        {
            _lastNavStructureVersion = _navMesh.StructureVersion;
            _navQuery.Prewarm();
        }
    }

    public async ValueTask ShutdownStreamingAsync()
    {
        if (_streamingDisposed)
            return;
        _streamingDisposed = true;

        if (_streamer is not null)
            await _streamer.DisposeAsync().ConfigureAwait(false);
        if (_sharedPool is not null)
            await _sharedPool.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Unload()
    {
        if (!_streamingDisposed)
        {
            ShutdownStreamingAsync().AsTask().GetAwaiter().GetResult();
        }

        _character?.Dispose();
        _physics?.Dispose();
        base.Unload();
    }

    private static string ClassifyRegion(Vector3 pos)
    {
        if (pos.Z >= 0f) return IntegratedGlbWorldFactory.RegionA;
        if (pos.Z >= -24f) return IntegratedGlbWorldFactory.RegionB;
        return IntegratedGlbWorldFactory.RegionC;
    }

    private static bool IsRampEntity(CookedRegionEntity entity)
    {
        if (entity.MeshName is not null && entity.MeshName.Contains("Ramp", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var extra in entity.Extras)
        {
            if (string.Equals(extra.Key, "isRamp", StringComparison.Ordinal) && extra.BooleanValue == true)
                return true;
        }
        return false;
    }

    private static void AddRampTriangles(NavMeshGeometryBuilder navGeom, Vector3 min, Vector3 max)
    {
        // Top sloped face rising from (Z = max.Z, Y = min.Y) to (Z = min.Z, Y = max.Y)
        var verts = new Vector3[]
        {
            new(min.X, min.Y, max.Z),
            new(max.X, min.Y, max.Z),
            new(max.X, max.Y, min.Z),
            new(min.X, max.Y, min.Z)
        };
        var indices = new[] { 0, 1, 2, 0, 2, 3 };
        navGeom.AddTriangles(verts, indices);
    }

    private static bool IsAtPosition3D(Vector3 a, Vector3 b, float horizTol, float vertTol) =>
        Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z)) <= horizTol &&
        MathF.Abs(a.Y - b.Y) <= vertTol;

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static float WrapAngle(float radians)
    {
        var wrapped = (float)Math.IEEERemainder(radians, Math.Tau);
        if (wrapped <= -MathF.PI)
            wrapped += MathF.Tau;
        return wrapped;
    }

    private static float MoveAngleToward(float current, float target, float maxStepRadians)
    {
        var diff = WrapAngle(target - current);
        if (MathF.Abs(diff) <= maxStepRadians)
            return WrapAngle(target);
        return WrapAngle(current + MathF.Sign(diff) * maxStepRadians);
    }
}
