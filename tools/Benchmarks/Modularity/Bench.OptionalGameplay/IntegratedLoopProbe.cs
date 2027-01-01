using Smoke.Camera;
using Smoke.Combat;
using Smoke.Core;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Inventory;
using Smoke.Mathematics;
using Smoke.Persistence;
using Smoke.Physics;
using Smoke.Simulation;
using Smoke.World;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;

// Integrated 02-09 opt-in technical demonstration + automated headless verification & steady-state benchmark.
// Executes two distinct consumer routes (Route A: full progression + checkpoint return with stash/balance/encounter rollback;
// Route B: alternate consumer decisions with transition cancel, rejected swap, cinematic skip, full fresh-session restore
// over a reordered catalog, and late-participant failure rollback).
// Exits non-zero if any structural invariant, count, balance, event count, hash, or zero-allocation check diverges.
const int attrOutput = 1;
const int warmupIterations = 256;
const int steadyIterations = 10_000;
const int repetitions = 3;

var routeA = RunRouteA();
var routeB = RunRouteB(routeA.CheckpointBytes);

const string expectedRouteATrace =
    "load:persist+area-a,prepare:area-b,enter:area-b@north,checkpoint:saved,trigger:100,seq:1,seq:2,inspect:open,equip:core-mk2,upgrade:amp-1:lvl2,impact:182,encounter:complete,cinematic:complete,unload:area-a,checkpoint:restored";
const string expectedRouteBTrace =
    "load:persist+area-a,cancel:area-b,reject-swap:full-stash,recover-swap:ok,cinematic:skipped:20|40,fresh-restore:area-b@north,late-fail:preserved";

if (routeA.Trace != expectedRouteATrace)
    throw new InvalidOperationException($"Route A trace diverged.\nExpected: {expectedRouteATrace}\nObserved: {routeA.Trace}");
if (routeB.Trace != expectedRouteBTrace)
    throw new InvalidOperationException($"Route B trace diverged.\nExpected: {expectedRouteBTrace}\nObserved: {routeB.Trace}");
if (routeA.LiveBatchesAfterCleanup != 0 || routeB.LiveBatchesAfterCleanup != 0)
    throw new InvalidOperationException($"Leaked batches: A={routeA.LiveBatchesAfterCleanup}, B={routeB.LiveBatchesAfterCleanup}");

// Steady-state 0-allocation benchmark (256 warmup, 10,000 steps x 3 reps).
var bench = MeasureSteadyState(warmupIterations, steadyIterations, repetitions);
if (bench.AllocatedBytes != 0)
    throw new InvalidOperationException($"Steady-state hot loop allocated {bench.AllocatedBytes} B.");

Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"{{ \"probe\": \"Bench.IntegratedLoop\", \"routeA\": {{ \"hash\": \"{routeA.Hash:X16}\", \"actions\": {routeA.ActionCount}, \"finalBatches\": {routeA.LiveBatchesAfterCleanup}, \"trace\": \"{routeA.Trace}\" }}, \"routeB\": {{ \"hash\": \"{routeB.Hash:X16}\", \"actions\": {routeB.ActionCount}, \"finalBatches\": {routeB.LiveBatchesAfterCleanup}, \"trace\": \"{routeB.Trace}\" }}, \"steadyState\": {{ \"warmup\": {warmupIterations}, \"iterations\": {steadyIterations}, \"repetitions\": {repetitions}, \"medianMs\": {bench.MedianMs:F4}, \"allocatedBytes\": {bench.AllocatedBytes} }} }}"));

static StageCatalog CreateCatalog(bool reversedOrder = false)
{
    var areaA = new StageDefinition("area-a", [new EntryPointDefinition("spawn", new(0, 0, 0), Quaternion.Identity)]);
    var areaB = new StageDefinition("area-b", [new EntryPointDefinition("north", new(10, 0, 0), Quaternion.Identity)]);
    StageDefinition[] stages = reversedOrder ? [areaB, areaA] : [areaA, areaB];
    return new StageCatalog(
        stages,
        [
            new StageTransitionDefinition("area-a", "area-b", "north"),
            new StageTransitionDefinition("area-b", "area-a", "spawn")
        ]);
}

static EquipmentCatalog CreateEquipmentCatalog() => new(
    [
        new EquipmentSlotDefinition("core", 1, "socket_core", Matrix4x4.CreateTranslation(0, 1, 0))
    ],
    [
        new EquipmentPartDefinition("core-mk1", category: 1, [new(attrOutput, AttributeModifierOperation.Additive, 10.0)]),
        new EquipmentPartDefinition("core-mk2", category: 1, [new(attrOutput, AttributeModifierOperation.Additive, 30.0)])
    ]);

