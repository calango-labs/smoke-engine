using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;

// Active probe: exercises GameScene + SceneLayerController with 1,024 roots
// (256 persistent, 384 in Area A, 384 in Area B, shared meshes + attached parts)
// plus scalability measurements across increasing independent population.
// Supports optional --inject-missed-switch to prove validation rejects omitted work.
bool injectMissedSwitch = Array.IndexOf(args, "--inject-missed-switch") >= 0;

const int persistentCount = 256;
const int areaACount = 384;
const int areaBCount = 384;
const int warmupIterations = 256;
const int measuredIterations = 10_000;
const int repetitions = 3;

var cube = Primitives.Cube();
var sphere = Primitives.Sphere(0.5f);

// Warm up process-wide static initializers and verify consumer transition story (A -> A+B -> B -> A).
{
    var demoScene = new GameScene();
    var demoRenderer = new CountingRenderer();
    var persistent = demoScene.Add(cube, new(0, 0, 0));
    var aRoot = demoScene.Add(cube, new(-2, 0, 0));
    demoScene.Attach(aRoot, sphere, new(0, 1, 0));
    var bRoot = demoScene.Add(cube, new(2, 0, 0));
    var demoLayers = new SceneLayerController(demoScene, layerCapacity: 2, memberCapacity: 2);
    var lA = demoLayers.CreateLayer(initiallyActive: true);
    var lB = demoLayers.CreateLayer(initiallyActive: false);
    demoLayers.Assign(lA, aRoot);
    demoLayers.Assign(lB, bRoot);
    demoLayers.Freeze();
    demoScene.Initialize(demoRenderer);
    if (!persistent.Visible || !aRoot.Visible || bRoot.Visible)
        throw new InvalidOperationException("Initial visibility mismatch.");
    demoLayers.Show(lB);
    demoScene.Draw(demoRenderer);
    if (!aRoot.Visible || !bRoot.Visible)
        throw new InvalidOperationException("A+B visibility mismatch.");
    demoLayers.Hide(lA);
    demoScene.Draw(demoRenderer);
    if (aRoot.Visible || !bRoot.Visible)
        throw new InvalidOperationException("B-only visibility mismatch.");
    demoLayers.Switch(lB, lA);
    demoScene.Draw(demoRenderer);
    if (!aRoot.Visible || bRoot.Visible || !persistent.Visible)
        throw new InvalidOperationException("Return-to-A visibility mismatch.");
}

var renderer = new CountingRenderer();
var persistentEntities = new Entity[persistentCount];
var areaAEntities = new Entity[areaACount];
var areaBEntities = new Entity[areaBCount];
int areaAAttachments = 0;
int areaBAttachments = 0;

long b0 = GC.GetAllocatedBytesForCurrentThread();
long t0 = Stopwatch.GetTimestamp();
var scene = new GameScene();
for (int i = 0; i < persistentCount; i++)
    persistentEntities[i] = scene.Add(cube, new(i, 0, 0));
for (int i = 0; i < areaACount; i++)
{
    var root = scene.Add(cube, new(i, 1, 0));
    if ((i & 7) == 0)
    {
        scene.Attach(root, sphere, new(0, 1, 0));
        areaAAttachments++;
    }
    areaAEntities[i] = root;
}
for (int i = 0; i < areaBCount; i++)
{
    var root = scene.Add(cube, new(i, 2, 0));
    if ((i & 7) == 0)
    {
        scene.Attach(root, sphere, new(0, 1, 0));
        areaBAttachments++;
    }
    areaBEntities[i] = root;
}
long constructBytes = GC.GetAllocatedBytesForCurrentThread() - b0;
double constructMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

long expectedUpdatesPerSwitch = (long)(areaACount + areaAAttachments) + (areaBCount + areaBAttachments);

long bLayerCfg = GC.GetAllocatedBytesForCurrentThread();
long tLayerCfg = Stopwatch.GetTimestamp();
var layers = new SceneLayerController(scene, layerCapacity: 2, memberCapacity: areaACount + areaBCount);
var areaA = layers.CreateLayer(initiallyActive: true);
var areaB = layers.CreateLayer(initiallyActive: false);
for (int i = 0; i < areaACount; i++)
    layers.Assign(areaA, areaAEntities[i]);
for (int i = 0; i < areaBCount; i++)
    layers.Assign(areaB, areaBEntities[i]);
layers.Freeze();
long layerConfigBytes = GC.GetAllocatedBytesForCurrentThread() - bLayerCfg;
double layerConfigMs = Stopwatch.GetElapsedTime(tLayerCfg).TotalMilliseconds;

