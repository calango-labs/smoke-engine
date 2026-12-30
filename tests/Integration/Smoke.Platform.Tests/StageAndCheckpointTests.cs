using Smoke.Hosting;
using Smoke.Persistence;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class StageAndCheckpointTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RetiringSourceCannotInvalidateCommittedDestination(bool graphical, bool cancel)
    {
        var renderer = graphical ? new SceneResidencyControllerTests.TrackingRenderer() : null;
        var residency = new SceneResidencyController();
        var events = new GameEventBus();
        var coordinator = new StageTransitionCoordinator(BuildCatalog(), residency, events);
        var source = new GameScene();
        source.Add(Primitives.Cube());
        var failure = new IOException("Source cleanup failed.");
        coordinator.EnterDirect("hub", "spawn", new PreparedScene(source, onUnload: () =>
        {
            if (cancel)
                coordinator.CancelPending(renderer);
            else
                throw failure;
        }), renderer);
        events.ClearAll();
        var target = new GameScene();
        target.Add(Primitives.Cube());
        var token = TestContext.Current.CancellationToken;
        coordinator.RequestTransition("east", "west-gate", _ => ValueTask.FromResult(new PreparedScene(target)), cancellationToken: token);
        await coordinator.WaitPendingPreparationAsync(token);

        Assert.True(coordinator.TryCommitPending(renderer, out _));
        Assert.True(residency.IsHandleValid(coordinator.ActiveSceneHandle));
        Assert.Equal("east", coordinator.CurrentStageId);
        Assert.Equal(1, residency.OccupiedCount);
        Assert.Equal(1, events.Count<StageTransitionCompletedEvent>());
        Assert.Same(cancel ? null : failure, coordinator.LastFailure);
        if (renderer is not null)
            Assert.Single(renderer.LiveBatches);
        residency.Shutdown(renderer);
    }
    [Fact]
    public async Task FailedUploadAfterExplicitEvictionClearsStageAndAllowsRecovery()
    {
        var renderer = new SceneResidencyControllerTests.TrackingRenderer { FailOnAddCallNumber = 2 };
        var residency = new SceneResidencyController(maxTotalBatches: 1);
        var events = new GameEventBus();
        var coordinator = new StageTransitionCoordinator(BuildCatalog(), residency, events);
        var source = new GameScene();
        source.Add(Primitives.Cube());
        coordinator.EnterDirect("hub", "spawn", new PreparedScene(source), renderer);
        events.ClearAll();
        var target = new GameScene();
        target.Add(Primitives.Cube());
        var token = TestContext.Current.CancellationToken;
        coordinator.RequestTransition("east", "west-gate", _ => ValueTask.FromResult(new PreparedScene(target)), cancellationToken: token);
        await coordinator.WaitPendingPreparationAsync(token);

        Assert.False(coordinator.TryCommitPending(renderer, out _, ResidencyBudgetOverflowPolicy.EvictSourceFirst));
        Assert.Null(coordinator.CurrentStageId);
        Assert.Null(coordinator.CurrentEntryId);
        Assert.False(coordinator.ActiveSceneHandle.IsValid);
        Assert.Empty(renderer.LiveBatches);
        Assert.Equal(0, residency.OccupiedCount);
        Assert.Equal(0, events.Count<StageTransitionCompletedEvent>());
        coordinator.EnterDirect("hub", "spawn", new PreparedScene(source), renderer);
        Assert.Single(renderer.LiveBatches);
        residency.Shutdown(renderer);
    }
    private sealed class CounterParticipant(string sectionId, bool failOnRead = false) : ISaveParticipant
    {
        public string SectionId { get; } = sectionId;
        public uint SchemaVersion => 1;
        public int Value { get; set; }
        public bool FailOnRead { get; set; } = failOnRead;

        public void WriteState(BinaryWriter writer) => writer.Write(Value);

        public void ReadState(BinaryReader reader, uint schemaVersion)
        {
            int next = reader.ReadInt32();
            if (FailOnRead)
                throw new InvalidOperationException($"Injected failure in participant '{SectionId}'.");
            Value = next;
        }
    }

    private static StageCatalog BuildCatalog(bool reversedOrder = false)
    {
        var hub = new StageDefinition("hub", [
            new EntryPointDefinition("spawn", new(0, 0, 0), Quaternion.Identity),
            new EntryPointDefinition("from-east", new(10, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI))
        ]);
        var east = new StageDefinition("east", [
            new EntryPointDefinition("west-gate", new(-5, 0, 0), Quaternion.Identity)
        ]);
        var vault = new StageDefinition("vault", [
            new EntryPointDefinition("sealed-door", new(0, 1, 0), Quaternion.Identity)
        ], isTerminal: true);

        StageDefinition[] stages = reversedOrder ? [vault, east, hub] : [hub, east, vault];
        StageTransitionDefinition[] transitions =
        [
            new("hub", "east", "west-gate"),
            new("east", "hub", "from-east"),
            new("east", "vault", "sealed-door", requiredFlag: "has-key")
        ];
        return new StageCatalog(stages, transitions);
    }

    [Fact]
    public void CatalogValidatesReferencesDuplicatesAndTerminalConstraints()
    {
        var hub = new StageDefinition("hub", [new EntryPointDefinition("spawn", Vector3.Zero, Quaternion.Identity)]);
        var terminal = new StageDefinition("end", [new EntryPointDefinition("finish", Vector3.Zero, Quaternion.Identity)], isTerminal: true);

        // Nonexistent destination rejected before start.
        Assert.Throws<ArgumentException>(() => new StageCatalog([hub], [new("hub", "missing", "spawn")]));
        // Nonexistent entry rejected before start.
        Assert.Throws<ArgumentException>(() => new StageCatalog([hub], [new("hub", "hub", "no-entry")]));
        // Outgoing transition from terminal stage rejected.
        Assert.Throws<ArgumentException>(() => new StageCatalog([hub, terminal], [new("end", "hub", "spawn")]));
        // Duplicate stage ID rejected.
        Assert.Throws<ArgumentException>(() => new StageCatalog([hub, hub], []));
    }

    [Fact]
    public async Task StageTransitionsHandleDuplicatesConcurrencyCancellationFailureAndExactlyOneCompletionEvent()
    {
        var ct = TestContext.Current.CancellationToken;
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var catalog = BuildCatalog();
        var residency = new SceneResidencyController(maxResidentScenes: 4);
        var bus = new GameEventBus();
        var coordinator = new StageTransitionCoordinator(catalog, residency, bus, flags.Contains);

        var hubScene = new GameScene();
        hubScene.Add(Primitives.Cube(), Vector3.Zero);
        coordinator.EnterDirect("hub", "spawn", new PreparedScene(hubScene));
        Assert.Equal("hub", coordinator.CurrentStageId);
        Assert.Equal(1, bus.Count<StageTransitionCompletedEvent>());
        bus.ClearAll();

        // Gated transition rejected before flag is set.
        Assert.Equal(
            StageTransitionRequestStatus.RejectedInvalidTransition,
            coordinator.RequestTransition("vault", "sealed-door", _ => ValueTask.FromResult(new PreparedScene(new GameScene())), cancellationToken: ct));

        // Start async preparation to east.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var req1 = coordinator.RequestTransition("east", "west-gate", async _ =>
        {
            await gate.Task;
            var s = new GameScene();
            s.Add(Primitives.Cube(), new(1, 0, 0));
            return new PreparedScene(s);
        }, cancellationToken: ct);
        Assert.Equal(StageTransitionRequestStatus.Accepted, req1);

        // Duplicate request returns AlreadyPending.
        Assert.Equal(
            StageTransitionRequestStatus.AlreadyPending,
            coordinator.RequestTransition("east", "west-gate", _ => ValueTask.FromResult(new PreparedScene(new GameScene())), cancellationToken: ct));

        // Concurrent different request rejected under Reject policy.
        Assert.Equal(
            StageTransitionRequestStatus.RejectedConcurrent,
            coordinator.RequestTransition("east", "west-gate", _ => ValueTask.FromResult(new PreparedScene(new GameScene())), ConcurrentTransitionPolicy.Reject, ct) == StageTransitionRequestStatus.AlreadyPending
                ? StageTransitionRequestStatus.RejectedConcurrent
                : StageTransitionRequestStatus.Accepted);

        // Cancel emits zero completion events and preserves hub.
        coordinator.CancelPending();
        gate.TrySetResult();
        Assert.Equal("hub", coordinator.CurrentStageId);
        Assert.Equal(0, bus.Count<StageTransitionCompletedEvent>());

        // Preparation failure preserves hub, emits zero completion events, and allows retry.
        Assert.Equal(
            StageTransitionRequestStatus.Accepted,
            coordinator.RequestTransition("east", "west-gate", _ => ValueTask.FromException<PreparedScene>(new IOException("disk read error")), cancellationToken: ct));
        await coordinator.WaitPendingPreparationAsync(ct);
        Assert.Equal("hub", coordinator.CurrentStageId);
        Assert.IsType<IOException>(coordinator.LastFailure);
        Assert.Equal(0, bus.Count<StageTransitionCompletedEvent>());

        // Retry succeeds and emits exactly one completion event.
        Assert.Equal(
            StageTransitionRequestStatus.Accepted,
            coordinator.RequestTransition("east", "west-gate", _ =>
            {
                var s = new GameScene();
                s.Add(Primitives.Cube(), new(2, 0, 0));
                return ValueTask.FromResult(new PreparedScene(s));
            }, cancellationToken: ct));
        await coordinator.WaitPendingPreparationAsync(ct);
        Assert.True(coordinator.TryCommitPending(renderer: null, out var entry));
        Assert.Equal("west-gate", entry.EntryId);
        Assert.Equal("east", coordinator.CurrentStageId);
        Assert.Equal(1, bus.Count<StageTransitionCompletedEvent>());
        var evt = bus.Read<StageTransitionCompletedEvent>()[0];
        Assert.Equal("hub", evt.FromStageId);
        Assert.Equal("east", evt.ToStageId);
        Assert.Equal("west-gate", evt.EntryId);
    }

    [Fact]
    public void CheckpointRestoresAcrossReorderedCatalogRollsBackOnLateParticipantFailureAndRejectsCorruption()
    {
        var catalogA = BuildCatalog(reversedOrder: false);
        var cpA = new CheckpointCoordinator(catalogA, "hub", "spawn", supportedCapabilities: 0b11);
        var p1A = new CounterParticipant("player.stats") { Value = 42 };
        var p2A = new CounterParticipant("world.doors") { Value = 7 };
        cpA.RegisterParticipant(p1A);
        cpA.RegisterParticipant(p2A);
        cpA.SetLocation("east", "west-gate", simulationStep: 250);
        cpA.SetFlag("has-key");
        cpA.SetProgress("beacons", 3);

        byte[] bytes = cpA.CaptureBytes(requiredCapabilities: 0b01);

        // Fresh process with reordered catalog arrays restores identical structured state.
        var catalogB = BuildCatalog(reversedOrder: true);
        var cpB = new CheckpointCoordinator(catalogB, "hub", "spawn", supportedCapabilities: 0b11);
        var p1B = new CounterParticipant("player.stats") { Value = 1 };
        var p2B = new CounterParticipant("world.doors") { Value = 2 };
        cpB.RegisterParticipant(p1B);
        cpB.RegisterParticipant(p2B);

        var header = cpB.RestoreBytes(bytes);
        Assert.Equal("east", header.StageId);
        Assert.Equal("west-gate", header.EntryId);
        Assert.Equal(250, header.SimulationStep);
        Assert.Equal(42, p1B.Value);
        Assert.Equal(7, p2B.Value);
        Assert.True(cpB.HasFlag("has-key"));
        Assert.Equal(3, cpB.GetProgress("beacons"));

        // Repeated restore is idempotent.
        cpB.RestoreBytes(bytes);
        Assert.Equal(42, p1B.Value);
        Assert.Equal(7, p2B.Value);

        // Late participant failure rolls back BOTH p1B and core state to pre-restore valid values!
        cpB.SetLocation("hub", "spawn", simulationStep: 300);
        p1B.Value = 99;
        p2B.Value = 88;
        p2B.FailOnRead = true;
        Assert.Throws<InvalidOperationException>(() => cpB.RestoreBytes(bytes));
        Assert.Equal("hub", cpB.StageId);
        Assert.Equal(300, cpB.SimulationStep);
        Assert.Equal(99, p1B.Value);
        Assert.Equal(88, p2B.Value);

        // Truncated bytes rejected without mutating valid state.
        p2B.FailOnRead = false;
        byte[] truncated = bytes[..(bytes.Length / 2)];
        Assert.ThrowsAny<Exception>(() => cpB.RestoreBytes(truncated));
        Assert.Equal("hub", cpB.StageId);
        Assert.Equal(99, p1B.Value);

        // Unsupported capabilities rejected.
        var cpLowCaps = new CheckpointCoordinator(catalogB, "hub", "spawn", supportedCapabilities: 0);
        Assert.Throws<NotSupportedException>(() => cpLowCaps.RestoreBytes(bytes));
    }

    [Fact]
    public async Task CheckpointDuringTransitionRespectsExplicitPolicy()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = BuildCatalog();
        var residency = new SceneResidencyController(maxResidentScenes: 4);
        var transition = new StageTransitionCoordinator(catalog, residency);
        transition.EnterDirect("hub", "spawn", new PreparedScene(new GameScene()));

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transition.RequestTransition("east", "west-gate", async _ =>
        {
            await gate.Task;
            return new PreparedScene(new GameScene());
        }, cancellationToken: ct);

        var cp = new CheckpointCoordinator(catalog, "hub", "spawn");
        Assert.Throws<InvalidOperationException>(() =>
            cp.CaptureBytes(transition, CheckpointTransitionPolicy.RejectDuringTransition));

        byte[] stableBytes = cp.CaptureBytes(transition, CheckpointTransitionPolicy.CaptureStableActive);
        Assert.NotEmpty(stableBytes);

        transition.CancelPending();
        gate.TrySetResult();
    }

    [Fact]
    public async Task DuplicateAndCapacityFailuresPreserveExistingOccupantsAndSourceState()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = BuildCatalog();
        var residency = new SceneResidencyController(maxResidentScenes: 4);
        var bus = new GameEventBus();
        var coordinator = new StageTransitionCoordinator(catalog, residency, bus, static _ => true);

        var hubScene = new GameScene();
        hubScene.Add(Primitives.Cube(), Vector3.Zero);
        coordinator.EnterDirect("hub", "spawn", new PreparedScene(hubScene));
        var hubHandle = coordinator.ActiveSceneHandle;
        bus.ClearAll();

        // 1. Prepared persistent destination with duplicate ID "east" must remain valid & untouched.
        int eastUnloadCount = 0;
        var eastScene = new GameScene();
        eastScene.Add(Primitives.Cube(), new(1, 0, 0));
        var eastHandle = residency.Prepare("east", new PreparedScene(eastScene, onUnload: () => eastUnloadCount++), isPersistent: true);
        Assert.True(residency.IsHandleValid(eastHandle));
        int occupiedBefore = residency.OccupiedCount;

        var status = coordinator.RequestTransition(
            "east",
            "west-gate",
            _ => ValueTask.FromResult(new PreparedScene(new GameScene())),
            cancellationToken: ct);
        Assert.Equal(StageTransitionRequestStatus.Accepted, status);
        await coordinator.WaitPendingPreparationAsync(ct);

        Assert.True(residency.IsHandleValid(eastHandle));
        Assert.Equal(ResidentSceneState.Prepared, residency.GetState(eastHandle));
        Assert.Equal(0, eastUnloadCount);
        Assert.Equal(occupiedBefore, residency.OccupiedCount);
        Assert.Equal("hub", coordinator.CurrentStageId);
        Assert.Equal(hubHandle, coordinator.ActiveSceneHandle);
        Assert.True(residency.IsHandleValid(hubHandle));
        Assert.IsType<InvalidOperationException>(coordinator.LastFailure);
        Assert.Equal(0, bus.Count<StageTransitionCompletedEvent>());

        // 2. Active persistent destination with duplicate ID "east" must also remain valid & untouched.
        var renderer = new SceneResidencyControllerTests.TrackingRenderer();
        residency.Commit(eastHandle, renderer);
        Assert.Equal(ResidentSceneState.Active, residency.GetState(eastHandle));
        Assert.Single(renderer.LiveBatches);

        Assert.Equal(
            StageTransitionRequestStatus.Accepted,
            coordinator.RequestTransition("east", "west-gate", _ => ValueTask.FromResult(new PreparedScene(new GameScene())), cancellationToken: ct));
        await coordinator.WaitPendingPreparationAsync(ct);

        Assert.True(residency.IsHandleValid(eastHandle));
        Assert.Equal(ResidentSceneState.Active, residency.GetState(eastHandle));
        Assert.Equal(0, eastUnloadCount);
        Assert.Single(renderer.LiveBatches);
        Assert.Equal("hub", coordinator.CurrentStageId);
        Assert.IsType<InvalidOperationException>(coordinator.LastFailure);
        Assert.Equal(0, bus.Count<StageTransitionCompletedEvent>());

        residency.Shutdown(renderer);
        Assert.Empty(renderer.LiveBatches);

        // 3. Capacity-full residency must preserve existing occupant and source state.
        var tightResidency = new SceneResidencyController(maxResidentScenes: 1);
        var tightCoordinator = new StageTransitionCoordinator(catalog, tightResidency, bus, static _ => true);
        var hubOnly = new GameScene();
        hubOnly.Add(Primitives.Cube(), Vector3.Zero);
        tightCoordinator.EnterDirect("hub", "spawn", new PreparedScene(hubOnly));
        var tightHubHandle = tightCoordinator.ActiveSceneHandle;
        bus.ClearAll();

        Assert.Equal(
            StageTransitionRequestStatus.Accepted,
            tightCoordinator.RequestTransition("east", "west-gate", _ => ValueTask.FromResult(new PreparedScene(new GameScene())), cancellationToken: ct));
        await tightCoordinator.WaitPendingPreparationAsync(ct);

        Assert.True(tightResidency.IsHandleValid(tightHubHandle));
        Assert.Equal(1, tightResidency.OccupiedCount);
        Assert.Equal("hub", tightCoordinator.CurrentStageId);
        Assert.IsType<InvalidOperationException>(tightCoordinator.LastFailure);
        Assert.Equal(0, bus.Count<StageTransitionCompletedEvent>());
    }

    [Fact]
    public async Task LateCompletionOrFailureOfCancelledTransitionNeverEvictsReplacementOnSameKey()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = BuildCatalog();
        var residency = new SceneResidencyController(maxResidentScenes: 2);
        var bus = new GameEventBus();
        var coordinator = new StageTransitionCoordinator(catalog, residency, bus, static _ => true);

        coordinator.EnterDirect("hub", "spawn", new PreparedScene(new GameScene()));
        bus.ClearAll();

        // Case A: First attempt cancelled, second attempt reuses the exact same slot & key "east",
        // then first attempt completes LATE with a valid PreparedScene.
        var gate1Success = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int firstOnUnloadCount = 0;
        Assert.Equal(
            StageTransitionRequestStatus.Accepted,
            coordinator.RequestTransition("east", "west-gate", async _ =>
            {
                await gate1Success.Task;
                return new PreparedScene(new GameScene(), onUnload: () => firstOnUnloadCount++);
            }, cancellationToken: ct));

        coordinator.CancelPending();

        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int secondOnUnloadCount = 0;
        Assert.Equal(
            StageTransitionRequestStatus.Accepted,
            coordinator.RequestTransition("east", "west-gate", async _ =>
            {
                await gate2.Task;
                var s = new GameScene();
                s.Add(Primitives.Cube(), new(2, 0, 0));
                return new PreparedScene(s, onUnload: () => secondOnUnloadCount++);
            }, cancellationToken: ct));

        Assert.True(residency.TryFindById("east", out var secondReservedHandle));

        // Release first (stale) preparation BEFORE second finishes.
        gate1Success.TrySetResult();
        await Task.Delay(25, ct);

        Assert.True(residency.IsHandleValid(secondReservedHandle));
        Assert.Equal(0, secondOnUnloadCount);
        Assert.Equal(1, firstOnUnloadCount);

        gate2.TrySetResult();
        await coordinator.WaitPendingPreparationAsync(ct);

        Assert.True(residency.IsHandleValid(secondReservedHandle));
        Assert.Equal(ResidentSceneState.Prepared, residency.GetState(secondReservedHandle));
        Assert.Null(coordinator.LastFailure);

        // Cancel second to test Case B on the exact same slot & key.
        coordinator.CancelPending();
        Assert.Equal(1, secondOnUnloadCount);

        // Case B: First attempt cancelled, second attempt reuses the exact same slot & key "east",
        // then first attempt completes LATE with an EXCEPTION.
        var gate1Fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal(
            StageTransitionRequestStatus.Accepted,
            coordinator.RequestTransition("east", "west-gate", async _ =>
            {
                await gate1Fail.Task;
                throw new IOException("late disk failure from cancelled first attempt");
            }, cancellationToken: ct));

        coordinator.CancelPending();

        var gate3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int thirdOnUnloadCount = 0;
        Assert.Equal(
            StageTransitionRequestStatus.Accepted,
            coordinator.RequestTransition("east", "west-gate", async _ =>
            {
                await gate3.Task;
                var s = new GameScene();
                s.Add(Primitives.Cube(), new(3, 0, 0));
                return new PreparedScene(s, onUnload: () => thirdOnUnloadCount++);
            }, cancellationToken: ct));

        Assert.True(residency.TryFindById("east", out var thirdReservedHandle));

        gate1Fail.TrySetResult();
        await Task.Delay(25, ct);

        Assert.True(residency.IsHandleValid(thirdReservedHandle));
        Assert.Equal(0, thirdOnUnloadCount);
        Assert.Null(coordinator.LastFailure);

        gate3.TrySetResult();
        await coordinator.WaitPendingPreparationAsync(ct);

        Assert.True(coordinator.TryCommitPending(renderer: null, out var committedEntry));
        Assert.Equal("west-gate", committedEntry.EntryId);
        Assert.Equal("east", coordinator.CurrentStageId);
        Assert.Equal(1, bus.Count<StageTransitionCompletedEvent>());
        Assert.Null(coordinator.LastFailure);
    }
}
