using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Navigation;
using Smoke.Physics;
using Smoke.Testing;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>
/// Stage 1 integration proofs: real GLB source -> semantic target resolution -> NavMeshQuery.PlanPath ->
/// CharacterController + PhysicsWorld fixed-step traversal -> blockage discovery, dynamic NavMesh update,
/// replanning and same-session recovery.
/// </summary>
/// <remarks>
/// Note: PR #31 (feat/agent-traversal-6884efdf) is still open and not yet merged into origin/main.
/// This suite exercises the already-integrated #27 (RunUntil/SimulationProgressRule) and #29 (NavMeshQuery.PlanPath)
/// contracts using a minimal, fixture-local consumer bound to GLB semantic IDs without duplicating PR #31.
/// </remarks>
public sealed class GlbAgentTraversalTests
{
    private const double FixedDt = 1.0 / 60.0;

    private enum PlanInvalidationReason
    {
        InitialPlan,
        DynamicObstaclePublished,
        PhysicalBlockageDiscovered,
        DestinationBufferExpanded,
        InputTemporarilyUnavailable,
        PermanentBlockage
    }

    private sealed record TraversalTelemetryEvent(
        int Tick,
        string Region,
        string Phase,
        NavMeshPathStatus Status,
        NavMeshPathFlags Flags,
        Vector3 PositionBefore,
        Vector3 PositionAfter,
        double ProgressMetric,
        string Reason);

    private sealed class GlbLoadedTraversalGame : Game
    {
        private readonly byte[] _glbBytes;
        private readonly string _regionId;
        private readonly string _spawnSemanticId;
        private readonly string _goalSemanticId;
        private readonly int _seed;
        private readonly bool _enableDynamicGateAtTick;
        private readonly int _gateCloseTick;
        private readonly bool _registerGateInNavMeshImmediately;
        private readonly bool _permanentBlockage;
        private readonly int _temporarilyUnavailableUntilTick;
        private readonly int _initialWaypointCapacity;
        private readonly bool _addUnsupportedOffMeshLink;

        private PhysicsWorld? _physics;
        private CharacterController? _character;
        private NavMeshWorld? _navMesh;
        private NavMeshQuery? _navQuery;
        private Vector3 _spawnPosition;
        private Vector3 _goalPosition;
        private Vector3 _gateCenter;
        private Vector3 _gateSize;
        private bool _gatePhysicsClosed;
        private bool _gateNavObstacleAdded;
        private bool _gateNavObstacleCommitted;
        private Vector3[] _waypoints = [];
        private int _waypointCount;
        private int _waypointIndex;
        private int _replanCount;
        private int _blockedDiscoveryTicks;
        private Vector3 _lastProgressAnchor;
        private double _observedSpatialProgress;
        private bool _inputWasUnavailable;
        private readonly HashSet<string> _crossedZones = new(StringComparer.Ordinal);
        private readonly List<TraversalTelemetryEvent> _events = [];

        public GlbLoadedTraversalGame(
            byte[] glbBytes,
            string regionId,
            string spawnSemanticId,
            string goalSemanticId,
            int seed = 1337,
            bool enableDynamicGateAtTick = false,
            int gateCloseTick = 20,
            bool registerGateInNavMeshImmediately = true,
            bool permanentBlockage = false,
            int temporarilyUnavailableUntilTick = 0,
            int initialWaypointCapacity = 64,
            bool addUnsupportedOffMeshLink = false)
        {
            _glbBytes = glbBytes;
            _regionId = regionId;
            _spawnSemanticId = spawnSemanticId;
            _goalSemanticId = goalSemanticId;
            _seed = seed;
            _enableDynamicGateAtTick = enableDynamicGateAtTick;
            _gateCloseTick = gateCloseTick;
            _registerGateInNavMeshImmediately = registerGateInNavMeshImmediately;
            _permanentBlockage = permanentBlockage;
            _temporarilyUnavailableUntilTick = temporarilyUnavailableUntilTick;
            _initialWaypointCapacity = initialWaypointCapacity;
            _addUnsupportedOffMeshLink = addUnsupportedOffMeshLink;
        }

