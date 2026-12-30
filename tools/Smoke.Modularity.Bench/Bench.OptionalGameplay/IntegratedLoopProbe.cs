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
// Executes two distinct consumer routes (Route A: full progression + checkpoint return; Route B: alternate
// consumer decisions with transition cancel, rejected swap, cinematic skip, and fresh-session restore).
// Exits non-zero if any trace, state, balance, hash, or zero-allocation invariant diverges.
const int attrOutput = 1;
const int warmupIterations = 256;
const int steadyIterations = 10_000;
const int repetitions = 3;

var routeA = RunRouteA();
var routeB = RunRouteB(routeA.CheckpointBytes);

const string expectedRouteATrace =
    "load:persist+area-a,prepare:area-b,enter:area-b@north,checkpoint:saved,trigger:100,seq:1,seq:2,inspect:open,equip:core-mk2,upgrade:amp-1,impact:156,encounter:complete,cinematic:complete,unload:area-a,checkpoint:restored";
const string expectedRouteBTrace =
    "load:persist+area-a,cancel:area-b,reject-swap:full-stash,recover-swap:ok,cinematic:skipped:20|40,fresh-restore:area-b@north";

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

static StageCatalog CreateCatalog() => new(
    [
        new StageDefinition("area-a", [new EntryPointDefinition("spawn", new(0, 0, 0), Quaternion.Identity)]),
        new StageDefinition("area-b", [new EntryPointDefinition("north", new(10, 0, 0), Quaternion.Identity)])
    ],
    [
        new StageTransitionDefinition("area-a", "area-b", "north"),
        new StageTransitionDefinition("area-b", "area-a", "spawn")
    ]);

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
        new UpgradeNodeDefinition("amp-1", maxLevel: 1, levelCosts: [50], perLevelModifiers: [new(attrOutput, AttributeModifierOperation.AdditivePercent, 0.2)])
    ]);

