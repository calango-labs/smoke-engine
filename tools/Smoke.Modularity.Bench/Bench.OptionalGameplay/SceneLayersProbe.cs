using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;

// Active probe: exercises GameScene + SceneLayerController with 1,024 roots
// (256 persistent, 384 in Area A, 384 in Area B, shared meshes + attached parts)
// plus scalability measurements across increasing independent population.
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
var areaAEntities = new Entity[areaACount];
var areaBEntities = new Entity[areaBCount];

long b0 = GC.GetAllocatedBytesForCurrentThread();
long t0 = Stopwatch.GetTimestamp();
var scene = new GameScene();
for (int i = 0; i < persistentCount; i++)
    scene.Add(cube, new(i, 0, 0));
for (int i = 0; i < areaACount; i++)
{
    var root = scene.Add(cube, new(i, 1, 0));
    if ((i & 7) == 0)
        scene.Attach(root, sphere, new(0, 1, 0));
    areaAEntities[i] = root;
}
for (int i = 0; i < areaBCount; i++)
{
    var root = scene.Add(cube, new(i, 2, 0));
    if ((i & 7) == 0)
        scene.Attach(root, sphere, new(0, 1, 0));
    areaBEntities[i] = root;
}
long constructBytes = GC.GetAllocatedBytesForCurrentThread() - b0;
double constructMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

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

// First full swap before warmup to verify dirty queue capacity does not allocate.
long bFirst = GC.GetAllocatedBytesForCurrentThread();
long tFirst = Stopwatch.GetTimestamp();
layers.Switch(areaA, areaB);
scene.Draw(renderer);
long firstSwapBytes = GC.GetAllocatedBytesForCurrentThread() - bFirst;
double firstSwapMs = Stopwatch.GetElapsedTime(tFirst).TotalMilliseconds;
long firstSwapUpdates = renderer.Updates;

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

var noChange = MeasureScenario("noChange", repetitions, () =>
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
    return (ms, alloc, renderer.Updates, renderer.Checksum);
});

var swapAb = MeasureScenario("swapAb", repetitions, () =>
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
    return (ms, alloc, renderer.Updates, renderer.Checksum);
});

var localAndMove = MeasureScenario("localAndMove", repetitions, () =>
{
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
var scale256 = MeasureScalability(256, areaACount, areaBCount, cube, sphere);
var scale2048 = MeasureScalability(2048, areaACount, areaBCount, cube, sphere);
var scale8192 = MeasureScalability(8192, areaACount, areaBCount, cube, sphere);

if (firstSwapBytes != 0 || noChange.AllocatedBytes != 0 || swapAb.AllocatedBytes != 0 || localAndMove.AllocatedBytes != 0)
    throw new InvalidOperationException(
        $"Unexpected managed allocations: firstSwap={firstSwapBytes}, noChange={noChange.AllocatedBytes}, swapAb={swapAb.AllocatedBytes}, localAndMove={localAndMove.AllocatedBytes}");
if (noChange.Updates != 0)
    throw new InvalidOperationException($"Expected 0 updates for no-change scenario, got {noChange.Updates}.");
if (scale256.UpdatesPerSwitch != scale2048.UpdatesPerSwitch || scale256.UpdatesPerSwitch != scale8192.UpdatesPerSwitch)
    throw new InvalidOperationException("Switch work depended on independent entity count.");

Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"{{ \"probe\": \"Bench.SceneLayers\", \"roots\": {persistentCount + areaACount + areaBCount}, \"persistent\": {persistentCount}, \"areaA\": {areaACount}, \"areaB\": {areaBCount}, \"batches\": {renderer.BatchCount}, \"instances\": {renderer.InstanceCount}, \"constructBytes\": {constructBytes}, \"constructMs\": {constructMs:F4}, \"layerConfigBytes\": {layerConfigBytes}, \"layerConfigMs\": {layerConfigMs:F4}, \"sealBytes\": {sealBytes}, \"sealMs\": {sealMs:F4}, \"initBytes\": {initBytes}, \"initMs\": {initMs:F4}, \"firstSwapBytes\": {firstSwapBytes}, \"firstSwapMs\": {firstSwapMs:F4}, \"firstSwapUpdates\": {firstSwapUpdates}, \"warmup\": {warmupIterations}, \"iterations\": {measuredIterations}, \"repetitions\": {repetitions}, \"scenarios\": {{ \"noChange\": {noChange.ToJson()}, \"swapAb\": {swapAb.ToJson()}, \"localAndMove\": {localAndMove.ToJson()} }}, \"scalability\": [ {scale256.ToJson()}, {scale2048.ToJson()}, {scale8192.ToJson()} ] }}"));