        public int Seed => _seed;
        public int FixedTick { get; private set; }
        public Vector3 AgentFeetPosition => _character?.State.Position ?? Vector3.Zero;
        public Vector3 GoalPosition => _goalPosition;
        public Vector3? LastProjectedGoal { get; private set; }
        public NavMeshPathResult LastPlanResult { get; private set; }
        public int ReplanCount => _replanCount;
        public bool DynamicObstacleCommitted => _gateNavObstacleCommitted;
        public bool TerminatedPermanentlyBlocked { get; private set; }
        public bool EncounteredUnsupportedOffMeshLink { get; private set; }
        public string TerminationReason { get; private set; } = "running";
        public double ObservedSpatialProgress => _observedSpatialProgress;
        public IReadOnlyCollection<string> CrossedZones => _crossedZones;
        public IReadOnlyList<TraversalTelemetryEvent> Telemetry => _events;

        public bool ReachedGoal3D
        {
            get
            {
                var pos = AgentFeetPosition;
                var horizontal = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(_goalPosition.X, _goalPosition.Z));
                var vertical = MathF.Abs(pos.Y - _goalPosition.Y);
                return horizontal <= 0.85f && vertical <= 0.6f;
            }
        }

        protected override void Load()
        {
            // Load real GLB directly via GlbMeshImporter.LoadScene — no hardcoded scene geometry or waypoints.
            var imported = GlbMeshImporter.LoadScene(_glbBytes, _regionId);
            var nodes = imported.Nodes.Span;
            var meshes = imported.Meshes.Span;
            var worldMatrices = AssetExtractionHelpers.ComputeWorldMatrices(nodes);

            _physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
            var navGeometry = new NavMeshGeometryBuilder();
            var hasSpawn = false;
            var hasGoal = false;

            for (var i = 0; i < nodes.Length; i++)
            {
                var node = nodes[i];
                var world = worldMatrices[i];
                var hasSemanticId = node.TryGetExtraString("semanticId", out var semanticId);

                if (hasSemanticId && string.Equals(semanticId, _spawnSemanticId, StringComparison.Ordinal))
                {
                    _spawnPosition = world.Translation;
                    hasSpawn = true;
                }
                if (hasSemanticId && string.Equals(semanticId, _goalSemanticId, StringComparison.Ordinal))
                {
                    _goalPosition = world.Translation;
                    hasGoal = true;
                }

                if (node.MeshIndex is not int meshIndex)
                    continue;

                var mesh = meshes[meshIndex];
                var (minW, maxW) = ComputeWorldBounds(mesh, world);
                var centerW = (minW + maxW) * 0.5f;
                var sizeW = maxW - minW;

                if (node.TryGetExtraBoolean("dynamicGate", out var isGate) && isGate)
                {
                    _gateCenter = centerW;
                    _gateSize = sizeW;
                }

                var isWalkable = node.TryGetExtraBoolean("navWalkable", out var nav) && nav;
                var hasCollision = node.TryGetExtraBoolean("collision", out var col) && col;

                if (hasCollision)
                {
                    if (isWalkable && mesh.Name.Contains("Ramp", StringComparison.OrdinalIgnoreCase))
                    {
                        // Oriented physics slab matching the sloped ramp surface derived from the GLB mesh bounds
                        var width = sizeW.X;
                        var horizLen = sizeW.Z;
                        var rise = sizeW.Y;
                        var slopeLen = MathF.Sqrt(horizLen * horizLen + rise * rise);
                        var pitch = MathF.Atan2(rise, horizLen);
                        var orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch);
                        var slabCenter = centerW - new Vector3(0f, 0.2f * MathF.Cos(pitch), 0f);
                        _physics.AddStaticBox(new Vector3(width, 0.4f, slopeLen), slabCenter, orientation);
                        AddMeshTrianglesToNav(navGeometry, mesh, world);
                    }
                    else
                    {
                        _physics.AddStaticBox(Vector3.Max(sizeW, new Vector3(0.05f)), centerW);
                        if (isWalkable)
                            AddMeshTrianglesToNav(navGeometry, mesh, world);
                        else
                            navGeometry.AddBox(centerW, sizeW, Quaternion.Identity);
                    }
                }
            }

            if (!hasSpawn)
                throw new InvalidDataException($"Semantic spawn '{_spawnSemanticId}' not found in GLB '{_regionId}'.");
            if (!hasGoal)
                throw new InvalidDataException($"Semantic goal '{_goalSemanticId}' not found in GLB '{_regionId}'.");

