using Smoke.Diagnostics;
using Smoke.Hosting;
using Smoke.Inspection;
using Smoke.Mathematics;
using Smoke.Navigation;
using Smoke.Physics;
using System.Diagnostics;
using System.Numerics;

namespace Smoke.Platform.Tests.NavMeshTraversal;

internal enum WorldMutationKind
{
    CloseDoorSynced,
    CloseDoorPhysicalOnly,
    OpenDoorSynced,
    SpawnUnexpectedPhysicalBarrier
}

internal readonly record struct ScheduledWorldMutation(
    string DoorId,
    WorldMutationKind Kind,
    int? TriggerAtStep = null,
    float? TriggerWhenAgentZLessOrEqual = null,
    Vector3? BarrierCenter = null,
    Vector3? BarrierSize = null);

internal readonly record struct DiscoveredPhysicalObstacle(
    BoundingBox3 ColliderBounds,
    string? MatchedSemanticEntityId,
    NavMeshObstacleId RegisteredNavObstacleId);

internal enum PlanTriggerReason
{
    Initial,
    BufferRetry,
    BudgetRetry,
    WorldChangePublished,
    PhysicalBlockRecovery,
    GateOpened,
    DiagnosticProbe
}

internal enum PlanDecisionKind
{
    AcceptedComplete,
    MissingSemanticEntity,
    ConfigurationFailure,
    StartProjectionFailed,
    GoalProjectionFailed,
    RetryLargerBuffer,
    RetryHigherBudget,
    InternalLimitReached,
    PathPartialUnavailable,
    NoPathAvailable,
    UnsupportedOffMeshLink,
    BudgetExhausted
}

internal readonly record struct PlanAttemptRecord(
    int Sequence,
    int Generation,
    int SimulationStep,
    PlanTriggerReason Trigger,
    NavMeshPathStatus Status,
    NavMeshPathFlags Flags,
    int Count,
    int VisitedNodes,
    int BufferCapacityUsed,
    int MaxSearchNodesUsed,
    PlanDecisionKind Decision);

internal readonly record struct ZoneCrossingRecord(
    string ZoneId,
    int FloorLevel,
    int FirstEnteredStep,
    Vector3 EntryFeetPosition);

internal readonly record struct DecisionTransitionRecord(
    int SimulationStep,
    string Phase,
    string EventKind,
    string Detail,
    Vector3 AgentFeetPosition);

internal sealed class BoundedRecordList<T>
{
    private readonly List<T> _items;
    private readonly int _capacity;

    public BoundedRecordList(int capacity)
    {
        _capacity = capacity;
        _items = new List<T>(Math.Min(capacity, 32));
    }

    public int Capacity => _capacity;
    public int Count => _items.Count;
    public int DroppedCount { get; private set; }
    public bool IsTruncated => DroppedCount > 0;
    public IReadOnlyList<T> Items => _items;

    public void Add(in T item)
    {
        if (_items.Count >= _capacity)
        {
            DroppedCount++;
            return;
        }
        _items.Add(item);
    }
}

internal sealed class TraversalScenarioOptions
{
    public required TraversalWorldLayout Layout { get; init; }
    public bool IncludeGoalEntity { get; init; } = true;
    public string TargetEntityId { get; init; } = "beacon.exit";
    public float MoveSpeedMetersPerSecond { get; init; } = 5.0f;
    public float GoalHorizontalTolerance { get; init; } = 0.85f;
    public float GoalVerticalTolerance { get; init; } = 0.45f;
    public int InitialPlanBufferCapacity { get; init; } = WaypointRouteFollower.DefaultCapacity;
    public int InitialMaxSearchNodes { get; init; } = NavMeshQuery.DefaultMaxSearchNodes;
    public int RetryMaxSearchNodes { get; init; } = NavMeshQuery.DefaultMaxSearchNodes;
    public int MaxTotalPlanQueries { get; init; } = 16;
    public int MaxReplans { get; init; } = 6;
    public int NavMeshUpdatesPerStep { get; init; } = 1;
    public int PhysicalBlockDetectionSteps { get; init; } = 12;
    public bool RejectOffMeshLinks { get; init; } = true;
    public bool OscillateInPlaceMode { get; init; }
    public IReadOnlyList<ScheduledWorldMutation> ScheduledMutations { get; init; } = [];
    public PerformanceRegionRecorder? Recorder { get; init; }
    public NavMeshBuildSettings? BuildSettingsOverride { get; init; }
}

/// <summary>
/// Headless 3D game scenario integrating authoritative geometry, Bepu <see cref="PhysicsWorld"/>,
/// <see cref="CharacterController"/>, <see cref="NavMeshWorld"/>, <see cref="NavMeshQuery"/>,
/// <see cref="SceneInspector"/> semantic entities, and <see cref="WaypointRouteFollower"/>.
/// </summary>
internal sealed class TraversalScenarioGame : Game
{
    public const float CapsuleRadius = 0.40f;
    public const float CapsuleHeight = 1.80f;
    public const float CapsuleHalfHeight = CapsuleHeight * 0.5f;
    public static readonly Vector3 DefaultQueryHalfExtents = new(2.0f, 2.0f, 2.0f);

