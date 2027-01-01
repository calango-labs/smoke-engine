using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;

// Control probe: exercises GameScene with 1,024 roots (256 persistent, 384 group A, 384 group B)
// without referencing SceneLayerController or SceneLayer.
const int persistentCount = 256;
const int areaACount = 384;
const int areaBCount = 384;
const int warmupIterations = 256;
const int measuredIterations = 10_000;
const int repetitions = 3;

var cube = Primitives.Cube();
var sphere = Primitives.Sphere(0.5f);

// Warm up process-wide static initializers with a disposable scene.
{
    var warmScene = new GameScene();
    var warmRenderer = new CountingRenderer();
    var e = warmScene.Add(cube, Vector3.Zero);
    warmScene.Attach(e, sphere, new(0, 1, 0));
    warmScene.Initialize(warmRenderer);
    e.Visible = false;
    warmScene.Draw(warmRenderer);
}

var renderer = new CountingRenderer();
var persistentEntities = new Entity[persistentCount];
var areaA = new Entity[areaACount];
var areaB = new Entity[areaBCount];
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
    areaA[i] = root;
}
for (int i = 0; i < areaBCount; i++)
{
    var root = scene.Add(cube, new(i, 2, 0));
    if ((i & 7) == 0)
    {
        scene.Attach(root, sphere, new(0, 1, 0));
        areaBAttachments++;
    }
    root.Visible = false;
    areaB[i] = root;
}
long constructBytes = GC.GetAllocatedBytesForCurrentThread() - b0;
double constructMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

long expectedUpdatesPerSwitch = (long)(areaACount + areaAAttachments) + (areaBCount + areaBAttachments);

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
ToggleGroups(areaA, false, areaB, true);
scene.Draw(renderer);
long firstSwapBytes = GC.GetAllocatedBytesForCurrentThread() - bFirst;
double firstSwapMs = Stopwatch.GetElapsedTime(tFirst).TotalMilliseconds;
long firstSwapUpdates = renderer.Updates;

if (firstSwapUpdates != expectedUpdatesPerSwitch)
    throw new InvalidOperationException($"First swap expected {expectedUpdatesPerSwitch} updates, got {firstSwapUpdates}.");
VerifyVisibility(persistentEntities, expected: true, "firstSwap.persistent");
VerifyVisibility(areaA, expected: false, "firstSwap.areaA");
VerifyVisibility(areaB, expected: true, "firstSwap.areaB");

// Restore A active, B hidden.
ToggleGroups(areaB, false, areaA, true);
scene.Draw(renderer);

// Warmup.
for (int i = 0; i < warmupIterations; i++)
{
    ToggleGroups(areaA, false, areaB, true);
    scene.Draw(renderer);
    ToggleGroups(areaB, false, areaA, true);
    scene.Draw(renderer);
}

var noChange = MeasureScenario("noChange", repetitions, expectedUpdates: 0, () =>
{
    renderer.Reset();
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < measuredIterations; i++)
        scene.Draw(renderer);
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
    VerifyVisibility(persistentEntities, expected: true, "noChange.persistent");
    VerifyVisibility(areaA, expected: true, "noChange.areaA");
    VerifyVisibility(areaB, expected: false, "noChange.areaB");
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
            ToggleGroups(areaA, false, areaB, true);
        else
            ToggleGroups(areaB, false, areaA, true);
        aActive = !aActive;
        scene.Draw(renderer);
    }
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
    VerifyVisibility(persistentEntities, expected: true, "swapAb.persistent");
    VerifyVisibility(areaA, expected: aActive, "swapAb.areaA");
    VerifyVisibility(areaB, expected: !aActive, "swapAb.areaB");
    return (ms, alloc, renderer.Updates, renderer.Checksum);
});

// Precompute exact expected updates for localAndMove by tracking position & visibility changes from known initial state.
long expectedLocalAndMoveUpdates = ComputeExpectedLocalAndMoveUpdates(measuredIterations);
var localAndMove = MeasureScenario("localAndMove", repetitions, expectedUpdates: expectedLocalAndMoveUpdates, () =>
{
    // Reset first 64 entities of areaA to known baseline before each repetition so every rep has identical work.
    for (int i = 0; i < 64; i++)
    {
        areaA[i].Position = new(i, 1f, 0f);
        areaA[i].Visible = true;
    }
    scene.Draw(renderer);

    renderer.Reset();
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < measuredIterations; i++)
    {
        int idx = i & 63;
        int phase = i >> 6;
        areaA[idx].Position = new(idx, 1f + (phase & 3) * 0.25f, 0f);
        areaA[idx].Visible = (phase & 1) == 0;
        scene.Draw(renderer);
    }
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
    return (ms, alloc, renderer.Updates, renderer.Checksum);
});

if (firstSwapBytes != 0 || noChange.AllocatedBytes != 0 || swapAb.AllocatedBytes != 0 || localAndMove.AllocatedBytes != 0)
    throw new InvalidOperationException(
        $"Unexpected managed allocations: firstSwap={firstSwapBytes}, noChange={noChange.AllocatedBytes}, swapAb={swapAb.AllocatedBytes}, localAndMove={localAndMove.AllocatedBytes}");

Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"{{ \"probe\": \"Bench.ScenePlain\", \"roots\": {persistentCount + areaACount + areaBCount}, \"persistent\": {persistentCount}, \"areaA\": {areaACount}, \"areaB\": {areaBCount}, \"batches\": {renderer.BatchCount}, \"instances\": {renderer.InstanceCount}, \"expectedUpdatesPerSwitch\": {expectedUpdatesPerSwitch}, \"constructBytes\": {constructBytes}, \"constructMs\": {constructMs:F4}, \"sealBytes\": {sealBytes}, \"sealMs\": {sealMs:F4}, \"initBytes\": {initBytes}, \"initMs\": {initMs:F4}, \"firstSwapBytes\": {firstSwapBytes}, \"firstSwapMs\": {firstSwapMs:F4}, \"firstSwapUpdates\": {firstSwapUpdates}, \"warmup\": {warmupIterations}, \"iterations\": {measuredIterations}, \"repetitions\": {repetitions}, \"scenarios\": {{ \"noChange\": {noChange.ToJson()}, \"swapAb\": {swapAb.ToJson()}, \"localAndMove\": {localAndMove.ToJson()} }} }}"));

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

static void ToggleGroups(Entity[] hide, bool hideVisible, Entity[] show, bool showVisible)
{
    for (int i = 0; i < hide.Length; i++)
        hide[i].Visible = hideVisible;
    for (int i = 0; i < show.Length; i++)
        show[i].Visible = showVisible;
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