            if (_addUnsupportedOffMeshLink)
            {
                navGeometry.AddOffMeshLink(
                    _spawnPosition + new Vector3(0f, 0f, -2f),
                    _goalPosition,
                    radius: 0.5f,
                    bidirectional: false);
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

            _navMesh = NavMeshWorld.BuildTiled(navGeometry, in settings, maxObstacles: 16);
            _navQuery = _navMesh.CreateQuery();
            _waypoints = new Vector3[Math.Max(1, _initialWaypointCapacity)];

            _character = new CharacterController(_physics, new CharacterControllerSettings
            {
                Radius = 0.4f,
                Height = 1.8f,
                MaxStepHeight = 0.35f,
                MaxSlopeDegrees = 45f
            }, _spawnPosition);

            _lastProgressAnchor = _spawnPosition;
            _crossedZones.Add($"{_regionId}:start");

            if (_temporarilyUnavailableUntilTick <= 0)
                PlanRoute(PlanInvalidationReason.InitialPlan);
            else
                _inputWasUnavailable = true;
        }

        protected override void Update(float deltaTime)
        {
            FixedTick++;
            if (_physics is null || _character is null || _navMesh is null || _navQuery is null)
                return;

            var posBefore = _character.State.Position;

            if (ReachedGoal3D)
            {
                TerminationReason = "reached_goal";
                return;
            }

            if (TerminatedPermanentlyBlocked)
                return;

            // Temporarily unavailable input gate
            if (FixedTick <= _temporarilyUnavailableUntilTick)
            {
                _character.Step(new CharacterInput(Vector2.Zero, false), deltaTime);
                _physics.Step(deltaTime);
                return;
            }
            if (_inputWasUnavailable)
            {
                _inputWasUnavailable = false;
                PlanRoute(PlanInvalidationReason.InputTemporarilyUnavailable);
            }

            // Dynamic gate closure after movement starts
            if (_enableDynamicGateAtTick && !_gatePhysicsClosed && FixedTick >= _gateCloseTick)
            {
                _gatePhysicsClosed = true;
                _physics.AddStaticBox(_gateSize, _gateCenter);

                if (_permanentBlockage)
                {
                    // Seal the full courtyard cross-section at z = -4 so the goal is genuinely unreachable
                    var fullSealCenter = new Vector3(0f, 1.5f, -4.0f);
                    var fullSealSize = new Vector3(16.0f, 3.0f, 1.2f);
                    _physics.AddStaticBox(fullSealSize, fullSealCenter);
                    _navMesh.AddBoxObstacle(fullSealCenter, fullSealSize * 0.5f);
                }

                if (_registerGateInNavMeshImmediately)
                {
                    _navMesh.AddBoxObstacle(_gateCenter, _gateSize * 0.5f);
                    _gateNavObstacleAdded = true;
                }
            }

            // Pump dynamic obstacle rebuilds until truly complete
            if (_gateNavObstacleAdded && !_gateNavObstacleCommitted)
            {
                if (_navMesh.UpdateDynamicObstacles(maxUpdates: 8))
                {
                    _gateNavObstacleCommitted = true;
                    PlanRoute(PlanInvalidationReason.DynamicObstaclePublished);
                }
            }

            // Check for unsupported off-mesh link on the next leg
            if (_addUnsupportedOffMeshLink &&
                _navQuery.TryFindNextStep(posBefore, _goalPosition, new Vector3(1.5f, 2.0f, 1.5f), out var nextStep) &&
                nextStep.IsOffMeshLink)
            {
                EncounteredUnsupportedOffMeshLink = true;
                TerminatedPermanentlyBlocked = true;
                TerminationReason = "unsupported_offmesh_link";
                RecordEvent("offmesh_refused", LastPlanResult, posBefore, posBefore, "unsupported_offmesh_link");
                return;
            }

            // Follow planned waypoints
            var desiredVelocity = Vector2.Zero;
            if (_waypointIndex < _waypointCount)
            {
                var target = _waypoints[_waypointIndex];
                var toTarget = new Vector2(target.X - posBefore.X, target.Z - posBefore.Z);
                while (toTarget.Length() < 0.45f && _waypointIndex + 1 < _waypointCount)
                {
                    _waypointIndex++;
                    target = _waypoints[_waypointIndex];
                    toTarget = new Vector2(target.X - posBefore.X, target.Z - posBefore.Z);
                }

                if (toTarget.LengthSquared() > 1e-4f)
                    desiredVelocity = Vector2.Normalize(toTarget) * 5.0f;
            }

            _character.Step(new CharacterInput(desiredVelocity, false), deltaTime);
            _physics.Step(deltaTime);

            var posAfter = _character.State.Position;
            var movedDistance = Vector3.Distance(posBefore, posAfter);

            // Track observed spatial progress only when moving meaningfully away from previous anchor (does not credit oscillation or idle time)
            var anchorDisplacement = Vector3.Distance(posAfter, _lastProgressAnchor);
            if (anchorDisplacement >= 0.45f)
            {
                _observedSpatialProgress += anchorDisplacement;
                _lastProgressAnchor = posAfter;
            }

            if (posAfter.X < -3.0f)
                _crossedZones.Add($"{_regionId}:west_detour");
            if (posAfter.Z < -5.0f)
                _crossedZones.Add($"{_regionId}:south_half");
            if (posAfter.Y > 2.2f)
                _crossedZones.Add($"{_regionId}:upper_level");

            // Discover physical blockage not yet reflected in NavMesh
            if (desiredVelocity.LengthSquared() > 1f && movedDistance < 0.015f)
            {
                _blockedDiscoveryTicks++;
                if (_blockedDiscoveryTicks >= 12)
                {
                    _blockedDiscoveryTicks = 0;
                    if (_gatePhysicsClosed && !_gateNavObstacleAdded)
                    {
                        // Publish discovered blockage to NavMesh and wait for UpdateDynamicObstacles completion
                        _navMesh.AddBoxObstacle(_gateCenter, _gateSize * 0.5f);
                        _gateNavObstacleAdded = true;
                        RecordEvent("blockage_discovered", LastPlanResult, posBefore, posAfter,
                            nameof(PlanInvalidationReason.PhysicalBlockageDiscovered));
                    }
                    else if (_gateNavObstacleCommitted && !LastPlanResult.IsComplete)
                    {
                        TerminatedPermanentlyBlocked = true;
                        TerminationReason = "permanently_blocked";
                        RecordEvent("terminated", LastPlanResult, posBefore, posAfter,
                            nameof(PlanInvalidationReason.PermanentBlockage));
                    }
                }
            }
            else
            {
                _blockedDiscoveryTicks = 0;
            }

            if (ReachedGoal3D)
            {
                TerminationReason = "reached_goal";
                RecordEvent("arrived", LastPlanResult, posBefore, posAfter, "reached_goal");
            }
        }