static (string Trace, ulong Hash, int ActionCount, int LiveBatchesAfterCleanup, byte[] CheckpointBytes) RunRouteA()
{
    var trace = new List<string>();
    var renderer = new CountingRenderer();
    var residency = new SceneResidencyController(maxResidentScenes: 4);
    var catalog = CreateCatalog();
    var bus = new GameEventBus();
    bus.Reserve<TriggerVolumeEvent>(16);
    var transitions = new StageTransitionCoordinator(catalog, residency, bus);
    var triggers = new WorldTriggerTracker(capacity: 4);
    var sequences = new WorldSequenceRunner(sequenceCapacity: 4);
    var equipment = new ModularEquipmentAssembly(CreateEquipmentCatalog(), [new AttributeDefinition(attrOutput, 100.0)]);
    var upgrades = new EquipmentUpgradeTracker(CreateUpgradeGraph());
    var checkpoint = new CheckpointCoordinator(catalog, "area-a", "spawn");
    checkpoint.RegisterParticipant(triggers);
    checkpoint.RegisterParticipant(sequences);
    checkpoint.RegisterParticipant(equipment);
    checkpoint.RegisterParticipant(upgrades);

    // 02: Load persistent + Area A.
    var persist = new GameScene();
    persist.Add(Primitives.Cube(), new(-5, 0, 0));
    var hPersist = residency.Prepare("persistent", new PreparedScene(persist), isPersistent: true);
    residency.Commit(hPersist, renderer);

    var sceneA = new GameScene();
    sceneA.Add(Primitives.Cube(), Vector3.Zero);
    transitions.EnterDirect("area-a", "spawn", new PreparedScene(sceneA), renderer);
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

    // Verify Area A still active before commit.
    if (transitions.CurrentStageId != "area-a")
        throw new InvalidOperationException("Area A should still be active prior to commit.");

    if (!transitions.TryCommitPending(renderer, out var entryB))
        throw new InvalidOperationException("Failed to commit Area B.");
    checkpoint.SetLocation("area-b", entryB.EntryId, simulationStep: 10);
    trace.Add($"enter:{transitions.CurrentStageId}@{entryB.EntryId}");

    // 03: Save checkpoint.
    byte[] savedCheckpoint = checkpoint.CaptureBytes(transitions);
    trace.Add("checkpoint:saved");

    // 04: Trigger volume starts one-shot sequence.
    triggers.Register(new TriggerVolumeDefinition(100, entryB.Position, new(2, 2, 2), OneShot: true));
    sequences.Register(new SequenceDefinition(200, [
        new SequenceStep(SequenceStepKind.InvokeAction, 1),
        new SequenceStep(SequenceStepKind.InvokeAction, 2)
    ], oneShot: true));
    triggers.Evaluate(entryB.Position, new SimulationTime(100_000), eventBus: bus, onEdge: e =>
    {
        if (e.Edge == TriggerEdgeKind.Enter)
        {
            trace.Add($"trigger:{e.TriggerId}");
            sequences.TryStart(200);
        }
    });
    sequences.Step(16_666, id => trace.Add($"seq:{id}"));

    // 05+06: Open 3D inspection, install part & permanent upgrade.
    var inspection = new EquipmentInspectionController();
    inspection.Open(renderer, new BoundingBox3(new(-1, -1, -1), new(1, 1, 1)), s =>
    {
        var e = s.Add(Primitives.Cube(), Vector3.Zero);
        return new Dictionary<string, Entity> { ["core"] = e };
    });
    trace.Add("inspect:open");
    inspection.BeginPartPreview("core", "core-mk2");
    var stash = new EquipmentStash(capacity: 2);
    stash.TryAdd("core-mk2");
    if (!equipment.TryCommitInstall(equipment.PreviewInstall("core", "core-mk2"), stash))
        throw new InvalidOperationException("Failed to install core-mk2.");
    inspection.ConfirmPartPreview();
    trace.Add("equip:core-mk2");

    int balance = 100;
    if (!upgrades.TryCommitUpgrade(upgrades.PreviewUpgrade("amp-1", balance, equipment), ref balance, equipment))
        throw new InvalidOperationException("Failed to upgrade amp-1.");
    trace.Add("upgrade:amp-1");
    inspection.Close(renderer);

    // 07: Use upgraded equipment attribute ((100 + 30) * 1.2 = 156) in a real physics-occluded impact query!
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

    // 08: Complete 2-wave encounter.
    var encounter = new EncounterDirector(new EncounterDefinition(1, [new(1, 1, 1), new(2, 1, 1)]));
    encounter.TryStart();
    EncounterParticipantHandle activeHandle = default;
    encounter.Step(16_666, (_, _, h) => { activeHandle = h; return true; });
    encounter.NotifyParticipantExited(activeHandle);
    encounter.Step(16_666, (_, _, h) => { activeHandle = h; return true; });
    encounter.NotifyParticipantExited(activeHandle);
    if (encounter.State != EncounterState.Completed)
        throw new InvalidOperationException("Encounter did not complete.");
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

    // Restore back to checkpoint!
    checkpoint.RestoreBytes(savedCheckpoint);
    upgrades.ApplyToAssembly(equipment);
    if (checkpoint.StageId != "area-b" || equipment.InstalledCount != 0 || upgrades.GetLevel("amp-1") != 0)
        throw new InvalidOperationException("Checkpoint restore did not revert post-checkpoint mutations.");
    trace.Add("checkpoint:restored");

    residency.Shutdown(renderer);
    string joined = string.Join(",", trace);
    return (joined, Fnv1a64(joined), trace.Count, renderer.LiveBatches, savedCheckpoint);
}

static (string Trace, ulong Hash, int ActionCount, int LiveBatchesAfterCleanup) RunRouteB(byte[] checkpointFromRouteA)
{
    var trace = new List<string>();
    var renderer = new CountingRenderer();
    var residency = new SceneResidencyController(maxResidentScenes: 4);
    var catalog = CreateCatalog();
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

    // Restore Route A's checkpoint in a completely fresh session!
    var freshCheckpoint = new CheckpointCoordinator(catalog, "area-a", "spawn");
    var header = freshCheckpoint.RestoreBytes(checkpointFromRouteA);
    trace.Add($"fresh-restore:{header.StageId}@{header.EntryId}");

    residency.Shutdown(renderer);
    string joined = string.Join(",", trace);
    return (joined, Fnv1a64(joined), trace.Count, renderer.LiveBatches);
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