long b1 = GC.GetAllocatedBytesForCurrentThread();
long t1 = Stopwatch.GetTimestamp();
scene.Seal();
long sealBytes = GC.GetAllocatedBytesForCurrentThread() - b1;
double sealMs = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;

long b2 = GC.GetAllocatedBytesForCurrentThread();
long t2 = Stopwatch.GetTimestamp();
scene.Initialize(renderer);
long initBytes = GC.GetAllocatedBytesForCurrentThread() - b2;
double initMs = Stopwatch.GetElapsedTime(t2).TotalMilliseconds;

// First full swap before warmup to verify dirty queue capacity does not allocate and updates match workload.
long bFirst = GC.GetAllocatedBytesForCurrentThread();
long tFirst = Stopwatch.GetTimestamp();
layers.Switch(areaA, areaB);
scene.Draw(renderer);
long firstSwapBytes = GC.GetAllocatedBytesForCurrentThread() - bFirst;
double firstSwapMs = Stopwatch.GetElapsedTime(tFirst).TotalMilliseconds;
long firstSwapUpdates = renderer.Updates;

if (firstSwapUpdates != expectedUpdatesPerSwitch)
    throw new InvalidOperationException($"First swap expected {expectedUpdatesPerSwitch} updates, got {firstSwapUpdates}.");
VerifyVisibility(persistentEntities, expected: true, "firstSwap.persistent");
VerifyVisibility(areaAEntities, expected: false, "firstSwap.areaA");
VerifyVisibility(areaBEntities, expected: true, "firstSwap.areaB");

// Restore A active, B hidden.
layers.Switch(areaB, areaA);
scene.Draw(renderer);

// Warmup.
for (int i = 0; i < warmupIterations; i++)
{
    layers.Switch(areaA, areaB);
    scene.Draw(renderer);
    layers.Switch(areaB, areaA);
    scene.Draw(renderer);
}

var noChange = MeasureScenario("noChange", repetitions, expectedUpdates: 0, () =>
{
    renderer.Reset();
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < measuredIterations; i++)
    {
        layers.Show(areaA);
        layers.Hide(areaB);
        layers.Switch(areaA, areaA);
        scene.Draw(renderer);
    }
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
    VerifyVisibility(persistentEntities, expected: true, "noChange.persistent");
    VerifyVisibility(areaAEntities, expected: true, "noChange.areaA");
    VerifyVisibility(areaBEntities, expected: false, "noChange.areaB");
    return (ms, alloc, renderer.Updates, renderer.Checksum);
});

long expectedSwapAbUpdates = (long)measuredIterations * expectedUpdatesPerSwitch;
var swapAb = MeasureScenario("swapAb", repetitions, expectedUpdates: expectedSwapAbUpdates, () =>
{
    renderer.Reset();
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    bool aActive = true;
    for (int i = 0; i < measuredIterations; i++)
    {
        if (aActive)
            layers.Switch(areaA, areaB);
        else
            layers.Switch(areaB, areaA);
        aActive = !aActive;
        scene.Draw(renderer);
    }
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
    VerifyVisibility(persistentEntities, expected: true, "swapAb.persistent");
    VerifyVisibility(areaAEntities, expected: aActive, "swapAb.areaA");
    VerifyVisibility(areaBEntities, expected: !aActive, "swapAb.areaB");
    return (ms, alloc, renderer.Updates, renderer.Checksum);
});

long expectedLocalAndMoveUpdates = ComputeExpectedLocalAndMoveUpdates(measuredIterations);
var localAndMove = MeasureScenario("localAndMove", repetitions, expectedUpdates: expectedLocalAndMoveUpdates, () =>
{
    for (int i = 0; i < 64; i++)
    {
        areaAEntities[i].Position = new(i, 1f, 0f);
        layers.SetLocalVisible(areaAEntities[i], true);
    }
    scene.Draw(renderer);

    renderer.Reset();
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < measuredIterations; i++)
    {
        int idx = i & 63;
        int phase = i >> 6;
        areaAEntities[idx].Position = new(idx, 1f + (phase & 3) * 0.25f, 0f);
        layers.SetLocalVisible(areaAEntities[idx], (phase & 1) == 0);
        scene.Draw(renderer);
    }
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
    return (ms, alloc, renderer.Updates, renderer.Checksum);
});