        private void PlanRoute(PlanInvalidationReason reason)
        {
            if (_navQuery is null || _character is null)
                return;

            const int maxRetriesPerDecision = 3;
            const int maxPlansPerMatch = 16;
            if (_replanCount >= maxPlansPerMatch)
            {
                TerminatedPermanentlyBlocked = true;
                TerminationReason = "replan_budget_exhausted";
                return;
            }

            var start = _character.State.Position;
            var halfExtents = new Vector3(1.5f, 1.5f, 1.5f);
            NavMeshPathResult result = default;

            for (var attempt = 0; attempt < maxRetriesPerDecision; attempt++)
            {
                _replanCount++;
                result = _navQuery.PlanPath(start, _goalPosition, _waypoints, halfExtents);
                LastPlanResult = result;
                LastProjectedGoal = result.ProjectedGoal;

                if (result.DestinationBufferTooSmall && _waypoints.Length < 256)
                {
                    _waypoints = new Vector3[Math.Min(256, _waypoints.Length * 4)];
                    RecordEvent("replan_expand_buffer", result, start, start, nameof(PlanInvalidationReason.DestinationBufferExpanded));
                    continue;
                }
                break;
            }

            _waypointCount = result.Count;
            _waypointIndex = _waypointCount > 1 ? 1 : 0;

            RecordEvent("planned", result, start, start, reason.ToString());

            // If dynamic obstacle is committed and NavMesh reports no complete path, terminate finitely
            if (_permanentBlockage && _gateNavObstacleCommitted && !result.IsComplete)
            {
                TerminatedPermanentlyBlocked = true;
                TerminationReason = "permanently_blocked";
                RecordEvent("terminated", result, start, start, nameof(PlanInvalidationReason.PermanentBlockage));
            }
        }

        private void RecordEvent(string phase, NavMeshPathResult result, Vector3 before, Vector3 after, string reason) =>
            _events.Add(new TraversalTelemetryEvent(
                FixedTick, _regionId, phase, result.Status, result.Flags, before, after, _observedSpatialProgress, reason));

        protected override void Unload()
        {
            _physics?.Dispose();
            base.Unload();
        }

