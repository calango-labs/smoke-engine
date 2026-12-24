using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GameSceneTests
{
    private sealed class RecordingRenderer : IViewportRenderer
    {
        public sealed record BatchRecord(MeshBatchHandle Handle, MeshData Mesh, List<ViewportMeshInstance> Instances);
        public readonly record struct InstanceUpdate(MeshBatchHandle Handle, int Index, ViewportMeshInstance Instance);

        public (string Name, Vector3 Min, Vector3 Max)? Preview { get; private set; }
        public List<BatchRecord> Batches { get; } = [];
        public List<InstanceUpdate> Updates { get; } = [];

        public string DeviceName => "Recording";
        public uint Width => 1280;
        public uint Height => 720;
        public ulong PresentedFrameCount { get; private set; }
        public string MeshName => Preview?.Name ?? string.Empty;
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
        public void SetBatchPreview(string name, Vector3 boundsMin, Vector3 boundsMax) => Preview = (name, boundsMin, boundsMax);
        public void SetLocalLights(ReadOnlySpan<LocalLight> lights) { }
        public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) =>
            throw new InvalidOperationException("GameScene should use mesh batches instead of SetMesh.");
        public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) =>
            throw new InvalidOperationException("GameScene should use mesh batches instead of SetMeshInstances.");
        public void SetMeshInstance(int index, ViewportMeshInstance instance) =>
            throw new InvalidOperationException("GameScene should use SetMeshBatchInstance.");
        public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
        public void SetCamera(in Camera3D camera) { }
        public void ClearCustomCamera() { }
        public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default)
        {
            var handle = new MeshBatchHandle(Batches.Count + 1);
            Batches.Add(new BatchRecord(handle, mesh, poses.ToArray().ToList()));
            return handle;
        }
        public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance) =>
            Updates.Add(new InstanceUpdate(batch, index, instance));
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

    [Fact]
    public void SphereMeshHasUnitDiameterAndOutwardNormals()
    {
        var sphere = PrimitiveMeshBuilder.CreateSphere(16, 8);
        Assert.Equal("Unit sphere", sphere.Name);
        Assert.Equal(9 * 17, sphere.Vertices.Length);
        Assert.Equal(8 * 16 * 6, sphere.Indices.Length);

        foreach (var v in sphere.Vertices.Span)
        {
            var pos = new Vector3(v.X, v.Y, v.Z);
            var normal = new Vector3(v.NX, v.NY, v.NZ);
            Assert.Equal(0.5f, pos.Length(), 4);
            Assert.Equal(1f, normal.Length(), 4);
            Assert.True(Vector3.Dot(pos, normal) > 0f);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => PrimitiveMeshBuilder.CreateSphere(slices: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => PrimitiveMeshBuilder.CreateSphere(stacks: 1));
    }

    [Fact]
    public void MultipleGeometriesShareMeshesIntoMinimalBatches()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();

        var cube = scene.Add(Primitives.Cube());
        var box = scene.Add(Primitives.Box(new(2, 3, 4)), new(5, 0, 0), new(0.2f, 0.4f, 0.6f));
        var sphereA = scene.Add(Primitives.Sphere(1.5f), new(0, 2, 0));
        var sphereB = scene.Add(Primitives.Sphere(0.25f), new(-3, 1, 2), new(1, 0, 0));

        scene.Initialize(renderer);

        Assert.NotNull(renderer.Preview);
        Assert.Equal(2, renderer.Batches.Count);

        var boxBatch = renderer.Batches[0];
        var sphereBatch = renderer.Batches[1];
        Assert.Equal("Unit box", boxBatch.Mesh.Name);
        Assert.Equal(2, boxBatch.Instances.Count);
        Assert.Equal(Vector3.One, boxBatch.Instances[0].Scale);
        Assert.Equal(Vector3.One, boxBatch.Instances[0].Tint);
        Assert.Equal(new Vector3(2, 3, 4), boxBatch.Instances[1].Scale);
        Assert.Equal(new Vector3(5, 0, 0), boxBatch.Instances[1].Position);

        Assert.Equal("Unit sphere", sphereBatch.Mesh.Name);
        Assert.Equal(2, sphereBatch.Instances.Count);
        Assert.Equal(new Vector3(3f), sphereBatch.Instances[0].Scale);
        Assert.Equal(new Vector3(0.5f), sphereBatch.Instances[1].Scale);
        Assert.Same(Primitives.Cube().Mesh, Primitives.Box(new(4, 5, 6)).Mesh);
        Assert.Same(Primitives.Sphere(1f).Mesh, Primitives.Sphere(2f).Mesh);

        // Verify bounds include both scaled box and scaled sphere.
        Assert.True(renderer.Preview.Value.Min.X <= -3.25f);
        Assert.True(renderer.Preview.Value.Max.X >= 6f);
        Assert.True(renderer.Preview.Value.Max.Y >= 3.5f);

        // Suppress unused warnings.
        Assert.Equal(Vector3.Zero, cube.Position);
        Assert.Equal(new Vector3(5, 0, 0), box.Position);
        Assert.Equal(new Vector3(0, 2, 0), sphereA.Position);
        Assert.Equal(new Vector3(-3, 1, 2), sphereB.Position);
    }

    [Fact]
    public void CompositeEntityAcrossDifferentGeometriesUpdatesTransformAndVisibility()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();

        var ship = scene.Add(Primitives.Box(new(1, 1, 2)), new(0, 1, 0), new(0, 0.5f, 1));
        scene.Attach(ship, Primitives.Sphere(0.5f), new(0, 1, 0), new(1, 1, 0));
        var staticCube = scene.Add(Primitives.Cube(), new(10, 0, 0));

        scene.Initialize(renderer);
        Assert.Equal(2, renderer.Batches.Count);

        ship.Position = new(3, 4, 5);
        ship.Visible = false;
        scene.Draw(renderer);

        // Only the two parts belonging to ship should be updated; staticCube is untouched.
        Assert.Equal(2, renderer.Updates.Count);
        foreach (var update in renderer.Updates)
            Assert.False(update.Instance.Visible);

        var sphereUpdate = Assert.Single(renderer.Updates, u => u.Handle == renderer.Batches[1].Handle);
        var boxUpdate = Assert.Single(renderer.Updates, u => u.Handle == renderer.Batches[0].Handle);
        Assert.Equal(new Vector3(3, 4, 5), boxUpdate.Instance.Position);
        Assert.Equal(new Vector3(3, 5, 5), sphereUpdate.Instance.Position);

        renderer.Updates.Clear();
        scene.Draw(renderer);
        Assert.Empty(renderer.Updates);
        Assert.Equal(new Vector3(10, 0, 0), staticCube.Position);
    }

    [Fact]
    public void CustomMeshDataWorksWithoutModifyingGameScene()
    {
        var triangle = new MeshData(
            "Custom triangle",
            [
                new MeshVertex(0, 1, 0, 1, 1, 1, 0, 0, 1),
                new MeshVertex(-1, -1, 0, 1, 1, 1, 0, 0, 1),
                new MeshVertex(1, -1, 0, 1, 1, 1, 0, 0, 1)
            ],
            [0, 1, 2]);

        var scene = new GameScene();
        var renderer = new RecordingRenderer();
        var first = scene.Add(new MeshVisual(triangle), new(1, 2, 3));
        scene.Attach(first, new MeshVisual(triangle, new(2, 2, 2)), new(0, 0, -1));
        scene.Initialize(renderer);

        var batch = Assert.Single(renderer.Batches);
        Assert.Same(triangle, batch.Mesh);
        Assert.Equal(2, batch.Instances.Count);
        Assert.Equal(new Vector3(1, 2, 2), batch.Instances[1].Position);
        Assert.Equal(new Vector3(2, 2, 2), batch.Instances[1].Scale);
    }

    [Fact]
    public void LifecycleAndArgumentValidationAreEnforced()
    {
        var scene = new GameScene();
        var other = new GameScene();
        var foreignEntity = other.Add(Primitives.Cube());

        Assert.Throws<ArgumentNullException>(() => new MeshVisual(null!));
        Assert.Throws<ArgumentNullException>(() => scene.Add(default));
        Assert.Throws<ArgumentOutOfRangeException>(() => Primitives.Cube(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Primitives.Cube(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => Primitives.Box(new(1, 0, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Primitives.Sphere(-0.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => Primitives.Sphere(float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Add(Primitives.Cube(), new(float.NaN, 0, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Add(Primitives.Cube(), default, new(2, 0, 0)));
        Assert.Throws<ArgumentException>(() => scene.Attach(foreignEntity, Primitives.Sphere(0.5f)));

        var root = scene.Add(Primitives.Cube());
        Assert.Throws<ArgumentNullException>(() => scene.Attach(root, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Attach(root, Primitives.Cube(), new(0, float.PositiveInfinity, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Attach(root, Primitives.Cube(), default, new(-0.1f, 0, 0)));

        scene.Seal();
        Assert.Throws<InvalidOperationException>(() => scene.Add(Primitives.Cube()));
        Assert.Throws<InvalidOperationException>(() => scene.Attach(root, Primitives.Sphere(0.5f)));
    }

    [Fact]
    public void SteadyStateDrawAllocatesZeroBytes()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();
        var ship = scene.Add(Primitives.Box(new(1, 1, 2)));
        scene.Attach(ship, Primitives.Sphere(0.4f), new(0, 0.8f, 0));
        scene.Initialize(renderer);

        // Warm up.
        for (int i = 0; i < 8; i++)
        {
            ship.Position = new(i, 0, 0);
            scene.Draw(renderer);
        }

        renderer.Updates.Clear();
        renderer.Updates.EnsureCapacity(256);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 120; i++)
        {
            ship.Position = new(i, 0, 0);
            ship.Visible = (i & 1) == 0;
            scene.Draw(renderer);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(240, renderer.Updates.Count);
    }

    [Fact]
    public void SealedSceneRejectsNonFinitePositionsAndSkipsIdempotentUpdates()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();
        var entity = scene.Add(Primitives.Cube(), new(1, 2, 3));
        scene.Initialize(renderer);

        // Idempotent write must not submit a redundant instance update.
        entity.Position = new(1, 2, 3);
        scene.Draw(renderer);
        Assert.Empty(renderer.Updates);

        Assert.Throws<ArgumentOutOfRangeException>(() => entity.Position = new(float.NaN, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => entity.Position = new(0, float.PositiveInfinity, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => entity.Position = new(0, 0, float.NegativeInfinity));
        Assert.Equal(new Vector3(1, 2, 3), entity.Position);

        entity.Position = new(4, 5, 6);
        entity.Position = new(7, 8, 9);
        scene.Draw(renderer);
        var single = Assert.Single(renderer.Updates);
        Assert.Equal(new Vector3(7, 8, 9), single.Instance.Position);
    }

    [Fact]
    public void SetPositionsBatchUpdatesAndValidatesZeroAlloc()
    {
        var scene = new GameScene();
        var other = new GameScene();
        var renderer = new RecordingRenderer();
        var foreign = other.Add(Primitives.Cube());

        var entities = new Entity[64];
        var positions = new Vector3[64];
        for (int i = 0; i < entities.Length; i++)
        {
            entities[i] = scene.Add(Primitives.Cube(), new(i, 0, 0));
            positions[i] = new(i, 1, 2);
        }
        scene.Initialize(renderer);

        scene.SetPositions(entities, positions);
        scene.Draw(renderer);
        Assert.Equal(64, renderer.Updates.Count);

        // Idempotent batch update must submit zero updates.
        renderer.Updates.Clear();
        scene.SetPositions(entities, positions);
        scene.Draw(renderer);
        Assert.Empty(renderer.Updates);

        Assert.Throws<ArgumentException>(() => scene.SetPositions(entities.AsSpan(0, 2), positions.AsSpan(0, 3)));
        Assert.Throws<ArgumentException>(() => scene.SetPositions([foreign], [Vector3.Zero]));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetPositions([entities[0]], [new(float.NaN, 0, 0)]));

        // Zero allocations in steady state.
        for (int i = 0; i < positions.Length; i++)
            positions[i] = new(i, 3, 4);
        long before = GC.GetAllocatedBytesForCurrentThread();
        scene.SetPositions(entities, positions);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