    private sealed class DoorRuntimeState
    {
        public required DynamicDoorSpec Spec { get; init; }
        public Entity VisualEntity;
        public PhysicsStaticId? StaticColliderId { get; set; }
        public NavMeshObstacleId? NavObstacleId { get; set; }
        public bool IsPhysicallyClosed => StaticColliderId is not null;
        public bool IsNavBlocked => NavObstacleId is not null;
        public bool IsLogicallyClosed { get; set; }
    }

    private readonly TraversalScenarioOptions _options;
    private readonly WaypointRouteFollower _follower = new(WaypointRouteFollower.DefaultCapacity);
    private readonly Vector3[] _waypointScratch = new Vector3[WaypointRouteFollower.DefaultCapacity];
    private readonly Dictionary<string, DoorRuntimeState> _doors = new(StringComparer.Ordinal);
    private readonly bool[] _executedMutations;
    private readonly HashSet<string> _enteredZones = new(StringComparer.Ordinal);
    private readonly BoundedRecordList<PlanAttemptRecord> _planHistory = new(64);
    private readonly BoundedRecordList<ZoneCrossingRecord> _zoneCrossings = new(32);
    private readonly BoundedRecordList<DecisionTransitionRecord> _transitions = new(128);

    private PhysicsWorld? _physics;
    private CharacterController? _character;
    private NavMeshWorld? _navMesh;
    private NavMeshQuery? _query;
    private Entity _agentEntity;
    private Entity _goalEntity;
    private EntityBinding[] _bindings = [];

    private bool _hasResolvedGoal;
    private Vector3 _resolvedGoalFeet;
    private bool _isFollowingPlan;
    private bool _navMeshUpdatePending;
    private int _knownWorldMutationRevision;
    private int _publishedNavMeshRevision;
    private int _acknowledgedNavMeshRevision;
    private int _planGeneration;
    private int _planQueryCount;
    private int _replanCount;
    private int _consecutivePhysicalBlockSteps;
    private Vector3 _lastDesiredHorizontalDirection;
    private float _minEuclideanDistanceObserved = float.PositiveInfinity;
    private float _maxEuclideanIncreaseAfterMin;
    private string _currentPhase = "load";

    public TraversalScenarioGame(TraversalScenarioOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _executedMutations = new bool[options.ScheduledMutations.Count];
    }

    public TraversalScenarioOptions Options => _options;
    public TraversalWorldLayout Layout => _options.Layout;
    public GameScene World => Scene;
    public NavMeshWorld NavMesh => _navMesh ?? throw new InvalidOperationException("NavMesh is not initialized.");
    public NavMeshQuery Query => _query ?? throw new InvalidOperationException("NavMeshQuery is not initialized.");
    public WaypointRouteFollower Follower => _follower;

    public int FixedStepCount { get; private set; }
    public double SetupElapsedMs { get; private set; }
    public double BakeElapsedMs { get; private set; }
    public double PrewarmElapsedMs { get; private set; }
    public int PrewarmedNodeCapacity { get; private set; }
    public int NavMeshUpdatePumps { get; private set; }
    public int LastNavMeshPublishedStep { get; private set; } = -1;
    public int PublishedNavMeshRevision => _publishedNavMeshRevision;
    public bool IsNavMeshUpdatePending => _navMeshUpdatePending;

    public Vector3 AgentFeetPosition => _character?.State.Position ?? Vector3.Zero;
    public Vector3 AgentCapsuleCenter => AgentFeetPosition + new Vector3(0f, CapsuleHalfHeight, 0f);
    public bool IsAgentGrounded => _character?.State.IsGrounded ?? false;
    public Vector3 ResolvedGoalFeet => _resolvedGoalFeet;
    public bool HasResolvedGoal => _hasResolvedGoal;
    public int PlanGeneration => _planGeneration;
    public int PlanQueryCount => _planQueryCount;
    public int ReplanCount => _replanCount;
    public bool IsFollowingPlan => _isFollowingPlan;
    public float TotalDistanceTraveledMeters { get; private set; }
    public float MaxEuclideanIncreaseAfterMinMeters => _maxEuclideanIncreaseAfterMin;
    public bool HasPendingWorldInvalidation { get; private set; }
    public bool HasDetectedPhysicalBlock { get; private set; }
    public int PhysicalBlockDetectedStep { get; private set; } = -1;
    public Vector3? PhysicalBlockDetectedPosition { get; private set; }
    public PlanDecisionKind LastPlanDecision { get; private set; }
    public NavMeshPathResult LastPlanResult { get; private set; }
    public string? LastFailureReason { get; private set; }

    public IReadOnlyList<PlanAttemptRecord> PlanHistory => _planHistory.Items;
    public bool PlanHistoryTruncated => _planHistory.IsTruncated;
    public IReadOnlyList<ZoneCrossingRecord> ZoneCrossings => _zoneCrossings.Items;
    public IReadOnlyList<DecisionTransitionRecord> Transitions => _transitions.Items;
    public bool TransitionsTruncated => _transitions.IsTruncated;

    public double RouteProgressMeters => _follower.ProjectedProgressMeters;
    public double MonotonicRouteProgressMeters => _follower.MonotonicProgressMeters;

    public double DirectEuclideanDistanceToGoal => _hasResolvedGoal
        ? Vector3.Distance(AgentFeetPosition, _resolvedGoalFeet)
        : double.NaN;