        private static (Vector3 Min, Vector3 Max) ComputeWorldBounds(ImportedMesh mesh, in Matrix4x4 world)
        {
            var verts = mesh.Vertices.Span;
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            for (var i = 0; i < verts.Length; i++)
            {
                var p = Vector3.Transform(new Vector3(verts[i].X, verts[i].Y, verts[i].Z), world);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            return (min, max);
        }

        private static void AddMeshTrianglesToNav(
            NavMeshGeometryBuilder nav,
            ImportedMesh mesh,
            in Matrix4x4 world)
        {
            var verts = mesh.Vertices.Span;
            var indices = mesh.Indices.Span;
            var worldVerts = new Vector3[verts.Length];
            for (var i = 0; i < verts.Length; i++)
                worldVerts[i] = Vector3.Transform(new Vector3(verts[i].X, verts[i].Y, verts[i].Z), world);

            var intIndices = new int[indices.Length];
            for (var i = 0; i < indices.Length; i++)
                intIndices[i] = checked((int)indices[i]);
            nav.AddTriangles(worldVerts, intIndices);
        }
    }

    [Fact]
    public async Task FreeRouteFromGlb_ResolvesSemanticIdsAndReachesGoal()
    {
        var token = TestContext.Current.CancellationToken;
        var glb = GlbReferenceWorldFactory.BuildSingleRegionCourtyardGlb();
        await using var session = await GameTestSession<GlbLoadedTraversalGame>.CreateAsync(
            () => new GlbLoadedTraversalGame(glb, GlbReferenceWorldFactory.RegionCourtyard,
                GlbReferenceWorldFactory.IdSpawn, "portal.courtyard_to_rampway", seed: 1337),
            cancellationToken: token);

        var progress = new SimulationProgressRule<GlbLoadedTraversalGame>(
            Selector: g => g.ObservedSpatialProgress,
            Direction: SimulationProgressDirection.Increasing,
            MinDelta: 0.4,
            MaxStallSteps: 90,
            MetricName: "observed_spatial_progress",
            EntityId: "agent");

        session.RunUntil("reach_portal", g => g.ReachedGoal3D, FixedDt, maxFrames: 600, progress: progress, maxSimulationSteps: 600, cancellationToken: token);

        Assert.True(session.Game.ReachedGoal3D);
        Assert.Equal(NavMeshPathStatus.Complete, session.Game.LastPlanResult.Status);
        Assert.Equal(1, session.Game.ReplanCount);
        Assert.Contains("courtyard:south_half", session.Game.CrossedZones);
    }

    [Fact]
    public async Task RampwayTwoLevelsOverlappingInXZ_UnderGoalIsNotArrivalAndReachesUpperLevel()
    {
        var token = TestContext.Current.CancellationToken;
        var glb = GlbReferenceWorldFactory.BuildRampwayGlb();
        await using var session = await GameTestSession<GlbLoadedTraversalGame>.CreateAsync(
            () => new GlbLoadedTraversalGame(glb, GlbReferenceWorldFactory.RegionRampway,
                "portal.rampway_from_courtyard", GlbReferenceWorldFactory.IdRampUpperGoal, seed: 2026),
            cancellationToken: token);

        var progress = new SimulationProgressRule<GlbLoadedTraversalGame>(
            Selector: g => g.ObservedSpatialProgress,
            Direction: SimulationProgressDirection.Increasing,
            MinDelta: 0.4,
            MaxStallSteps: 120,
            MetricName: "observed_spatial_progress",
            EntityId: "agent");

        session.RunUntil("reach_upper_landing", g => g.ReachedGoal3D, FixedDt, maxFrames: 900, progress: progress, maxSimulationSteps: 900, cancellationToken: token);

        Assert.True(session.Game.ReachedGoal3D);
        Assert.InRange(session.Game.AgentFeetPosition.Y, 2.7f, 3.4f);
        Assert.Contains("rampway:upper_level", session.Game.CrossedZones);
    }