// Scalability check: fixed A (384) and B (384), grow independent persistent roots (256, 2048, 8192).
var scale256 = MeasureScalability(256, areaACount, areaBCount, repetitions, cube, sphere, injectMissedSwitch);
var scale2048 = MeasureScalability(2048, areaACount, areaBCount, repetitions, cube, sphere, injectMissedSwitch: false);
var scale8192 = MeasureScalability(8192, areaACount, areaBCount, repetitions, cube, sphere, injectMissedSwitch: false);

if (firstSwapBytes != 0 || noChange.AllocatedBytes != 0 || swapAb.AllocatedBytes != 0 || localAndMove.AllocatedBytes != 0)
    throw new InvalidOperationException(
        $"Unexpected managed allocations: firstSwap={firstSwapBytes}, noChange={noChange.AllocatedBytes}, swapAb={swapAb.AllocatedBytes}, localAndMove={localAndMove.AllocatedBytes}");
if (scale256.TotalUpdatesFor1000Switches != scale2048.TotalUpdatesFor1000Switches ||
    scale256.TotalUpdatesFor1000Switches != scale8192.TotalUpdatesFor1000Switches)
    throw new InvalidOperationException("Switch renderer updates depended on independent entity count.");

Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"{{ \"probe\": \"Bench.SceneLayers\", \"roots\": {persistentCount + areaACount + areaBCount}, \"persistent\": {persistentCount}, \"areaA\": {areaACount}, \"areaB\": {areaBCount}, \"batches\": {renderer.BatchCount}, \"instances\": {renderer.InstanceCount}, \"expectedUpdatesPerSwitch\": {expectedUpdatesPerSwitch}, \"constructBytes\": {constructBytes}, \"constructMs\": {constructMs:F4}, \"layerConfigBytes\": {layerConfigBytes}, \"layerConfigMs\": {layerConfigMs:F4}, \"sealBytes\": {sealBytes}, \"sealMs\": {sealMs:F4}, \"initBytes\": {initBytes}, \"initMs\": {initMs:F4}, \"firstSwapBytes\": {firstSwapBytes}, \"firstSwapMs\": {firstSwapMs:F4}, \"firstSwapUpdates\": {firstSwapUpdates}, \"warmup\": {warmupIterations}, \"iterations\": {measuredIterations}, \"repetitions\": {repetitions}, \"scalabilityEvidenceNote\": \"Exact renderer update totals prove every managed root+attachment was updated on every switch; managed layer member counts prove traversed CSR ranges are independent of persistent roots; repeated wall-clock timings observe end-to-end switch+Draw duration.\", \"scenarios\": {{ \"noChange\": {noChange.ToJson()}, \"swapAb\": {swapAb.ToJson()}, \"localAndMove\": {localAndMove.ToJson()} }}, \"scalability\": [ {scale256.ToJson()}, {scale2048.ToJson()}, {scale8192.ToJson()} ] }}"));

static long ComputeExpectedLocalAndMoveUpdates(int iterations)
{
    var pos = new Vector3[64];
    var vis = new bool[64];
    for (int i = 0; i < 64; i++)
    {
        pos[i] = new(i, 1f, 0f);
        vis[i] = true;
    }

    long expected = 0;
    for (int i = 0; i < iterations; i++)
    {
        int idx = i & 63;
        int phase = i >> 6;
        var nextPos = new Vector3(idx, 1f + (phase & 3) * 0.25f, 0f);
        bool nextVis = (phase & 1) == 0;
        if (nextPos != pos[idx] || nextVis != vis[idx])
        {
            pos[idx] = nextPos;
            vis[idx] = nextVis;
            expected += (idx & 7) == 0 ? 2 : 1;
        }
    }
    return expected;
}

static void VerifyVisibility(Entity[] entities, bool expected, string label)
{
    for (int i = 0; i < entities.Length; i++)
    {
        if (entities[i].Visible != expected)
            throw new InvalidOperationException($"Visibility mismatch at {label}[{i}]: expected {expected}, got {entities[i].Visible}.");
    }
}

