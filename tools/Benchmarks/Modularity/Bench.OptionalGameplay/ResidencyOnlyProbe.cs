using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;

// Static composition probe: uses SceneResidencyController WITHOUT referencing equipment, upgrades, encounters, or cinematics.
var renderer = new NullRenderer();
var controller = new SceneResidencyController(maxResidentScenes: 4);
var cube = Primitives.Cube();

var pScene = new GameScene();
pScene.Add(cube, new(-2, 0, 0));
var hP = controller.Prepare("persistent", new PreparedScene(pScene), isPersistent: true);
controller.Commit(hP, renderer);

var aScene = new GameScene();
aScene.Add(cube, new(0, 0, 0));
var hA = controller.Prepare("area-a", new PreparedScene(aScene));
controller.Commit(hA, renderer);

for (int i = 0; i < 64; i++)
{
    var nextScene = new GameScene();
    nextScene.Add(cube, new(i, 0, 0));
    var hNext = controller.Prepare($"area-{i}", new PreparedScene(nextScene));
    controller.Replace(hA, hNext, renderer);
    hA = hNext;
}

for (int i = 0; i < 256; i++)
    controller.DrawActive(renderer);

// Warm up timing/GC helpers before measuring steady-state zero allocations.
_ = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp());
_ = GC.GetAllocatedBytesForCurrentThread();

long before = GC.GetAllocatedBytesForCurrentThread();
long start = Stopwatch.GetTimestamp();
for (int i = 0; i < 10_000; i++)
    controller.DrawActive(renderer);
long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

controller.Shutdown(renderer);
if (alloc != 0 || renderer.LiveBatches != 0)
    throw new InvalidOperationException($"ResidencyOnly failed: alloc={alloc}, liveBatches={renderer.LiveBatches}");

Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"{{ \"probe\": \"Bench.ResidencyOnly\", \"allocatedBytes\": {alloc}, \"steadyMs\": {ms:F4}, \"liveBatchesAfterShutdown\": {renderer.LiveBatches} }}"));

sealed class NullRenderer : IViewportRenderer
{
    private int _next = 1;
    public int LiveBatches { get; private set; }
    public string DeviceName => "Null";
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