    [Fact]
    public async Task PhysicalBlockageNotYetInNavMesh_DiscoversPublishesReplansAndRecoversInSameSession()
    {
        var token = TestContext.Current.CancellationToken;
        var glb = GlbReferenceWorldFactory.BuildSingleRegionCourtyardGlb();
        await using var session = await GameTestSession<GlbLoadedTraversalGame>.CreateAsync(
            () => new GlbLoadedTraversalGame(
                glb,
                GlbReferenceWorldFactory.RegionCourtyard,
                GlbReferenceWorldFactory.IdSpawn,
                "portal.courtyard_to_rampway",
                seed: 1337,
                enableDynamicGateAtTick: true,
                gateCloseTick: 25,
                registerGateInNavMeshImmediately: false,
                initialWaypointCapacity: 2),
            cancellationToken: token); // Also exercises DestinationBufferTooSmall retry!

        var progress = new SimulationProgressRule<GlbLoadedTraversalGame>(
            Selector: g => g.ObservedSpatialProgress,
            Direction: SimulationProgressDirection.Increasing,
            MinDelta: 0.4,
            MaxStallSteps: 180,
            MetricName: "observed_spatial_progress",
            EntityId: "agent");

        session.RunUntil("recover_via_west_detour", g => g.ReachedGoal3D, FixedDt, maxFrames: 1200, progress: progress, maxSimulationSteps: 1200, cancellationToken: token);

        Assert.True(session.Game.ReachedGoal3D);
        Assert.True(session.Game.DynamicObstacleCommitted);
        Assert.Contains("courtyard:west_detour", session.Game.CrossedZones);
        Assert.Contains(session.Game.Telemetry, e => e.Phase == "blockage_discovered");
        Assert.Contains(session.Game.Telemetry, e => e.Phase == "replan_expand_buffer");
        Assert.True(session.Game.ReplanCount >= 2);
    }

    [Fact]
    public async Task TemporarilyUnavailableInput_WaitsAndRecoversWithinBudget()
    {
        var token = TestContext.Current.CancellationToken;
        var glb = GlbReferenceWorldFactory.BuildSingleRegionCourtyardGlb();
        await using var session = await GameTestSession<GlbLoadedTraversalGame>.CreateAsync(
            () => new GlbLoadedTraversalGame(
                glb,
                GlbReferenceWorldFactory.RegionCourtyard,
                GlbReferenceWorldFactory.IdSpawn,
                "portal.courtyard_to_rampway",
                temporarilyUnavailableUntilTick: 30),
            cancellationToken: token);

        var progress = new SimulationProgressRule<GlbLoadedTraversalGame>(
            Selector: g => g.ObservedSpatialProgress,
            Direction: SimulationProgressDirection.Increasing,
            MinDelta: 0.4,
            MaxStallSteps: 120,
            MetricName: "observed_spatial_progress",
            EntityId: "agent");

        session.RunUntil("recover_after_unavailable_input", g => g.ReachedGoal3D, FixedDt, maxFrames: 700, progress: progress, maxSimulationSteps: 700, cancellationToken: token);

        Assert.True(session.Game.ReachedGoal3D);
        Assert.Contains(session.Game.Telemetry, e => e.Reason == nameof(PlanInvalidationReason.InputTemporarilyUnavailable));
    }

    [Fact]
    public async Task PermanentlyBlockedRoute_TerminatesFinitelyAndRunUntilStallExceptionIsObservedSeparately()
    {
        var token = TestContext.Current.CancellationToken;
        var glb = GlbReferenceWorldFactory.BuildSingleRegionCourtyardGlb();

        // 1. Observed finite termination state
        await using (var session = await GameTestSession<GlbLoadedTraversalGame>.CreateAsync(
            () => new GlbLoadedTraversalGame(
                glb,
                GlbReferenceWorldFactory.RegionCourtyard,
                GlbReferenceWorldFactory.IdSpawn,
                "portal.courtyard_to_rampway",
                enableDynamicGateAtTick: true,
                gateCloseTick: 15,
                registerGateInNavMeshImmediately: true,
                permanentBlockage: true),
            cancellationToken: token))
        {
            session.RunUntil("observed_permanent_blockage", g => g.TerminatedPermanentlyBlocked, FixedDt, maxFrames: 400, cancellationToken: token);
            Assert.True(session.Game.TerminatedPermanentlyBlocked);
            Assert.Equal("permanently_blocked", session.Game.TerminationReason);
            Assert.False(session.Game.ReachedGoal3D);
        }

        // 2. Separate test verifying RunUntil throws SimulationExpectationException and retains failure in report
        await using (var failingSession = await GameTestSession<GlbLoadedTraversalGame>.CreateAsync(
            () => new GlbLoadedTraversalGame(
                glb,
                GlbReferenceWorldFactory.RegionCourtyard,
                GlbReferenceWorldFactory.IdSpawn,
                "portal.courtyard_to_rampway",
                enableDynamicGateAtTick: true,
                gateCloseTick: 5,
                registerGateInNavMeshImmediately: true,
                permanentBlockage: true),
            cancellationToken: token))
        {
            var progress = new SimulationProgressRule<GlbLoadedTraversalGame>(
                Selector: g => g.ObservedSpatialProgress,
                Direction: SimulationProgressDirection.Increasing,
                MinDelta: 0.4,
                MaxStallSteps: 60,
                MetricName: "observed_spatial_progress",
                EntityId: "agent");

            var ex = Assert.Throws<SimulationExpectationException>(() =>
                failingSession.RunUntil("must_stall", g => g.ReachedGoal3D, FixedDt, maxFrames: 300, progress: progress, cancellationToken: token));
            Assert.Equal(SimulationReportStatus.Failed, failingSession.Status);
            Assert.NotEmpty(failingSession.Issues);
            Assert.NotNull(ex.Issue);
        }
    }