static UpgradeGraph CreateUpgradeGraph() => new(
    [
        new UpgradeNodeDefinition("amp-1", maxLevel: 2, levelCosts: [50, 75], perLevelModifiers: [new(attrOutput, AttributeModifierOperation.AdditivePercent, 0.2)])
    ]);

static EncounterDefinition CreateEncounterDefinition() => new(
    encounterId: 1,
    waves: [new(WaveId: 1, TotalToSpawn: 2, MaxConcurrentActive: 1), new(WaveId: 2, TotalToSpawn: 1, MaxConcurrentActive: 1)]);

static (string Trace, ulong Hash, int ActionCount, int LiveBatchesAfterCleanup, byte[] CheckpointBytes) RunRouteA()
{
    var trace = new List<string>();
    var renderer = new CountingRenderer();
    var residency = new SceneResidencyController(maxResidentScenes: 4);
    var catalog = CreateCatalog(reversedOrder: false);
    var bus = new GameEventBus();
    bus.Reserve<TriggerVolumeEvent>(16);
    var transitions = new StageTransitionCoordinator(catalog, residency, bus);
    var triggers = new WorldTriggerTracker(capacity: 4);
    var sequences = new WorldSequenceRunner(sequenceCapacity: 4);
    var equipment = new ModularEquipmentAssembly(CreateEquipmentCatalog(), [new AttributeDefinition(attrOutput, 100.0)]);
    var upgrades = new EquipmentUpgradeTracker(CreateUpgradeGraph());
    var encounter = new EncounterDirector(CreateEncounterDefinition());
    var stash = new EquipmentStash(capacity: 4);
    var economy = new ConsumerEconomyParticipant(stash, initialBalance: 150, ["core-mk1", "core-mk2"]);
    var marker = new SessionMarkerParticipant("session.marker") { Value = 1 };

    var checkpoint = new CheckpointCoordinator(catalog, "area-a", "spawn");
    checkpoint.RegisterParticipant(triggers);
    checkpoint.RegisterParticipant(sequences);
    checkpoint.RegisterParticipant(equipment);
    checkpoint.RegisterParticipant(upgrades);
    checkpoint.RegisterParticipant(encounter);
    checkpoint.RegisterParticipant(economy);
    checkpoint.RegisterParticipant(marker);

    // 02: Load persistent + Area A.
    var persist = new GameScene();
    persist.Add(Primitives.Cube(), new(-5, 0, 0));
    var hPersist = residency.Prepare("persistent", new PreparedScene(persist), isPersistent: true);
    residency.Commit(hPersist, renderer);

    var sceneA = new GameScene();
    sceneA.Add(Primitives.Cube(), Vector3.Zero);
    transitions.EnterDirect("area-a", "spawn", new PreparedScene(sceneA), renderer);
    if (bus.Count<StageTransitionCompletedEvent>() != 1)
        throw new InvalidOperationException("Expected 1 stage transition event after EnterDirect.");
    bus.ClearAll();
    trace.Add("load:persist+area-a");

    // 02+03: Prepare Area B while Area A remains functional, enter via "north".
    transitions.RequestTransition("area-b", "north", _ =>
    {
        var sb = new GameScene();
        sb.Add(Primitives.Cube(), new(10, 0, 0));
        return ValueTask.FromResult(new PreparedScene(sb));
    });
    transitions.WaitPendingPreparationAsync().AsTask().GetAwaiter().GetResult();
    trace.Add("prepare:area-b");

    if (transitions.CurrentStageId != "area-a")
        throw new InvalidOperationException("Area A should still be active prior to commit.");

    if (!transitions.TryCommitPending(renderer, out var entryB))
        throw new InvalidOperationException("Failed to commit Area B.");
    if (bus.Count<StageTransitionCompletedEvent>() != 1)
        throw new InvalidOperationException("Expected exactly 1 transition event on Area B commit.");
    bus.ClearAll();
    checkpoint.SetLocation("area-b", entryB.EntryId, simulationStep: 10);
    trace.Add($"enter:{transitions.CurrentStageId}@{entryB.EntryId}");

    // Establish non-empty pre-checkpoint state: installed core-mk1, core-mk2 in stash, upgrade amp-1 lvl 1 (cost 50 -> balance 100),
    // registered trigger/sequence, and an in-progress encounter (wave 0 with 1 active participant).
    stash.TryAdd("core-mk1");
    stash.TryAdd("core-mk2");
    if (!equipment.TryCommitInstall(equipment.PreviewInstall("core", "core-mk1"), stash))
        throw new InvalidOperationException("Failed to install initial core-mk1.");
    int balance = economy.Balance;
    if (!upgrades.TryCommitUpgrade(upgrades.PreviewUpgrade("amp-1", balance, equipment), ref balance, equipment))
        throw new InvalidOperationException("Failed to commit initial amp-1 level 1.");
    economy.Balance = balance;
    if (economy.Balance != 100 || stash.GetCount("core-mk2") != 1 || stash.GetCount("core-mk1") != 0)
        throw new InvalidOperationException("Unexpected pre-checkpoint economy state.");
    if (Math.Abs(equipment.EvaluateAttribute(attrOutput) - 132.0) > 1e-6)
        throw new InvalidOperationException($"Expected pre-checkpoint attribute 132.0, got {equipment.EvaluateAttribute(attrOutput)}.");

    triggers.Register(new TriggerVolumeDefinition(100, entryB.Position, new(2, 2, 2), OneShot: true));
    sequences.Register(new SequenceDefinition(200, [
        new SequenceStep(SequenceStepKind.InvokeAction, 1),
        new SequenceStep(SequenceStepKind.InvokeAction, 2)
    ], oneShot: true));

    encounter.TryStart();
    EncounterParticipantHandle wave0FirstHandle = default;
    encounter.Step(16_666, (_, _, h) => { wave0FirstHandle = h; return true; });
    if (encounter.State != EncounterState.Running || encounter.CurrentWaveIndex != 0 || encounter.ActiveParticipantCount != 1)
        throw new InvalidOperationException("Expected encounter running in wave 0 with 1 active participant before checkpoint.");

    // 03: Save checkpoint.
    byte[] savedCheckpoint = checkpoint.CaptureBytes(transitions);
    trace.Add("checkpoint:saved");

    // 04: Trigger volume starts one-shot sequence.
    triggers.Evaluate(entryB.Position, new SimulationTime(100_000), eventBus: bus, onEdge: e =>
    {
        if (e.Edge == TriggerEdgeKind.Enter)
        {
            trace.Add($"trigger:{e.TriggerId}");
            sequences.TryStart(200);
        }
    });
    sequences.Step(16_666, id => trace.Add($"seq:{id}"));

    // 05+06: Open 3D inspection, consume core-mk2 from stash, and buy amp-1 level 2 (cost 75 -> balance 25).
    var inspection = new EquipmentInspectionController();
    inspection.Open(renderer, new BoundingBox3(new(-1, -1, -1), new(1, 1, 1)), s =>
    {
        var e = s.Add(Primitives.Cube(), Vector3.Zero);
        return new Dictionary<string, Entity> { ["core"] = e };
    });
    trace.Add("inspect:open");
    inspection.BeginPartPreview("core", "core-mk2");
    if (!equipment.TryCommitInstall(equipment.PreviewInstall("core", "core-mk2"), stash))
        throw new InvalidOperationException("Failed to install core-mk2.");
    inspection.ConfirmPartPreview();
    if (stash.GetCount("core-mk2") != 0 || stash.GetCount("core-mk1") != 1)
        throw new InvalidOperationException("Expected core-mk2 consumed from stash and core-mk1 returned.");
    trace.Add("equip:core-mk2");

    balance = economy.Balance;
    if (!upgrades.TryCommitUpgrade(upgrades.PreviewUpgrade("amp-1", balance, equipment), ref balance, equipment))
        throw new InvalidOperationException("Failed to upgrade amp-1 to level 2.");
    economy.Balance = balance;
    if (economy.Balance != 25 || upgrades.GetLevel("amp-1") != 2)
        throw new InvalidOperationException("Expected balance 25 and amp-1 level 2 after upgrade.");
    trace.Add("upgrade:amp-1:lvl2");

    // Close without passing renderer to verify owner-based release.
    inspection.Close();
    if (inspection.HasExclusiveResources || renderer.LiveBatches != 2)
        throw new InvalidOperationException($"Expected inspection closed and 2 live batches, got {renderer.LiveBatches}.");

    // 07: Use upgraded equipment attribute ((100 + 30) * 1.4 = 182) in a real physics-occluded impact query!
    float power = (float)equipment.EvaluateAttribute(attrOutput);
    using var physics = new PhysicsWorld(new Vector3(0, -9.81f, 0));
    physics.AddStaticBox(size: new Vector3(4, 4, 1), position: new Vector3(0, 0, -6), Quaternion.Identity);
    ImpactTargetVolume[] targets = [new(10, 1, 1, new(0, 0, -3), new(0.8f, 0.8f, 0.8f))];
    Span<ImpactResolutionResult> hits = stackalloc ImpactResolutionResult[2];
    int hitCount = ImpactResolver.ResolveRayWithPhysics(
        physics,
        new ImpactQuery(Vector3.Zero, -Vector3.UnitZ, 20f, 0, power, 40f),
        CollisionLayer.WorldStatic,
        null,
        targets,
        hits,
        out _);
    if (hitCount != 1)
        throw new InvalidOperationException("Expected 1 impact hit.");
    trace.Add($"impact:{(int)MathF.Round(hits[0].ResolvedMagnitude)}");

    // 08: Complete the remaining waves of the in-progress encounter.
    EncounterParticipantHandle activeHandle = wave0FirstHandle;
    if (!encounter.NotifyParticipantExited(activeHandle))
        throw new InvalidOperationException("Expected wave 0 first participant exit to succeed.");
    encounter.Step(16_666, (_, _, h) => { activeHandle = h; return true; });
    if (!encounter.NotifyParticipantExited(activeHandle))
        throw new InvalidOperationException("Expected wave 0 second participant exit to succeed.");
    encounter.Step(16_666, (_, _, h) => { activeHandle = h; return true; });
    if (!encounter.NotifyParticipantExited(activeHandle))
        throw new InvalidOperationException("Expected wave 1 participant exit to succeed.");
    if (encounter.State != EncounterState.Completed || encounter.CompletionEmissionCount != 1)
        throw new InvalidOperationException("Encounter did not complete cleanly once.");
    trace.Add("encounter:complete");

    // 09: Execute cinematic sequence and verify camera restored.
    var cam0 = new Camera3D(new(0, 1, 5), Vector3.Zero, Vector3.UnitY, MathF.PI / 3f, 0.1f, 100f);
    var activeCam = cam0;
    var cine = new CinematicSequencer();
    var cineDef = new CinematicSequenceDefinition(1, 100_000,
        cameraKeys: [new(0, new(0, 2, 8), Vector3.Zero), new(100_000, new(4, 2, 8), Vector3.Zero)]);
    var sinks = new CinematicSinks(ApplyCamera: c => activeCam = c);
    cine.Play(cineDef, in cam0, in sinks);
    cine.Step(100_000, in sinks);
    if (cine.State != CinematicPlaybackState.Completed || activeCam != cam0)
        throw new InvalidOperationException("Cinematic did not restore camera.");
    trace.Add("cinematic:complete");

    // Verify Area A already unloaded (only persistent + area-b live = 2 batches).
    if (renderer.LiveBatches != 2)
        throw new InvalidOperationException($"Expected 2 live batches (persist + area-b), got {renderer.LiveBatches}.");
    trace.Add("unload:area-a");

    // Restore back to checkpoint and structurally verify equipment, stash, consumer balance, upgrades, and encounter rollback!
    checkpoint.RestoreBytes(savedCheckpoint);
    upgrades.ApplyToAssembly(equipment);
    if (checkpoint.StageId != "area-b" || checkpoint.EntryId != "north" || checkpoint.SimulationStep != 10)
        throw new InvalidOperationException("Checkpoint restore did not preserve stage/entry/step.");
    if (equipment.InstalledCount != 1 || !equipment.TryGetInstalledPart("core", out var restoredCore) || restoredCore != "core-mk1")
        throw new InvalidOperationException("Checkpoint restore did not revert equipment to core-mk1.");
    if (stash.GetCount("core-mk2") != 1 || stash.GetCount("core-mk1") != 0 || stash.TotalItems != 1)
        throw new InvalidOperationException("Checkpoint restore did not return consumed core-mk2 to consumer stash.");
    if (economy.Balance != 100)
        throw new InvalidOperationException($"Checkpoint restore did not restore consumer balance to 100 (got {economy.Balance}).");
    if (upgrades.GetLevel("amp-1") != 1 || Math.Abs(equipment.EvaluateAttribute(attrOutput) - 132.0) > 1e-6)
        throw new InvalidOperationException("Checkpoint restore did not revert permanent upgrade level and attribute.");
    if (encounter.State != EncounterState.Running || encounter.CurrentWaveIndex != 0 || encounter.ActiveParticipantCount != 1 || encounter.SpawnedInCurrentWave != 1)
        throw new InvalidOperationException("Checkpoint restore did not restore in-progress encounter state.");
    trace.Add("checkpoint:restored");

    residency.Shutdown();
    string joined = string.Join(",", trace);
    return (joined, Fnv1a64(joined), trace.Count, renderer.LiveBatches, savedCheckpoint);
}