    public double HorizontalDistanceToGoal => _hasResolvedGoal
        ? Vector2.Distance(new Vector2(AgentFeetPosition.X, AgentFeetPosition.Z), new Vector2(_resolvedGoalFeet.X, _resolvedGoalFeet.Z))
        : double.NaN;

    public bool HasReachedGoal =>
        _hasResolvedGoal &&
        IsAgentGrounded &&
        HorizontalDistanceToGoal <= _options.GoalHorizontalTolerance &&
        MathF.Abs(AgentFeetPosition.Y - _resolvedGoalFeet.Y) <= _options.GoalVerticalTolerance;

    public bool HasEnteredZone(string zoneId) => _enteredZones.Contains(zoneId);

    public bool IsDoorPhysicallyClosed(string doorId) =>
        _doors.TryGetValue(doorId, out var door) && door.IsPhysicallyClosed;

    public bool IsDoorNavBlocked(string doorId) =>
        _doors.TryGetValue(doorId, out var door) && door.IsNavBlocked;

    public EntityBinding[] GetBindings() => _bindings;

    protected override ValueTask LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LoadCore(cancellationToken);
        return ValueTask.CompletedTask;
    }

    protected override void Load() => LoadCore(CancellationToken.None);

    private void LoadCore(CancellationToken cancellationToken)
    {
        var setupSw = Stopwatch.StartNew();
        var layout = _options.Layout;

        _physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1, deterministic: true);
        var navGeometry = new NavMeshGeometryBuilder();
        var bindings = new List<EntityBinding>(layout.StaticSolids.Count + layout.Doors.Count + 2);

        for (var i = 0; i < layout.StaticSolids.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var solid = layout.StaticSolids[i];
            _physics.AddStaticBox(solid.Size, solid.Center, solid.Rotation);
            navGeometry.AddBox(solid.Center, solid.Size, solid.Rotation);
            var entity = Scene.Add(Primitives.Box(solid.Size), solid.Center, solid.Color);
            bindings.Add(new EntityBinding(solid.SemanticId, entity));
        }

        for (var i = 0; i < layout.OffMeshLinks.Count; i++)
        {
            var link = layout.OffMeshLinks[i];
            navGeometry.AddOffMeshLink(link.Start, link.End, link.Radius, link.Bidirectional);
        }

        var agentVisualCenter = layout.AgentStartFeet + new Vector3(0f, CapsuleHalfHeight, 0f);
        _agentEntity = Scene.Add(Primitives.Box(new Vector3(CapsuleRadius * 2f, CapsuleHeight, CapsuleRadius * 2f)), agentVisualCenter, new Vector3(0.05f, 0.80f, 0.95f));
        bindings.Add(new EntityBinding("agent", _agentEntity));

        if (_options.IncludeGoalEntity)
        {
            _goalEntity = Scene.Add(Primitives.Box(layout.GoalVisualSize), layout.GoalVisualCenter, new Vector3(1.0f, 0.68f, 0.08f));
            bindings.Add(new EntityBinding(_options.TargetEntityId, _goalEntity));
        }

        for (var i = 0; i < layout.Doors.Count; i++)
        {
            var door = layout.Doors[i];
            var doorEntity = Scene.Add(Primitives.Box(door.Size), door.Center, door.Color);
            doorEntity.Visible = door.StartsClosed;
            bindings.Add(new EntityBinding(door.SemanticId, doorEntity));

            var runtimeDoor = new DoorRuntimeState
            {
                Spec = door,
                VisualEntity = doorEntity,
                IsLogicallyClosed = door.StartsClosed
            };
            if (door.StartsClosed)
                runtimeDoor.StaticColliderId = _physics.AddStaticBox(door.Size, door.Center);
            _doors.Add(door.SemanticId, runtimeDoor);
        }

        _bindings = [.. bindings];

        _character = new CharacterController(_physics, new CharacterControllerSettings
        {
            Radius = CapsuleRadius,
            Height = CapsuleHeight,
            MaxStepHeight = 0.35f,
            MaxSlopeDegrees = 45f
        }, layout.AgentStartFeet);

        // Settle initial grounded state cleanly in 1 zero-input physics step? No: leave step 0 untouched;
        // grounding occurs naturally on the first fixed step.
        Camera.Follow(_agentEntity);
        setupSw.Stop();
        SetupElapsedMs = setupSw.Elapsed.TotalMilliseconds;

        cancellationToken.ThrowIfCancellationRequested();

        var buildSettings = _options.BuildSettingsOverride ?? new NavMeshBuildSettings
        {
            CellSize = 0.25f,
            CellHeight = 0.20f,
            AgentRadius = 0.45f,
            AgentHeight = 1.85f,
            AgentMaxClimb = 0.35f,
            AgentMaxSlopeDegrees = 45f,
            TileSize = 50
        };

        var bakeSw = Stopwatch.StartNew();
        _navMesh = NavMeshWorld.BuildTiled(navGeometry, in buildSettings, maxObstacles: 32);
        foreach (var door in _doors.Values)
        {
            if (door.IsLogicallyClosed)
                door.NavObstacleId = _navMesh.AddBoxObstacle(door.Spec.Center, door.Spec.HalfExtents);
        }
        if (_navMesh.SupportsDynamicObstacles)
        {
            while (!_navMesh.UpdateDynamicObstacles(maxUpdates: 8)) { }
        }
        bakeSw.Stop();
        BakeElapsedMs = bakeSw.Elapsed.TotalMilliseconds;

        cancellationToken.ThrowIfCancellationRequested();

        var prewarmSw = Stopwatch.StartNew();
        _query = _navMesh.CreateQuery();
        PrewarmedNodeCapacity = _query.Prewarm();
        prewarmSw.Stop();
        PrewarmElapsedMs = prewarmSw.Elapsed.TotalMilliseconds;

        RecordZoneCrossings();
        RecordTransition("load", "initialized", $"Layout={layout.Name}, seed={layout.Seed}, prewarmNodes={PrewarmedNodeCapacity}");
    }

    public void SetPhase(string phaseName)
    {
        _currentPhase = phaseName;
        RecordTransition(phaseName, "phase_start", $"step={FixedStepCount}");
    }

    public void StopFollowingPlan()
    {
        _isFollowingPlan = false;
    }

    /// <summary>
    /// Resolves a semantic entity through <see cref="SceneInspector"/> and computes its walkable ground point
    /// from its inspected world bounds without falling back to <see cref="Vector3.Zero"/>.
    /// </summary>
    public bool TryResolveSemanticTarget(string entityId, out Vector3 walkablePoint, out string? errorReason)
    {
        walkablePoint = default;
        errorReason = null;

        var snapshot = SceneInspector.CaptureEntity(Scene, entityId, new SceneInspectionRequest
        {
            Scenario = Layout.Name,
            Checkpoint = "resolve-target",
            SimulationStep = FixedStepCount,
            Bindings = _bindings
        });

        if (snapshot.Status != InspectionStatus.Passed || !snapshot.TryGetEntity(entityId, out var entity) || entity is null)
        {
            errorReason = $"Semantic entity '{entityId}' was not found in the scene (status={snapshot.Status}).";
            LastPlanDecision = PlanDecisionKind.MissingSemanticEntity;
            LastFailureReason = errorReason;
            RecordTransition(_currentPhase, "resolve_failed", errorReason);
            return false;
        }

        if (entity.BoundsWorld is { } bounds)
        {
            var center = (bounds.Min + bounds.Max) * 0.5f;
            walkablePoint = new Vector3(center.X, bounds.Min.Y, center.Z);
        }
        else if (entity.Position is { } pos)
        {
            walkablePoint = pos;
        }
        else
        {
            errorReason = $"Semantic entity '{entityId}' has neither world bounds nor valid position.";
            LastPlanDecision = PlanDecisionKind.MissingSemanticEntity;
            LastFailureReason = errorReason;
            RecordTransition(_currentPhase, "resolve_failed", errorReason);
            return false;
        }

        _resolvedGoalFeet = walkablePoint;
        _hasResolvedGoal = true;
        _minEuclideanDistanceObserved = Vector3.Distance(AgentFeetPosition, _resolvedGoalFeet);
        _maxEuclideanIncreaseAfterMin = 0f;
        RecordTransition(_currentPhase, "target_resolved", $"id={entityId}, target={walkablePoint}");
        return true;
    }

    /// <summary>
    /// Plans a route using <see cref="NavMeshQuery.PlanPath"/> with explicit handling of every
    /// <see cref="NavMeshPathStatus"/> and <see cref="NavMeshPathFlags"/> outcome and bounded retries.
    /// </summary>
    public bool TryPlanToSemanticGoal(
        string goalEntityId,
        PlanTriggerReason trigger,
        bool allowBufferRetry = true,
        bool allowBudgetRetry = true,
        int? bufferCapacityOverride = null,
        int? maxSearchNodesOverride = null,
        NavMeshQuery? queryOverride = null,
        Vector3? startOverride = null,
        Vector3? goalOverride = null,
        bool activateFollowerOnSuccess = true)
    {
        if (goalOverride is { } explicitGoal)
        {
            _resolvedGoalFeet = explicitGoal;
            _hasResolvedGoal = true;
        }
        else if (!_hasResolvedGoal || trigger == PlanTriggerReason.Initial)
        {
            if (!TryResolveSemanticTarget(goalEntityId, out _, out _))
                return false;
        }

        var isReplan = trigger is PlanTriggerReason.WorldChangePublished or PlanTriggerReason.PhysicalBlockRecovery or PlanTriggerReason.GateOpened;
        if (isReplan && _replanCount >= _options.MaxReplans)
        {
            LastPlanDecision = PlanDecisionKind.BudgetExhausted;
            LastFailureReason = $"Replan budget exhausted ({_replanCount}/{_options.MaxReplans}).";
            RecordTransition(_currentPhase, "replan_budget_exhausted", LastFailureReason);
            return false;
        }

        var query = queryOverride ?? Query;
        var start = startOverride ?? AgentFeetPosition;
        var goal = _resolvedGoalFeet;
        var initialCapacity = Math.Clamp(bufferCapacityOverride ?? _options.InitialPlanBufferCapacity, 0, _waypointScratch.Length);
        var initialMaxNodes = maxSearchNodesOverride ?? _options.InitialMaxSearchNodes;

        var usedBufferRetry = false;
        var usedBudgetRetry = false;
        var currentCapacity = initialCapacity;
        var currentMaxNodes = initialMaxNodes;
        var currentTrigger = trigger;

        if (isReplan)
            _replanCount++;

        while (true)
        {
            if (_planQueryCount >= _options.MaxTotalPlanQueries)
            {
                LastPlanDecision = PlanDecisionKind.BudgetExhausted;
                LastFailureReason = $"Total plan query budget exhausted ({_planQueryCount}/{_options.MaxTotalPlanQueries}).";
                RecordTransition(_currentPhase, "query_budget_exhausted", LastFailureReason);
                return false;
            }

            _planQueryCount++;
            var savedMaxNodes = query.MaxSearchNodes;
            NavMeshPathResult result;
            try
            {
                query.MaxSearchNodes = currentMaxNodes;
                var destination = currentCapacity == 0 ? Span<Vector3>.Empty : _waypointScratch.AsSpan(0, currentCapacity);
                result = query.PlanPath(start, goal, destination, DefaultQueryHalfExtents);
            }
            finally
            {
                query.MaxSearchNodes = savedMaxNodes;
            }

            LastPlanResult = result;
            var decision = ClassifyPlanResult(result, allowBufferRetry && !usedBufferRetry && currentCapacity < _waypointScratch.Length,
                allowBudgetRetry && !usedBudgetRetry && currentMaxNodes > 0 && currentMaxNodes < _options.RetryMaxSearchNodes);
            LastPlanDecision = decision;

            var generationForRecord = decision == PlanDecisionKind.AcceptedComplete ? _planGeneration + 1 : _planGeneration;
            _planHistory.Add(new PlanAttemptRecord(
                Sequence: _planQueryCount,
                Generation: generationForRecord,
                SimulationStep: FixedStepCount,
                Trigger: currentTrigger,
                Status: result.Status,
                Flags: result.Flags,
                Count: result.Count,
                VisitedNodes: result.VisitedNodes,
                BufferCapacityUsed: currentCapacity,
                MaxSearchNodesUsed: currentMaxNodes,
                Decision: decision));

            if (decision == PlanDecisionKind.RetryLargerBuffer)
            {
                usedBufferRetry = true;
                currentCapacity = _waypointScratch.Length;
                currentTrigger = PlanTriggerReason.BufferRetry;
                RecordTransition(_currentPhase, "plan_retry_buffer", $"Retrying with capacity {currentCapacity} after DestinationBufferTooSmall (count={result.Count}, reachedGoalPoly={result.ReachedGoalPolygon}).");
                continue;
            }

            if (decision == PlanDecisionKind.RetryHigherBudget)
            {
                usedBudgetRetry = true;
                currentMaxNodes = _options.RetryMaxSearchNodes;
                currentTrigger = PlanTriggerReason.BudgetRetry;
                RecordTransition(_currentPhase, "plan_retry_budget", $"Retrying with MaxSearchNodes={currentMaxNodes} after IterationBudgetExhausted (visited={result.VisitedNodes}).");
                continue;
            }

            if (decision == PlanDecisionKind.AcceptedComplete)
            {
                if (_options.RejectOffMeshLinks && Layout.OffMeshLinks.Count > 0 &&
                    query.TryFindNextStep(start, goal, DefaultQueryHalfExtents, out var nextStep) &&
                    nextStep.IsOffMeshLink)
                {
                    LastPlanDecision = PlanDecisionKind.UnsupportedOffMeshLink;
                    LastFailureReason = $"Route requires unsupported off-mesh link from {nextStep.Position} to {nextStep.LinkEnd}.";
                    _isFollowingPlan = false;
                    RecordTransition(_currentPhase, "offmesh_link_refused", LastFailureReason);
                    return false;
                }

                _planGeneration++;
                if (activateFollowerOnSuccess)
                {
                    _follower.LoadPlan(_waypointScratch.AsSpan(0, result.Count), _planGeneration);
                    _isFollowingPlan = true;
                    HasPendingWorldInvalidation = false;
                    HasDetectedPhysicalBlock = false;
                    _consecutivePhysicalBlockSteps = 0;
                    _acknowledgedNavMeshRevision = _publishedNavMeshRevision;
                    _minEuclideanDistanceObserved = Vector3.Distance(AgentFeetPosition, _resolvedGoalFeet);
                }

                LastFailureReason = null;
                RecordTransition(_currentPhase, "plan_accepted", $"gen={_planGeneration}, waypoints={result.Count}, length={_follower.TotalRouteLengthMeters:0.00}m, visited={result.VisitedNodes}");
                return true;
            }

            LastFailureReason = $"Plan rejected ({decision}): status={result.Status}, flags={result.Flags}, count={result.Count}, visited={result.VisitedNodes}.";
            _isFollowingPlan = false;
            RecordTransition(_currentPhase, "plan_rejected", LastFailureReason);
            return false;
        }
    }

    private static PlanDecisionKind ClassifyPlanResult(
        in NavMeshPathResult result,
        bool canRetryBuffer,
        bool canRetryBudget)
    {
        switch (result.Status)
        {
            case NavMeshPathStatus.EmptyWorld:
            case NavMeshPathStatus.DestinationEmpty:
                return PlanDecisionKind.ConfigurationFailure;
            case NavMeshPathStatus.StartProjectionFailed:
                return PlanDecisionKind.StartProjectionFailed;
            case NavMeshPathStatus.GoalProjectionFailed:
                return PlanDecisionKind.GoalProjectionFailed;
            case NavMeshPathStatus.Complete:
                return PlanDecisionKind.AcceptedComplete;
            case NavMeshPathStatus.Partial:
                if (result.CorridorTruncated || result.InternalBufferTooSmall)
                    return PlanDecisionKind.InternalLimitReached;
                if (result.IterationBudgetExhausted)
                    return canRetryBudget ? PlanDecisionKind.RetryHigherBudget : PlanDecisionKind.PathPartialUnavailable;
                if (result.DestinationBufferTooSmall)
                    return canRetryBuffer ? PlanDecisionKind.RetryLargerBuffer : PlanDecisionKind.PathPartialUnavailable;
                return PlanDecisionKind.PathPartialUnavailable;
            case NavMeshPathStatus.NoPath:
                if (result.CorridorTruncated || result.InternalBufferTooSmall)
                    return PlanDecisionKind.InternalLimitReached;
                if (result.IterationBudgetExhausted)
                    return canRetryBudget ? PlanDecisionKind.RetryHigherBudget : PlanDecisionKind.NoPathAvailable;
                return PlanDecisionKind.NoPathAvailable;
            default:
                return PlanDecisionKind.NoPathAvailable;
        }
    }

    /// <summary>
    /// Synchronizes a physically closed door into the NavMesh (Story 2 recovery) and starts
    /// bounded dynamic obstacle updates without teleporting or resetting the character.
    /// </summary>
    public void SynchronizeDoorObstacleToNavMesh(string doorId)
    {
        if (!_doors.TryGetValue(doorId, out var door))
            throw new ArgumentException($"Unknown door '{doorId}'.", nameof(doorId));
        if (_navMesh is null)
            throw new InvalidOperationException("NavMesh is not initialized.");

        if (door.IsPhysicallyClosed && !door.IsNavBlocked)
        {
            door.NavObstacleId = _navMesh.AddBoxObstacle(door.Spec.Center, door.Spec.HalfExtents);
            _navMeshUpdatePending = true;
            _knownWorldMutationRevision++;
            HasPendingWorldInvalidation = true;
            RecordTransition(_currentPhase, "navmesh_sync_requested", $"Added NavMesh box obstacle for physically closed '{doorId}'.");
        }
    }

    /// <summary>
    /// Discovers the physical collider currently blocking the character via
    /// <see cref="CharacterController.TryGetPathObstacle"/>, correlates it against inspected scene
    /// bounds when a semantic entity matches, and registers a matching NavMesh box obstacle without
    /// requiring the caller to know which door or barrier caused the stall.
    /// </summary>
    public bool TryDiscoverAndSynchronizeBlockingObstacle(
        out DiscoveredPhysicalObstacle discovered,
        float probeDistanceMeters = 1.5f)
    {
        discovered = default;
        if (_character is null || _navMesh is null)
            return false;

        var probeDir = _lastDesiredHorizontalDirection;
        if (probeDir.LengthSquared() <= 1e-6f && _follower.HasActivePlan)
        {
            var sample = _follower.Evaluate(AgentFeetPosition);
            probeDir = sample.DesiredHorizontalDirection;
        }
        if (probeDir.LengthSquared() <= 1e-6f)
            return false;

        probeDir = Vector3.Normalize(new Vector3(probeDir.X, 0f, probeDir.Z));
        var fromFeet = AgentFeetPosition;
        var toFeet = fromFeet + probeDir * probeDistanceMeters;

        if (!_character.TryGetPathObstacle(fromFeet, toFeet, out var rawBounds))
            return false;

        var colliderBounds = new BoundingBox3(rawBounds.Min, rawBounds.Max);
        var center = (rawBounds.Min + rawBounds.Max) * 0.5f;
        var halfExtents = (rawBounds.Max - rawBounds.Min) * 0.5f;

        // Correlate physical collider AABB with visible semantic entities via SceneInspector (optional).
        string? matchedId = null;
        var snapshot = SceneInspector.Capture(Scene, new SceneInspectionRequest
        {
            Scenario = Layout.Name,
            Checkpoint = "discover-obstacle",
            SimulationStep = FixedStepCount,
            Bindings = _bindings
        });

        if (snapshot.Status == InspectionStatus.Passed)
        {
            var bestScore = 0.35f;
            for (var i = 0; i < snapshot.Entities.Count; i++)
            {
                var entity = snapshot.Entities[i];
                if (!entity.Visible || entity.BoundsWorld is not { } entityBounds)
                    continue;
                if (string.Equals(entity.Id, "agent", StringComparison.Ordinal) ||
                    entity.Id.StartsWith("floor.", StringComparison.Ordinal))
                    continue;

                var entityCenter = (entityBounds.Min + entityBounds.Max) * 0.5f;
                var entityHalf = (entityBounds.Max - entityBounds.Min) * 0.5f;
                var score = Vector3.Distance(center, entityCenter) + Vector3.Distance(halfExtents, entityHalf);
                if (score < bestScore)
                {
                    bestScore = score;
                    matchedId = entity.Id;
                }
            }
        }

        var obstacleId = _navMesh.AddBoxObstacle(center, halfExtents);
        if (matchedId is not null && _doors.TryGetValue(matchedId, out var matchedDoor) && !matchedDoor.IsNavBlocked)
            matchedDoor.NavObstacleId = obstacleId;

        _navMeshUpdatePending = true;
        _knownWorldMutationRevision++;
        HasPendingWorldInvalidation = true;

        discovered = new DiscoveredPhysicalObstacle(colliderBounds, matchedId, obstacleId);
        RecordTransition(_currentPhase, "obstacle_discovered_and_synced",
            $"entity={matchedId ?? "<anonymous>"}, center={center}, halfExtents={halfExtents}");
        return true;
    }

    protected override void Update(float deltaTime)
    {
        FixedStepCount++;
        if (_physics is null || _character is null || _navMesh is null || _query is null)
            return;

        // 1. Apply fixture-scheduled world mutations (invisible to the route follower).
        ProcessScheduledMutations();

        // 2. Pump bounded dynamic NavMesh obstacle updates if pending.
        if (_navMeshUpdatePending)
        {
            NavMeshUpdatePumps++;
            if (_navMesh.UpdateDynamicObstacles(_options.NavMeshUpdatesPerStep))
            {
                _navMeshUpdatePending = false;
                _publishedNavMeshRevision++;
                LastNavMeshPublishedStep = FixedStepCount;
                PrewarmedNodeCapacity = _query.Prewarm();
                RecordTransition(_currentPhase, "navmesh_published", $"rev={_publishedNavMeshRevision}, pumps={NavMeshUpdatePumps}");
            }
        }

        // 3. Compute steering from observed physical position (zero allocation).
        var previousFeet = _character.State.Position;
        var desiredHorizontal = Vector2.Zero;
        var hasMoveCommand = false;

        if (_options.OscillateInPlaceMode)
        {
            // Deliberate oscillation around the same short interval to test anti-oscillation stall detection.
            var dirSign = (FixedStepCount / 10) % 2 == 0 ? 1f : -1f;
            desiredHorizontal = new Vector2(dirSign * _options.MoveSpeedMetersPerSecond, 0f);
            hasMoveCommand = true;
            _follower.Evaluate(previousFeet);
        }
        else if (_isFollowingPlan)
        {
            if (_navMeshUpdatePending || _publishedNavMeshRevision > _acknowledgedNavMeshRevision)
            {
                // World changed: do not continue walking on a stale plan.
                HasPendingWorldInvalidation = true;
                _isFollowingPlan = false;
                RecordTransition(_currentPhase, "plan_invalidated", $"worldRev={_knownWorldMutationRevision}, publishedRev={_publishedNavMeshRevision}, pending={_navMeshUpdatePending}");
            }
            else
            {
                var steerToken = _options.Recorder is not null ? _options.Recorder.BeginRegion(0) : default;
                var sample = _follower.Evaluate(previousFeet);
                if (_options.Recorder is not null)
                    _options.Recorder.EndRegion(in steerToken);

                if (sample.DesiredHorizontalDirection != Vector3.Zero)
                {
                    _lastDesiredHorizontalDirection = sample.DesiredHorizontalDirection;
                    desiredHorizontal = new Vector2(
                        sample.DesiredHorizontalDirection.X * _options.MoveSpeedMetersPerSecond,
                        sample.DesiredHorizontalDirection.Z * _options.MoveSpeedMetersPerSecond);
                    hasMoveCommand = true;
                }
            }
        }

        // 4. Advance CharacterController first, then PhysicsWorld (documented order).
        var charToken = _options.Recorder is not null ? _options.Recorder.BeginRegion(1) : default;
        var state = _character.Step(new CharacterInput(desiredHorizontal, false), deltaTime);
        if (_options.Recorder is not null)
            _options.Recorder.EndRegion(in charToken);

        var physToken = _options.Recorder is not null ? _options.Recorder.BeginRegion(2) : default;
        _physics.Step(deltaTime);
        if (_options.Recorder is not null)
            _options.Recorder.EndRegion(in physToken);

        var currentFeet = state.Position;
        _agentEntity.Position = currentFeet + new Vector3(0f, CapsuleHalfHeight, 0f);

        // 5. Record physical displacement, Euclidean detour increase, zones, and physical block evidence.
        var displacement = currentFeet - previousFeet;
        TotalDistanceTraveledMeters += displacement.Length();

        if (_hasResolvedGoal)
        {
            var euc = Vector3.Distance(currentFeet, _resolvedGoalFeet);
            if (euc < _minEuclideanDistanceObserved)
                _minEuclideanDistanceObserved = euc;
            var increase = euc - _minEuclideanDistanceObserved;
            if (increase > _maxEuclideanIncreaseAfterMin)
                _maxEuclideanIncreaseAfterMin = increase;
        }

        RecordZoneCrossings();

        if (hasMoveCommand && !_options.OscillateInPlaceMode)
        {
            var expectedStep = _options.MoveSpeedMetersPerSecond * deltaTime;
            var desiredDir = Vector2.Normalize(desiredHorizontal);
            var actualForward = displacement.X * desiredDir.X + displacement.Z * desiredDir.Y;
            if (actualForward < expectedStep * 0.15f)
            {
                _consecutivePhysicalBlockSteps++;
                if (!HasDetectedPhysicalBlock && _consecutivePhysicalBlockSteps >= _options.PhysicalBlockDetectionSteps)
                {
                    HasDetectedPhysicalBlock = true;
                    PhysicalBlockDetectedStep = FixedStepCount;
                    PhysicalBlockDetectedPosition = currentFeet;
                    RecordTransition(_currentPhase, "physical_block_detected",
                        $"pos={currentFeet}, blockedSteps={_consecutivePhysicalBlockSteps}, planGen={_planGeneration}");
                }
            }
            else
            {
                _consecutivePhysicalBlockSteps = 0;
            }
        }
    }

    private void ProcessScheduledMutations()
    {
        if (_physics is null || _navMesh is null)
            return;

        var feet = _character?.State.Position ?? Vector3.Zero;
        for (var i = 0; i < _options.ScheduledMutations.Count; i++)
        {
            if (_executedMutations[i])
                continue;

            var mutation = _options.ScheduledMutations[i];
            var stepTriggered = mutation.TriggerAtStep is { } step && FixedStepCount >= step;
            var spatialTriggered = mutation.TriggerWhenAgentZLessOrEqual is { } zThresh && feet.Z <= zThresh;
            if (!stepTriggered && !spatialTriggered)
                continue;

            _executedMutations[i] = true;
            ApplyDoorMutation(mutation);
        }
    }

    private void ApplyDoorMutation(in ScheduledWorldMutation mutation)
    {
        if (_physics is null || _navMesh is null)
            return;

        if (mutation.Kind == WorldMutationKind.SpawnUnexpectedPhysicalBarrier)
        {
            var center = mutation.BarrierCenter ?? throw new InvalidOperationException("BarrierCenter is required for SpawnUnexpectedPhysicalBarrier.");
            var size = mutation.BarrierSize ?? throw new InvalidOperationException("BarrierSize is required for SpawnUnexpectedPhysicalBarrier.");
            _physics.AddStaticBox(size, center);
            RecordTransition(_currentPhase, "unexpected_physical_barrier_spawned", $"id={mutation.DoorId}, center={center}, size={size}");
            return;
        }

        if (!_doors.TryGetValue(mutation.DoorId, out var door))
            return;

        var doorId = mutation.DoorId;
        switch (mutation.Kind)
        {
            case WorldMutationKind.CloseDoorSynced:
                if (!door.IsPhysicallyClosed)
                    door.StaticColliderId = _physics.AddStaticBox(door.Spec.Size, door.Spec.Center);
                door.VisualEntity.Visible = true;
                door.IsLogicallyClosed = true;
                if (!door.IsNavBlocked)
                {
                    door.NavObstacleId = _navMesh.AddBoxObstacle(door.Spec.Center, door.Spec.HalfExtents);
                    _navMeshUpdatePending = true;
                }
                _knownWorldMutationRevision++;
                HasPendingWorldInvalidation = true;
                RecordTransition(_currentPhase, "door_closed_synced", $"door={doorId}, agentFeet={AgentFeetPosition}");
                break;

            case WorldMutationKind.CloseDoorPhysicalOnly:
                if (!door.IsPhysicallyClosed)
                    door.StaticColliderId = _physics.AddStaticBox(door.Spec.Size, door.Spec.Center);
                door.VisualEntity.Visible = true;
                door.IsLogicallyClosed = true;
                // Deliberately do NOT add a NavMesh obstacle here: simulates physics/navigation divergence.
                RecordTransition(_currentPhase, "door_closed_physical_only", $"door={doorId}, agentFeet={AgentFeetPosition}");
                break;

            case WorldMutationKind.OpenDoorSynced:
                if (door.StaticColliderId is { } staticId)
                {
                    _physics.RemoveStatic(staticId);
                    door.StaticColliderId = null;
                }
                door.VisualEntity.Visible = false;
                door.IsLogicallyClosed = false;
                if (door.NavObstacleId is { } obsId)
                {
                    _navMesh.RemoveObstacle(obsId);
                    door.NavObstacleId = null;
                    _navMeshUpdatePending = true;
                }
                _knownWorldMutationRevision++;
                RecordTransition(_currentPhase, "door_opened_synced", $"door={doorId}, agentFeet={AgentFeetPosition}");
                break;
        }
    }

    private void RecordZoneCrossings()
    {
        var feet = AgentFeetPosition;
        var zones = Layout.Zones;
        for (var i = 0; i < zones.Count; i++)
        {
            var zone = zones[i];
            if (_enteredZones.Contains(zone.Id))
                continue;

            var b = zone.Bounds;
            if (feet.X >= b.Min.X && feet.X <= b.Max.X &&
                feet.Y >= b.Min.Y && feet.Y <= b.Max.Y &&
                feet.Z >= b.Min.Z && feet.Z <= b.Max.Z)
            {
                _enteredZones.Add(zone.Id);
                _zoneCrossings.Add(new ZoneCrossingRecord(zone.Id, zone.FloorLevel, FixedStepCount, feet));
            }
        }
    }

    private void RecordTransition(string phase, string eventKind, string detail) =>
        _transitions.Add(new DecisionTransitionRecord(FixedStepCount, phase, eventKind, detail, AgentFeetPosition));

    protected override void Unload()
    {
        _character?.Dispose();
        _character = null;
        _physics?.Dispose();
        _physics = null;
    }
}