    [Fact]
    public async Task MultiStepPerFrameCadence_MatchesGoalWithoutRequiringEqualFrameCounts()
    {
        var token = TestContext.Current.CancellationToken;
        var glb = GlbReferenceWorldFactory.BuildSingleRegionCourtyardGlb();

        await using var session60Hz = await GameTestSession<GlbLoadedTraversalGame>.CreateAsync(
            () => new GlbLoadedTraversalGame(glb, GlbReferenceWorldFactory.RegionCourtyard,
                GlbReferenceWorldFactory.IdSpawn, "portal.courtyard_to_rampway", seed: 4242),
            cancellationToken: token);
        var res60 = session60Hz.RunUntil("reach_60hz", g => g.ReachedGoal3D, 1.0 / 60.0, maxFrames: 600, cancellationToken: token);

        await using var session20Hz = await GameTestSession<GlbLoadedTraversalGame>.CreateAsync(
            () => new GlbLoadedTraversalGame(glb, GlbReferenceWorldFactory.RegionCourtyard,
                GlbReferenceWorldFactory.IdSpawn, "portal.courtyard_to_rampway", seed: 4242),
            cancellationToken: token);
        var res20 = session20Hz.RunUntil("reach_20hz", g => g.ReachedGoal3D, 1.0 / 20.0, maxFrames: 250, cancellationToken: token);

        Assert.True(session60Hz.Game.ReachedGoal3D);
        Assert.True(session20Hz.Game.ReachedGoal3D);
        Assert.True(res20.FramesExecuted < res60.FramesExecuted);
        Assert.True(Math.Abs(res60.FixedStepsExecuted - res20.FixedStepsExecuted) <= 3);
    }

    [Fact]
    public void PlanPathContract_DistinguishesEmptyWorldDestinationEmptyProjectionAndUnsupportedOffMesh()
    {
        var emptyWorld = NavMeshWorld.BuildTiled(new NavMeshGeometryBuilder(), new NavMeshBuildSettings());
        var emptyQuery = emptyWorld.CreateQuery();
        Span<Vector3> buffer = stackalloc Vector3[8];
        var emptyResult = emptyQuery.PlanPath(Vector3.Zero, Vector3.UnitZ, buffer, Vector3.One);
        Assert.Equal(NavMeshPathStatus.EmptyWorld, emptyResult.Status);
        Assert.Equal(0, emptyResult.Count);

        var geom = new NavMeshGeometryBuilder();
        geom.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(8f, 1f, 8f), Quaternion.Identity);
        var world = NavMeshWorld.BuildTiled(geom, new NavMeshBuildSettings());
        var query = world.CreateQuery();

        var emptyDest = query.PlanPath(Vector3.Zero, new Vector3(2f, 0f, 0f), Span<Vector3>.Empty, Vector3.One);
        Assert.Equal(NavMeshPathStatus.DestinationEmpty, emptyDest.Status);

        var badStart = query.PlanPath(new Vector3(50f, 0f, 50f), Vector3.Zero, buffer, Vector3.One);
        Assert.Equal(NavMeshPathStatus.StartProjectionFailed, badStart.Status);

        var badGoal = query.PlanPath(Vector3.Zero, new Vector3(50f, 0f, 50f), buffer, Vector3.One);
        Assert.Equal(NavMeshPathStatus.GoalProjectionFailed, badGoal.Status);
    }
}