static ScalabilitySample MeasureScalability(int persistent, int countA, int countB, int reps, MeshVisual cube, MeshVisual sphere, bool injectMissedSwitch)
{
    var s = new GameScene();
    var r = new CountingRenderer();
    var persistentList = new Entity[persistent];
    for (int i = 0; i < persistent; i++)
        persistentList[i] = s.Add(cube, new(i, 0, 0));

    var aList = new Entity[countA];
    var bList = new Entity[countB];
    int aAtt = 0;
    int bAtt = 0;
    for (int i = 0; i < countA; i++)
    {
        var e = s.Add(cube, new(i, 1, 0));
        if ((i & 7) == 0)
        {
            s.Attach(e, sphere, new(0, 1, 0));
            aAtt++;
        }
        aList[i] = e;
    }
    for (int i = 0; i < countB; i++)
    {
        var e = s.Add(cube, new(i, 2, 0));
        if ((i & 7) == 0)
        {
            s.Attach(e, sphere, new(0, 1, 0));
            bAtt++;
        }
        bList[i] = e;
    }

    long expectedPerSwitch = (long)(countA + aAtt) + (countB + bAtt);
    const int swaps = 1000;
    long expectedTotalUpdates = expectedPerSwitch * swaps;

    long bCfg = GC.GetAllocatedBytesForCurrentThread();
    var ctrl = new SceneLayerController(s, layerCapacity: 2, memberCapacity: countA + countB);
    var lA = ctrl.CreateLayer(initiallyActive: true);
    var lB = ctrl.CreateLayer(initiallyActive: false);
    for (int i = 0; i < countA; i++) ctrl.Assign(lA, aList[i]);
    for (int i = 0; i < countB; i++) ctrl.Assign(lB, bList[i]);
    ctrl.Freeze();
    long cfgBytes = GC.GetAllocatedBytesForCurrentThread() - bCfg;

    int traversedRootsPerSwitch = ctrl.GetEntityCount(lA) + ctrl.GetEntityCount(lB);
    if (traversedRootsPerSwitch != countA + countB)
        throw new InvalidOperationException($"Expected {countA + countB} managed roots, got {traversedRootsPerSwitch}.");

    s.Initialize(r);
    for (int i = 0; i < 64; i++)
    {
        ctrl.Switch(lA, lB);
        s.Draw(r);
        ctrl.Switch(lB, lA);
        s.Draw(r);
    }

    var times = new double[reps];
    long maxAlloc = 0;
    long observedTotalUpdates = 0;
    long checksum = 0;

    for (int rep = 0; rep < reps; rep++)
    {
        r.Reset();
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        bool aActive = true;
        for (int i = 0; i < swaps; i++)
        {
            if (injectMissedSwitch && rep == 0 && i == swaps - 1)
            {
                // Deliberately omit the final switch to verify that exact-total and final-state checks fail.
                s.Draw(r);
                continue;
            }

            if (aActive) ctrl.Switch(lA, lB);
            else ctrl.Switch(lB, lA);
            aActive = !aActive;
            s.Draw(r);
        }
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        if (alloc != 0)
            throw new InvalidOperationException($"Scalability test allocated {alloc} bytes for persistent={persistent} rep={rep}.");
        if (r.Updates != expectedTotalUpdates)
            throw new InvalidOperationException(
                $"Scalability test persistent={persistent} rep={rep} expected exact total {expectedTotalUpdates} renderer updates, got {r.Updates}.");
        if (r.Checksum == 0)
            throw new InvalidOperationException($"Scalability test persistent={persistent} rep={rep} produced zero checksum.");
        if (rep > 0 && r.Checksum != checksum)
            throw new InvalidOperationException($"Scalability test persistent={persistent} rep={rep} checksum diverged.");

        VerifyVisibility(persistentList, expected: true, $"scale({persistent}).persistent");
        VerifyVisibility(aList, expected: true, $"scale({persistent}).areaA");
        VerifyVisibility(bList, expected: false, $"scale({persistent}).areaB");

        times[rep] = ms;
        if (alloc > maxAlloc) maxAlloc = alloc;
        observedTotalUpdates = r.Updates;
        checksum = r.Checksum;
    }

    Array.Sort(times);
    double sum = 0;
    for (int i = 0; i < reps; i++) sum += times[i];
    double meanMs = sum / reps;
    double medianMs = times[reps / 2];

    return new ScalabilitySample(
        persistent,
        countA,
        countB,
        traversedRootsPerSwitch,
        cfgBytes,
        expectedPerSwitch,
        observedTotalUpdates,
        meanMs,
        medianMs,
        times[0],
        times[reps - 1],
        maxAlloc);
}