static (string Trace, ulong Hash, int ActionCount, int LiveBatchesAfterCleanup) RunRouteB(byte[] checkpointFromRouteA)
{
    var trace = new List<string>();
    var renderer = new CountingRenderer();
    var residency = new SceneResidencyController(maxResidentScenes: 4);
    var catalog = CreateCatalog(reversedOrder: false);
    var transitions = new StageTransitionCoordinator(catalog, residency);

    var persist = new GameScene();
    persist.Add(Primitives.Cube(), new(-5, 0, 0));
    residency.Commit(residency.Prepare("persistent", new PreparedScene(persist), isPersistent: true), renderer);

    var sceneA = new GameScene();
    sceneA.Add(Primitives.Cube(), Vector3.Zero);
    transitions.EnterDirect("area-a", "spawn", new PreparedScene(sceneA), renderer);
    trace.Add("load:persist+area-a");

    // Cancel transition to Area B.
    transitions.RequestTransition("area-b", "north", _ => ValueTask.FromResult(new PreparedScene(new GameScene())));
    transitions.CancelPending(renderer);
    trace.Add("cancel:area-b");

    // Rejected swap due to full stash, then recover!
    var eq = new ModularEquipmentAssembly(CreateEquipmentCatalog(), [new AttributeDefinition(attrOutput, 100.0)]);
    eq.TryCommitInstall(eq.PreviewInstall("core", "core-mk1"));
    var fullStash = new EquipmentStash(capacity: 0);
    if (eq.TryRemove("core", fullStash))
        throw new InvalidOperationException("Expected removal into full stash to fail.");
    trace.Add("reject-swap:full-stash");
    var okStash = new EquipmentStash(capacity: 1);
    if (!eq.TryRemove("core", okStash))
        throw new InvalidOperationException("Expected removal into spacious stash to succeed.");
    trace.Add("recover-swap:ok");

    // Skip cinematic and verify ApplyOnSkip convergence.
    var cine = new CinematicSequencer();
    var cam0 = new Camera3D(new(0, 1, 5), Vector3.Zero, Vector3.UnitY, MathF.PI / 3f, 0.1f, 100f);
    var events = new List<int>();
    var cineDef = new CinematicSequenceDefinition(2, 500_000, eventCues: [
        new(100_000, 20, ApplyOnSkip: true),
        new(200_000, 30, ApplyOnSkip: false),
        new(400_000, 40, ApplyOnSkip: true)
    ]);
    var sinks = new CinematicSinks(DispatchEvent: id => events.Add(id));
    cine.Play(cineDef, in cam0, in sinks);
    cine.Skip(in sinks);
    trace.Add($"cinematic:skipped:{string.Join("|", events)}");

    residency.Shutdown();
    if (renderer.LiveBatches != 0)
        throw new InvalidOperationException($"Expected 0 live batches after initial Route B shutdown, got {renderer.LiveBatches}.");

    // Full fresh-session restore over a REORDERED catalog with all participants, previously unloaded target scene,
    // non-empty assembly, stash/balance, permanent upgrade, and in-progress encounter!
    var freshRenderer = new CountingRenderer();
    var freshResidency = new SceneResidencyController(maxResidentScenes: 4);
    var reorderedCatalog = CreateCatalog(reversedOrder: true);
    var freshBus = new GameEventBus();
    freshBus.Reserve<TriggerVolumeEvent>(16);
    var freshTransitions = new StageTransitionCoordinator(reorderedCatalog, freshResidency, freshBus);

    // Load persistent + area-a first so area-b is guaranteed unloaded prior to restore.
    var freshPersist = new GameScene();
    freshPersist.Add(Primitives.Cube(), new(-5, 0, 0));
    freshResidency.Commit(freshResidency.Prepare("persistent", new PreparedScene(freshPersist), isPersistent: true), freshRenderer);
    var freshSceneA = new GameScene();
    freshSceneA.Add(Primitives.Cube(), Vector3.Zero);
    freshTransitions.EnterDirect("area-a", "spawn", new PreparedScene(freshSceneA), freshRenderer, emitEvent: false);
    if (freshResidency.TryFindById("area-b", out _))
        throw new InvalidOperationException("area-b must be unloaded prior to fresh-session restore.");

    var freshTriggers = new WorldTriggerTracker(capacity: 4);
    freshTriggers.Register(new TriggerVolumeDefinition(100, new(10, 0, 0), new(2, 2, 2), OneShot: true));
    var freshSequences = new WorldSequenceRunner(sequenceCapacity: 4);
    freshSequences.Register(new SequenceDefinition(200, [
        new SequenceStep(SequenceStepKind.InvokeAction, 1),
        new SequenceStep(SequenceStepKind.InvokeAction, 2)
    ], oneShot: true));
    var freshEquipment = new ModularEquipmentAssembly(CreateEquipmentCatalog(), [new AttributeDefinition(attrOutput, 100.0)]);
    var freshUpgrades = new EquipmentUpgradeTracker(CreateUpgradeGraph());
    var freshEncounter = new EncounterDirector(CreateEncounterDefinition());
    var freshStash = new EquipmentStash(capacity: 4);
    var freshEconomy = new ConsumerEconomyParticipant(freshStash, initialBalance: 999, ["core-mk1", "core-mk2"]);
    var freshMarker = new SessionMarkerParticipant("session.marker") { Value = 99 };

    var freshCheckpoint = new CheckpointCoordinator(reorderedCatalog, "area-a", "spawn");
    freshCheckpoint.RegisterParticipant(freshTriggers);
    freshCheckpoint.RegisterParticipant(freshSequences);
    freshCheckpoint.RegisterParticipant(freshEquipment);
    freshCheckpoint.RegisterParticipant(freshUpgrades);
    freshCheckpoint.RegisterParticipant(freshEncounter);
    freshCheckpoint.RegisterParticipant(freshEconomy);
    freshCheckpoint.RegisterParticipant(freshMarker);

    var header = freshCheckpoint.RestoreBytes(checkpointFromRouteA);
    freshUpgrades.ApplyToAssembly(freshEquipment);

    // Re-enter the actual restored area and entry point on the live residency & transition coordinator.
    var restoredSceneB = new GameScene();
    restoredSceneB.Add(Primitives.Cube(), new(10, 0, 0));
    var restoredEntry = freshTransitions.EnterDirect(header.StageId, header.EntryId, new PreparedScene(restoredSceneB), freshRenderer, emitEvent: true);

    // Structural verification of restored session (independent of trace string).
    if (header.StageId != "area-b" || header.EntryId != "north" || header.SimulationStep != 10)
        throw new InvalidOperationException("Restored checkpoint header mismatch.");
    if (freshTransitions.CurrentStageId != "area-b" || freshTransitions.CurrentEntryId != "north" || restoredEntry.Position != new Vector3(10, 0, 0))
        throw new InvalidOperationException("Fresh transition coordinator did not enter restored stage/entry.");
    if (freshBus.Count<StageTransitionCompletedEvent>() != 1)
        throw new InvalidOperationException($"Expected exactly 1 stage transition event on restore, got {freshBus.Count<StageTransitionCompletedEvent>()}.");
    if (freshResidency.ActiveCount != 2 || freshRenderer.LiveBatches != 2 || freshResidency.TryFindById("area-a", out _))
        throw new InvalidOperationException("Expected persistent + area-b active (2 batches) with area-a unloaded.");
    if (freshEquipment.InstalledCount != 1 || !freshEquipment.TryGetInstalledPart("core", out var restoredPart) || restoredPart != "core-mk1")
        throw new InvalidOperationException("Restored equipment assembly did not contain core-mk1.");
    if (freshUpgrades.GetLevel("amp-1") != 1 || Math.Abs(freshEquipment.EvaluateAttribute(attrOutput) - 132.0) > 1e-6)
        throw new InvalidOperationException("Restored upgrade level or attribute value mismatch.");
    if (freshEconomy.Balance != 100 || freshStash.GetCount("core-mk2") != 1 || freshStash.TotalItems != 1)
        throw new InvalidOperationException("Restored stash/balance mismatch.");
    if (freshEncounter.State != EncounterState.Running || freshEncounter.CurrentWaveIndex != 0 || freshEncounter.ActiveParticipantCount != 1 || freshEncounter.SpawnedInCurrentWave != 1)
        throw new InvalidOperationException("Restored encounter state mismatch.");
    Span<EncounterParticipantHandle> activeHandles = stackalloc EncounterParticipantHandle[4];
    if (freshEncounter.CopyActiveHandles(activeHandles) != 1 || !activeHandles[0].IsValid)
        throw new InvalidOperationException("Restored encounter missing valid active participant handle.");
    if (freshMarker.Value != 1)
        throw new InvalidOperationException("Restored session marker mismatch.");
    trace.Add($"fresh-restore:{freshTransitions.CurrentStageId}@{freshTransitions.CurrentEntryId}");

    // Late participant failure: capture a different valid checkpoint payload (balance 250, area-a@spawn, marker 2),
    // then attempt to restore it while the late participant throws. Verify the entire prior session is preserved!
    var altCp = new CheckpointCoordinator(reorderedCatalog, "area-a", "spawn");
    var altTriggers = new WorldTriggerTracker(capacity: 4);
    var altSequences = new WorldSequenceRunner(sequenceCapacity: 4);
    var altEquipment = new ModularEquipmentAssembly(CreateEquipmentCatalog(), [new AttributeDefinition(attrOutput, 100.0)]);
    var altUpgrades = new EquipmentUpgradeTracker(CreateUpgradeGraph());
    var altEncounter = new EncounterDirector(CreateEncounterDefinition());
    var altStash = new EquipmentStash(capacity: 4);
    var altEconomy = new ConsumerEconomyParticipant(altStash, initialBalance: 250, ["core-mk1", "core-mk2"]);
    var altMarker = new SessionMarkerParticipant("session.marker") { Value = 2 };
    altCp.RegisterParticipant(altTriggers);
    altCp.RegisterParticipant(altSequences);
    altCp.RegisterParticipant(altEquipment);
    altCp.RegisterParticipant(altUpgrades);
    altCp.RegisterParticipant(altEncounter);
    altCp.RegisterParticipant(altEconomy);
    altCp.RegisterParticipant(altMarker);
    byte[] divergentCheckpoint = altCp.CaptureBytes();

    freshMarker.FailOnRead = true;
    bool threw = false;
    try
    {
        freshCheckpoint.RestoreBytes(divergentCheckpoint);
    }
    catch (InvalidOperationException)
    {
        threw = true;
    }
    freshMarker.FailOnRead = false;
    if (!threw)
        throw new InvalidOperationException("Expected late participant failure to throw InvalidOperationException.");

    // Verify all prior session participants and live stage were rolled back / preserved intact!
    freshUpgrades.ApplyToAssembly(freshEquipment);
    if (freshCheckpoint.StageId != "area-b" || freshCheckpoint.EntryId != "north" || freshCheckpoint.SimulationStep != 10)
        throw new InvalidOperationException("Late failure corrupted checkpoint location.");
    if (freshTransitions.CurrentStageId != "area-b" || freshBus.Count<StageTransitionCompletedEvent>() != 1)
        throw new InvalidOperationException("Late failure corrupted active stage or event count.");
    if (freshEquipment.InstalledCount != 1 || !freshEquipment.TryGetInstalledPart("core", out var keptPart) || keptPart != "core-mk1")
        throw new InvalidOperationException("Late failure corrupted equipment assembly.");
    if (freshUpgrades.GetLevel("amp-1") != 1 || Math.Abs(freshEquipment.EvaluateAttribute(attrOutput) - 132.0) > 1e-6)
        throw new InvalidOperationException("Late failure corrupted upgrades.");
    if (freshEconomy.Balance != 100 || freshStash.GetCount("core-mk2") != 1 || freshStash.TotalItems != 1)
        throw new InvalidOperationException("Late failure corrupted consumer stash/balance.");
    if (freshEncounter.State != EncounterState.Running || freshEncounter.ActiveParticipantCount != 1)
        throw new InvalidOperationException("Late failure corrupted in-progress encounter.");
    if (freshMarker.Value != 1 || freshRenderer.LiveBatches != 2)
        throw new InvalidOperationException("Late failure corrupted session marker or live batches.");
    trace.Add("late-fail:preserved");

    freshResidency.Shutdown();
    string joined = string.Join(",", trace);
    return (joined, Fnv1a64(joined), trace.Count, freshRenderer.LiveBatches);
}