static ScalabilitySample MeasureScalability(int persistent, int countA, int countB, MeshVisual cube, MeshVisual sphere)
{
    var s = new GameScene();
    var r = new CountingRenderer();
    for (int i = 0; i < persistent; i++)
        s.Add(cube, new(i, 0, 0));

    var aList = new Entity[countA];
    var bList = new Entity[countB];
    for (int i = 0; i < countA; i++)
    {
        var e = s.Add(cube, new(i, 1, 0));
        if ((i & 7) == 0) s.Attach(e, sphere, new(0, 1, 0));
        aList[i] = e;
    }
    for (int i = 0; i < countB; i++)
    {
        var e = s.Add(cube, new(i, 2, 0));
        if ((i & 7) == 0) s.Attach(e, sphere, new(0, 1, 0));
        bList[i] = e;
    }

    long bCfg = GC.GetAllocatedBytesForCurrentThread();
    var ctrl = new SceneLayerController(s, layerCapacity: 2, memberCapacity: countA + countB);
    var lA = ctrl.CreateLayer(initiallyActive: true);
    var lB = ctrl.CreateLayer(initiallyActive: false);
    for (int i = 0; i < countA; i++) ctrl.Assign(lA, aList[i]);
    for (int i = 0; i < countB; i++) ctrl.Assign(lB, bList[i]);
    ctrl.Freeze();
    long cfgBytes = GC.GetAllocatedBytesForCurrentThread() - bCfg;

    s.Initialize(r);
    for (int i = 0; i < 64; i++)
    {
        ctrl.Switch(lA, lB);
        s.Draw(r);
        ctrl.Switch(lB, lA);
        s.Draw(r);
    }

    r.Reset();
    const int swaps = 1000;
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    bool aActive = true;
    for (int i = 0; i < swaps; i++)
    {
        if (aActive) ctrl.Switch(lA, lB);
        else ctrl.Switch(lB, lA);
        aActive = !aActive;
        s.Draw(r);
    }
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
    if (alloc != 0)
        throw new InvalidOperationException($"Scalability test allocated {alloc} bytes for persistent={persistent}.");
    return new ScalabilitySample(persistent, countA, countB, cfgBytes, r.Updates / swaps, ms, alloc);
}

static ScenarioStats MeasureScenario(string name, int reps, Func<(double Ms, long Alloc, long Updates, long Checksum)> run)
{
    var times = new double[reps];
    long maxAlloc = 0;
    long updates = 0;
    long checksum = 0;
    for (int r = 0; r < reps; r++)
    {
        var result = run();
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
    long ControllerConfigBytes,
    long UpdatesPerSwitch,
    double TotalMsFor1000Switches,
    long AllocatedBytes)
{
    public string ToJson() => string.Create(CultureInfo.InvariantCulture,
        $"{{ \"persistentRoots\": {PersistentRoots}, \"areaARoots\": {AreaARoots}, \"areaBRoots\": {AreaBRoots}, \"controllerConfigBytes\": {ControllerConfigBytes}, \"updatesPerSwitch\": {UpdatesPerSwitch}, \"totalMsFor1000Switches\": {TotalMsFor1000Switches:F4}, \"allocatedBytes\": {AllocatedBytes} }}");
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