static ScenarioStats MeasureScenario(string name, int reps, long expectedUpdates, Func<(double Ms, long Alloc, long Updates, long Checksum)> run)
{
    var times = new double[reps];
    long maxAlloc = 0;
    long updates = 0;
    long checksum = 0;
    for (int r = 0; r < reps; r++)
    {
        var result = run();
        if (result.Updates != expectedUpdates)
            throw new InvalidOperationException($"Scenario '{name}' rep {r} expected {expectedUpdates} updates, got {result.Updates}.");
        if (r > 0 && result.Checksum != checksum)
            throw new InvalidOperationException($"Scenario '{name}' rep {r} checksum diverged: expected {checksum}, got {result.Checksum}.");
        times[r] = result.Ms;
        if (result.Alloc > maxAlloc)
            maxAlloc = result.Alloc;
        updates = result.Updates;
        checksum = result.Checksum;
    }
    Array.Sort(times);
    double sum = 0;
    for (int i = 0; i < reps; i++)
        sum += times[i];
    double mean = sum / reps;
    double variance = 0;
    for (int i = 0; i < reps; i++)
    {
        double d = times[i] - mean;
        variance += d * d;
    }
    double stddev = Math.Sqrt(variance / reps);
    return new ScenarioStats(name, mean, times[reps / 2], times[0], times[reps - 1], stddev, maxAlloc, updates, checksum);
}

readonly record struct ScalabilitySample(
    int PersistentRoots,
    int AreaARoots,
    int AreaBRoots,
    int TraversedManagedRootsPerSwitch,
    long ControllerConfigBytes,
    long UpdatesPerSwitch,
    long TotalUpdatesFor1000Switches,
    double MeanMsFor1000Switches,
    double MedianMsFor1000Switches,
    double MinMsFor1000Switches,
    double MaxMsFor1000Switches,
    long AllocatedBytes)
{
    public string ToJson() => string.Create(CultureInfo.InvariantCulture,
        $"{{ \"persistentRoots\": {PersistentRoots}, \"areaARoots\": {AreaARoots}, \"areaBRoots\": {AreaBRoots}, \"traversedManagedRootsPerSwitch\": {TraversedManagedRootsPerSwitch}, \"controllerConfigBytes\": {ControllerConfigBytes}, \"updatesPerSwitch\": {UpdatesPerSwitch}, \"totalUpdatesFor1000Switches\": {TotalUpdatesFor1000Switches}, \"meanMsFor1000Switches\": {MeanMsFor1000Switches:F4}, \"medianMsFor1000Switches\": {MedianMsFor1000Switches:F4}, \"minMsFor1000Switches\": {MinMsFor1000Switches:F4}, \"maxMsFor1000Switches\": {MaxMsFor1000Switches:F4}, \"allocatedBytes\": {AllocatedBytes} }}");
}

readonly record struct ScenarioStats(
    string Name,
    double MeanMs,
    double MedianMs,
    double MinMs,
    double MaxMs,
    double StdDevMs,
    long AllocatedBytes,
    long Updates,
    long Checksum)
{
    public string ToJson() => string.Create(CultureInfo.InvariantCulture,
        $"{{ \"meanMs\": {MeanMs:F4}, \"medianMs\": {MedianMs:F4}, \"minMs\": {MinMs:F4}, \"maxMs\": {MaxMs:F4}, \"stdDevMs\": {StdDevMs:F4}, \"allocatedBytes\": {AllocatedBytes}, \"updates\": {Updates}, \"checksum\": {Checksum} }}");
}

sealed class CountingRenderer : IViewportRenderer
{
    public int BatchCount { get; private set; }
    public int InstanceCount { get; private set; }
    public long Updates { get; private set; }
    public long Checksum { get; private set; }

    public void Reset()
    {
        Updates = 0;
        Checksum = 0;
    }

    public string DeviceName => "Counting";
    public uint Width => 1280;
    public uint Height => 720;
    public ulong PresentedFrameCount { get; private set; }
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
    public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
        ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default)
    {
        BatchCount++;
        InstanceCount += poses.Length;
        return new MeshBatchHandle(BatchCount);
    }
    public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance)
    {
        Updates++;
        Checksum += batch.Value + index + (instance.Visible ? 1 : 0);
    }
    public bool RemoveMeshBatch(MeshBatchHandle batch) => false;
    public SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax,
        ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
    public void SetSkinnedMeshPalettes(SkinnedBatchHandle batch, ReadOnlySpan<Matrix4x4> palettes) { }
    public void SetSkinnedMeshInstance(SkinnedBatchHandle batch, int index, ViewportMeshInstance instance) { }
    public bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batch) => false;
    public void SetUIFontAtlases(MsdfFontAtlasSet atlases) { }
    public void SetUIDrawList(UIDrawList? drawList) { }
    public void RenderFrame(uint width, uint height) => PresentedFrameCount++;
    public void Dispose() { }
}