static (double MedianMs, long AllocatedBytes) MeasureSteadyState(int warmup, int iters, int reps)
{
    var renderer = new CountingRenderer();
    var residency = new SceneResidencyController(maxResidentScenes: 2);
    var s = new GameScene();
    s.Add(Primitives.Cube(), Vector3.Zero);
    residency.Commit(residency.Prepare("bench", new PreparedScene(s)), renderer);

    var triggers = new WorldTriggerTracker(capacity: 2);
    triggers.Register(new TriggerVolumeDefinition(1, new(100, 0, 0), new(2, 2, 2)));
    var seq = new WorldSequenceRunner(sequenceCapacity: 2);
    var enc = new EncounterDirector(new EncounterDefinition(1, [new(1, 1, 1)]));
    ImpactTargetVolume[] targets = [new(1, 1, 1, new(0, 0, -5), new(1, 1, 1))];
    var query = new ImpactQuery(Vector3.Zero, -Vector3.UnitZ, 20f, 0, 50f, 10f);
    Span<ImpactResolutionResult> hits = stackalloc ImpactResolutionResult[2];

    EncounterSpawnCallback idleSpawn = static (_, _, _) => true;
    for (int i = 0; i < warmup; i++)
    {
        residency.DrawActive(renderer);
        triggers.Evaluate(Vector3.Zero, new SimulationTime(i * 16_666));
        seq.Step(16_666);
        enc.Step(16_666, idleSpawn);
        ImpactResolver.ResolveRay(in query, targets, ReadOnlySpan<ImpactTargetVolume>.Empty, hits, out _);
    }

    _ = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp());
    _ = GC.GetAllocatedBytesForCurrentThread();

    var times = new double[reps];
    long maxAlloc = 0;
    for (int r = 0; r < reps; r++)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < iters; i++)
        {
            residency.DrawActive(renderer);
            triggers.Evaluate(Vector3.Zero, new SimulationTime(i * 16_666));
            seq.Step(16_666);
            enc.Step(16_666, idleSpawn);
            ImpactResolver.ResolveRay(in query, targets, ReadOnlySpan<ImpactTargetVolume>.Empty, hits, out _);
        }
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        times[r] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (alloc > maxAlloc) maxAlloc = alloc;
    }

    residency.Shutdown(renderer);
    Array.Sort(times);
    return (times[reps / 2], maxAlloc);
}

static ulong Fnv1a64(string text)
{
    ulong hash = 14695981039346656037UL;
    foreach (byte b in Encoding.UTF8.GetBytes(text))
    {
        hash ^= b;
        hash *= 1099511628211UL;
    }
    return hash;
}

sealed class ConsumerEconomyParticipant(EquipmentStash stash, int initialBalance, string[] knownPartIds) : ISaveParticipant
{
    public string SectionId => "consumer.economy";
    public uint SchemaVersion => 1;
    public int Balance { get; set; } = initialBalance;

    public void WriteState(BinaryWriter writer)
    {
        writer.Write(Balance);
        writer.Write(knownPartIds.Length);
        for (int i = 0; i < knownPartIds.Length; i++)
        {
            writer.Write(knownPartIds[i]);
            writer.Write(stash.GetCount(knownPartIds[i]));
        }
    }

    public void ReadState(BinaryReader reader, uint schemaVersion)
    {
        if (schemaVersion != 1)
            throw new NotSupportedException($"Unsupported economy schema version {schemaVersion}.");
        int balance = reader.ReadInt32();
        int count = reader.ReadInt32();
        if (count < 0 || count > 64)
            throw new InvalidDataException("Invalid stash entry count.");
        var entries = new (string PartId, int Quantity)[count];
        int total = 0;
        for (int i = 0; i < count; i++)
        {
            string id = reader.ReadString();
            int qty = reader.ReadInt32();
            if (qty < 0)
                throw new InvalidDataException("Negative stash quantity.");
            total += qty;
            entries[i] = (id, qty);
        }
        if (total > stash.Capacity)
            throw new InvalidDataException("Saved stash exceeds capacity.");

        for (int i = 0; i < knownPartIds.Length; i++)
        {
            int cur = stash.GetCount(knownPartIds[i]);
            if (cur > 0)
                stash.TryRemove(knownPartIds[i], cur);
        }
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i].Quantity > 0)
                stash.TryAdd(entries[i].PartId, entries[i].Quantity);
        }
        Balance = balance;
    }
}

sealed class SessionMarkerParticipant(string sectionId) : ISaveParticipant
{
    public string SectionId { get; } = sectionId;
    public uint SchemaVersion => 1;
    public int Value { get; set; }
    public bool FailOnRead { get; set; }

    public void WriteState(BinaryWriter writer) => writer.Write(Value);

    public void ReadState(BinaryReader reader, uint schemaVersion)
    {
        int next = reader.ReadInt32();
        if (FailOnRead)
            throw new InvalidOperationException($"Injected late participant failure in '{SectionId}'.");
        Value = next;
    }
}

sealed class CountingRenderer : IViewportRenderer
{
    private int _next = 1;
    public int LiveBatches { get; private set; }
    public string DeviceName => "Counting";
    public uint Width => 1280;
    public uint Height => 720;
    public ulong PresentedFrameCount => 0;
    public string MeshName => string.Empty;
    public bool FrustumCullingEnabled { get; set; }
    public bool GpuInstancingEnabled { get; set; }
    public bool ShadowsEnabled { get; set; }
    public int ShadowCascadeCount { get; set; }
    public float ShadowDistance { get; set; }
    public int MsaaSampleCount { get; set; }
    public int ActiveMsaaSampleCount => 1;
    public bool PostProcessingEnabled { get; set; }
    public bool AmbientOcclusionEnabled { get; set; }
    public bool BloomEnabled { get; set; }
    public ViewportAtmosphere? Atmosphere { get; set; }
    public DirectionalLight Light { get; set; }
    public void SetBatchPreview(string name, Vector3 boundsMin, Vector3 boundsMax) { }
    public void SetLocalLights(ReadOnlySpan<LocalLight> lights) { }
    public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) { }
    public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) { }
    public void SetMeshInstance(int index, ViewportMeshInstance instance) { }
    public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
    public void SetCamera(in Camera3D camera) { }
    public void ClearCustomCamera() { }
    public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default)
    {
        LiveBatches++;
        return new MeshBatchHandle(_next++);
    }
    public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance) { }
    public bool RemoveMeshBatch(MeshBatchHandle batch) { LiveBatches--; return true; }
    public SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
    public void SetSkinnedMeshPalettes(SkinnedBatchHandle batch, ReadOnlySpan<Matrix4x4> palettes) { }
    public void SetSkinnedMeshInstance(SkinnedBatchHandle batch, int index, ViewportMeshInstance instance) { }
    public bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batch) => false;
    public void SetUIFontAtlases(MsdfFontAtlasSet atlases) { }
    public void SetUIDrawList(UIDrawList? drawList) { }
    public void RenderFrame(uint width, uint height) { }
    public void Dispose() { }
}
