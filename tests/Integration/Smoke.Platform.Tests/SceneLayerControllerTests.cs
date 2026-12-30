using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SceneLayerControllerTests
{
    private sealed class RecordingRenderer : IViewportRenderer
    {
        public sealed record BatchRecord(MeshBatchHandle Handle, MeshData Mesh, ViewportMeshInstance[] Instances);
        public readonly record struct InstanceUpdate(MeshBatchHandle Handle, int Index, ViewportMeshInstance Instance);

        public List<BatchRecord> Batches { get; } = [];
        public List<InstanceUpdate> Updates { get; } = [];
        public int UpdateCount { get; private set; }
        public bool RecordUpdates { get; set; } = true;

        public string DeviceName => "Recording";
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
        public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) =>
            throw new InvalidOperationException("GameScene should use mesh batches.");
        public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) =>
            throw new InvalidOperationException("GameScene should use mesh batches.");
        public void SetMeshInstance(int index, ViewportMeshInstance instance) =>
            throw new InvalidOperationException("GameScene should use SetMeshBatchInstance.");
        public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
        public void SetCamera(in Camera3D camera) { }
        public void ClearCustomCamera() { }
        public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default)
        {
            var handle = new MeshBatchHandle(Batches.Count + 1);
            Batches.Add(new BatchRecord(handle, mesh, poses.ToArray()));
            return handle;
        }
        public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance)
        {
            UpdateCount++;
            Batches[batch.Value - 1].Instances[index] = instance;
            if (RecordUpdates)
                Updates.Add(new InstanceUpdate(batch, index, instance));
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

        public void ResetUpdates()
        {
            Updates.Clear();
            UpdateCount = 0;
        }
    }

    [Fact]
    public void PlainSceneWithoutControllerPreservesExistingBehavior()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();

        var a = scene.Add(Primitives.Cube(), new(1, 0, 0));
        var b = scene.Add(Primitives.Cube(), new(2, 0, 0));
        scene.Initialize(renderer);

        var batch = Assert.Single(renderer.Batches);
        Assert.True(batch.Instances[0].Visible);
        Assert.True(batch.Instances[1].Visible);

        a.Visible = false;
        b.Position = new(2, 3, 4);
        scene.Draw(renderer);

        Assert.Equal(2, renderer.Updates.Count);
        Assert.False(batch.Instances[0].Visible);
        Assert.True(batch.Instances[1].Visible);
        Assert.Equal(new Vector3(2, 3, 4), batch.Instances[1].Position);
    }

    [Fact]
    public void InitialSubmissionShowsPersistentAndAreaAWhileAreaBStartsHidden()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();

        var persistent = scene.Add(Primitives.Cube(), new(0, 0, 0));
        var aRoot = scene.Add(Primitives.Cube(), new(-2, 0, 0));
        scene.Attach(aRoot, Primitives.Sphere(0.5f), new(0, 1, 0));
        var bRoot = scene.Add(Primitives.Cube(), new(2, 0, 0));
        scene.Attach(bRoot, Primitives.Sphere(0.5f), new(0, 1, 0));

        var layers = new SceneLayerController(scene, layerCapacity: 2, memberCapacity: 2);
        var areaA = layers.CreateLayer(initiallyActive: true);
        var areaB = layers.CreateLayer(initiallyActive: false);
        layers.Assign(areaA, aRoot);
        layers.Assign(areaB, bRoot);
        layers.Freeze();

        scene.Initialize(renderer);

        // Shared cube mesh and shared sphere mesh stay in 2 batches (no duplication per layer).
        Assert.Equal(2, renderer.Batches.Count);
        var cubeBatch = renderer.Batches[0];
        var sphereBatch = renderer.Batches[1];
        Assert.Equal(3, cubeBatch.Instances.Length);
        Assert.Equal(2, sphereBatch.Instances.Length);

        // First submission already reflects initial layer visibility: persistent + A visible, B hidden.
        Assert.True(cubeBatch.Instances[0].Visible);   // persistent
        Assert.True(cubeBatch.Instances[1].Visible);   // aRoot
        Assert.False(cubeBatch.Instances[2].Visible);  // bRoot
        Assert.True(sphereBatch.Instances[0].Visible); // aRoot attachment
        Assert.False(sphereBatch.Instances[1].Visible);// bRoot attachment

        // No extra updates needed on first Draw.
        scene.Draw(renderer);
        Assert.Empty(renderer.Updates);
        Assert.False(layers.IsManaged(persistent));
        Assert.True(layers.TryGetLayer(aRoot, out var resolvedA) && resolvedA == areaA);
        Assert.True(layers.TryGetLayer(bRoot, out var resolvedB) && resolvedB == areaB);
    }

    [Fact]
    public void AdditiveAndExclusiveTransitionsPreservePersistentAndEntityIdentity()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();

        var persistent = scene.Add(Primitives.Cube(), new(0, 0, 0));
        var aRoot = scene.Add(Primitives.Cube(), new(-3, 0, 0));
        scene.Attach(aRoot, Primitives.Sphere(0.5f), new(0, 1, 0));
        var bRoot = scene.Add(Primitives.Cube(), new(3, 0, 0));

        var layers = new SceneLayerController(scene, layerCapacity: 2);
        var areaA = layers.CreateLayer(initiallyActive: true);
        var areaB = layers.CreateLayer(initiallyActive: false);
        layers.Assign(areaA, aRoot);
        layers.Assign(areaB, bRoot);
        layers.Freeze();
        scene.Initialize(renderer);

        var cubeBatch = renderer.Batches[0];
        var sphereBatch = renderer.Batches[1];

        // A -> A+B
        layers.Show(areaB);
        scene.Draw(renderer);
        Assert.Single(renderer.Updates);
        Assert.True(cubeBatch.Instances[0].Visible);
        Assert.True(cubeBatch.Instances[1].Visible);
        Assert.True(sphereBatch.Instances[0].Visible);
        Assert.True(cubeBatch.Instances[2].Visible);
        Assert.True(layers.IsActive(areaA));
        Assert.True(layers.IsActive(areaB));

        // A+B -> B
        renderer.ResetUpdates();
        layers.Hide(areaA);
        scene.Draw(renderer);
        Assert.Equal(2, renderer.Updates.Count); // aRoot + its attached sphere
        Assert.True(cubeBatch.Instances[0].Visible);
        Assert.False(cubeBatch.Instances[1].Visible);
        Assert.False(sphereBatch.Instances[0].Visible);
        Assert.True(cubeBatch.Instances[2].Visible);
        Assert.False(layers.IsActive(areaA));
        Assert.True(layers.IsActive(areaB));

        // B -> A
        renderer.ResetUpdates();
        layers.Switch(areaB, areaA);
        scene.Draw(renderer);
        Assert.Equal(3, renderer.Updates.Count); // bRoot + aRoot + aRoot attachment
        Assert.True(cubeBatch.Instances[0].Visible);
        Assert.True(cubeBatch.Instances[1].Visible);
        Assert.True(sphereBatch.Instances[0].Visible);
        Assert.False(cubeBatch.Instances[2].Visible);
        Assert.True(layers.IsActive(areaA));
        Assert.False(layers.IsActive(areaB));

        // Persistent entity handle and position remain intact throughout.
        Assert.True(scene.Contains(persistent));
        Assert.Equal(Vector3.Zero, persistent.Position);
        Assert.True(persistent.Visible);
    }

    [Fact]
    public void HidingAllAreasLeavesIndependentEntitiesUnaffected()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();

        var independent = scene.Add(Primitives.Cube(), new(0, 2, 0));
        var a = scene.Add(Primitives.Cube(), new(-2, 0, 0));
        var b = scene.Add(Primitives.Cube(), new(2, 0, 0));

        var layers = new SceneLayerController(scene, layerCapacity: 2, memberCapacity: 2);
        var areaA = layers.CreateLayer(initiallyActive: true);
        var areaB = layers.CreateLayer(initiallyActive: false);
        layers.Assign(areaA, a);
        layers.Assign(areaB, b);
        layers.Freeze();
        scene.Initialize(renderer);

        var batch = Assert.Single(renderer.Batches);

        // A -> none
        layers.Hide(areaA);
        scene.Draw(renderer);
        Assert.Single(renderer.Updates);
        Assert.True(batch.Instances[0].Visible);
        Assert.False(batch.Instances[1].Visible);
        Assert.False(batch.Instances[2].Visible);

        // none -> B
        renderer.ResetUpdates();
        layers.Show(areaB);
        scene.Draw(renderer);
        Assert.Single(renderer.Updates);
        Assert.True(batch.Instances[0].Visible);
        Assert.False(batch.Instances[1].Visible);
        Assert.True(batch.Instances[2].Visible);
        Assert.True(independent.Visible);
    }

    [Fact]
    public void InitiallyLocallyHiddenRootStaysHiddenAcrossLayerToggles()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();

        var visibleRoot = scene.Add(Primitives.Cube(), new(0, 0, 0));
        var hiddenRoot = scene.Add(Primitives.Cube(), new(1, 0, 0));
        hiddenRoot.Visible = false;

        var layers = new SceneLayerController(scene, layerCapacity: 1, memberCapacity: 2);
        var areaA = layers.CreateLayer(initiallyActive: true);
        layers.Assign(areaA, visibleRoot);
        layers.Assign(areaA, hiddenRoot);
        layers.Freeze();
        scene.Initialize(renderer);

        var batch = Assert.Single(renderer.Batches);
        Assert.True(batch.Instances[0].Visible);
        Assert.False(batch.Instances[1].Visible);
        Assert.False(layers.IsLocalVisible(hiddenRoot));

        layers.Hide(areaA);
        scene.Draw(renderer);
        Assert.Single(renderer.Updates); // Only visibleRoot changed; hiddenRoot was already false.
        Assert.False(batch.Instances[0].Visible);
        Assert.False(batch.Instances[1].Visible);

        renderer.ResetUpdates();
        layers.Show(areaA);
        scene.Draw(renderer);
        Assert.Single(renderer.Updates);
        Assert.True(batch.Instances[0].Visible);
        Assert.False(batch.Instances[1].Visible);
        Assert.False(hiddenRoot.Visible);
    }

    [Fact]
    public void LocalVisibilityChangesWhileLayerIsHiddenTakeEffectUponActivation()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();

        var first = scene.Add(Primitives.Cube(), new(0, 0, 0));
        var second = scene.Add(Primitives.Cube(), new(1, 0, 0));
        second.Visible = false;

        var layers = new SceneLayerController(scene, layerCapacity: 1, memberCapacity: 2);
        var areaB = layers.CreateLayer(initiallyActive: false);
        layers.Assign(areaB, first);
        layers.Assign(areaB, second);
        layers.Freeze();
        scene.Initialize(renderer);

        var batch = Assert.Single(renderer.Batches);
        Assert.False(batch.Instances[0].Visible);
        Assert.False(batch.Instances[1].Visible);

        // Flip local visibility of both while layer is hidden: neither becomes visible yet.
        layers.SetLocalVisible(first, false);
        layers.SetLocalVisible(second, true);
        scene.Draw(renderer);
        Assert.Empty(renderer.Updates);
        Assert.False(first.Visible);
        Assert.False(second.Visible);
        Assert.False(layers.IsLocalVisible(first));
        Assert.True(layers.IsLocalVisible(second));

        // Activating the layer applies the latest local visibility values.
        layers.Show(areaB);
        scene.Draw(renderer);
        Assert.Single(renderer.Updates);
        Assert.False(batch.Instances[0].Visible);
        Assert.True(batch.Instances[1].Visible);
        Assert.False(first.Visible);
        Assert.True(second.Visible);

        // Local visibility while layer is active updates immediately.
        renderer.ResetUpdates();
        layers.SetLocalVisible(second, false);
        scene.Draw(renderer);
        Assert.Single(renderer.Updates);
        Assert.False(batch.Instances[1].Visible);
    }

    [Fact]
    public void MovementWhileHiddenUpdatesRootAndAttachedPartOnReappearance()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();

        var root = scene.Add(Primitives.Box(new(1, 1, 2)), new(0, 0, 0));
        scene.Attach(root, Primitives.Sphere(0.4f), new(0, 2, -1));

        var layers = new SceneLayerController(scene, layerCapacity: 1, memberCapacity: 1);
        var area = layers.CreateLayer(initiallyActive: true);
        layers.Assign(area, root);
        layers.Freeze();
        scene.Initialize(renderer);

        var boxBatch = renderer.Batches[0];
        var sphereBatch = renderer.Batches[1];

        layers.Hide(area);
        scene.Draw(renderer);
        Assert.False(boxBatch.Instances[0].Visible);
        Assert.False(sphereBatch.Instances[0].Visible);

        // Move while hidden.
        renderer.ResetUpdates();
        root.Position = new(10, 5, -3);
        layers.Show(area);
        scene.Draw(renderer);

        Assert.Equal(2, renderer.Updates.Count);
        Assert.True(boxBatch.Instances[0].Visible);
        Assert.True(sphereBatch.Instances[0].Visible);
        Assert.Equal(new Vector3(10, 5, -3), boxBatch.Instances[0].Position);
        Assert.Equal(new Vector3(10, 7, -4), sphereBatch.Instances[0].Position);
    }

    [Fact]
    public void SharedMeshAcrossLayersStaysInSingleBatchAndUpdatesIndependently()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();

        var persistent = scene.Add(Primitives.Cube(), new(0, 0, 0));
        var inA = scene.Add(Primitives.Cube(), new(-5, 0, 0));
        var inB = scene.Add(Primitives.Cube(), new(5, 0, 0));

        var layers = new SceneLayerController(scene, layerCapacity: 2, memberCapacity: 2);
        var areaA = layers.CreateLayer(initiallyActive: true);
        var areaB = layers.CreateLayer(initiallyActive: false);
        layers.Assign(areaA, inA);
        layers.Assign(areaB, inB);
        layers.Freeze();
        scene.Initialize(renderer);

        var batch = Assert.Single(renderer.Batches);
        Assert.Equal(3, batch.Instances.Length);

        layers.Switch(areaA, areaB);
        scene.Draw(renderer);
        Assert.Equal(2, renderer.Updates.Count);
        Assert.True(batch.Instances[0].Visible);
        Assert.False(batch.Instances[1].Visible);
        Assert.True(batch.Instances[2].Visible);
        Assert.Equal(Vector3.Zero, persistent.Position);
    }

    [Fact]
    public void IdempotentCallsSelfSwitchAndMultipleFrameChangesDeduplicateDrawSubmissions()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();

        var a = scene.Add(Primitives.Cube(), new(-1, 0, 0));
        scene.Attach(a, Primitives.Sphere(0.5f), new(0, 1, 0));
        var b = scene.Add(Primitives.Cube(), new(1, 0, 0));

        var layers = new SceneLayerController(scene, layerCapacity: 2, memberCapacity: 2);
        var areaA = layers.CreateLayer(initiallyActive: true);
        var areaB = layers.CreateLayer(initiallyActive: false);
        layers.Assign(areaA, a);
        layers.Assign(areaB, b);
        layers.Freeze();
        scene.Initialize(renderer);

        // Repeated calls to the same state produce zero updates.
        layers.Show(areaA);
        layers.Hide(areaB);
        layers.Switch(areaA, areaA);
        layers.SetLocalVisible(a, true);
        scene.Draw(renderer);
        Assert.Empty(renderer.Updates);

        // Switching an inactive layer to itself activates it.
        layers.Switch(areaB, areaB);
        scene.Draw(renderer);
        Assert.Single(renderer.Updates);
        Assert.True(layers.IsActive(areaB));

        // Multiple toggles before Draw submit at most once per affected part.
        renderer.ResetUpdates();
        layers.Hide(areaA);
        layers.Show(areaA);
        layers.Hide(areaA);
        scene.Draw(renderer);
        Assert.Equal(2, renderer.Updates.Count); // 2 parts of 'a', once each.
        Assert.False(a.Visible);
    }

    [Fact]
    public void EmptyLayersExactCapacityAndCapacityOverflowAreEnforcedWithoutPartialMutation()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();
        var e1 = scene.Add(Primitives.Cube(), new(0, 0, 0));
        var e2 = scene.Add(Primitives.Cube(), new(1, 0, 0));

        Assert.Throws<ArgumentNullException>(() => new SceneLayerController(null!, 1, 1));
        Assert.Throws<ArgumentNullException>(() => new SceneLayerController(null!, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SceneLayerController(scene, -1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SceneLayerController(scene, 0, -1));

        // Exact layer capacity (2) and member capacity (1), with one empty layer.
        var layers = new SceneLayerController(scene, layerCapacity: 2, memberCapacity: 1);
        var emptyLayer = layers.CreateLayer(initiallyActive: false);
        var singleLayer = layers.CreateLayer(initiallyActive: true);

        Assert.Throws<InvalidOperationException>(() => layers.CreateLayer());
        Assert.Equal(2, layers.LayerCount);

        layers.Assign(singleLayer, e1);
        Assert.Throws<InvalidOperationException>(() => layers.Assign(singleLayer, e2));
        Assert.Equal(1, layers.MemberCount);
        Assert.False(layers.IsManaged(e2));

        layers.Freeze();
        scene.Initialize(renderer);

        Assert.Equal(0, layers.GetEntityCount(emptyLayer));
        Assert.Equal(1, layers.GetEntityCount(singleLayer));

        // Toggling empty layer produces zero renderer updates.
        layers.Show(emptyLayer);
        layers.Switch(emptyLayer, singleLayer);
        scene.Draw(renderer);
        Assert.Empty(renderer.Updates);
    }

    [Fact]
    public void InvalidEntitiesDuplicateAssignmentsAndForeignLayersFailWithoutCorruptingState()
    {
        var scene = new GameScene();
        var otherScene = new GameScene();
        var e1 = scene.Add(Primitives.Cube(), new(0, 0, 0));
        var foreignEntity = otherScene.Add(Primitives.Cube(), new(1, 0, 0));

        var layers = new SceneLayerController(scene, layerCapacity: 2, memberCapacity: 2);
        var otherLayers = new SceneLayerController(otherScene, layerCapacity: 1, memberCapacity: 1);
        var layerA = layers.CreateLayer(initiallyActive: true);
        var layerB = layers.CreateLayer(initiallyActive: false);
        var foreignLayer = otherLayers.CreateLayer(initiallyActive: true);

        Assert.Throws<ArgumentException>(() => layers.Assign(layerA, default));
        Assert.Throws<ArgumentException>(() => layers.Assign(layerA, foreignEntity));
        Assert.Throws<ArgumentException>(() => layers.Assign(default, e1));
        Assert.Throws<ArgumentException>(() => layers.Assign(foreignLayer, e1));

        layers.Assign(layerA, e1);
        Assert.Throws<ArgumentException>(() => layers.Assign(layerA, e1));
        Assert.Throws<ArgumentException>(() => layers.Assign(layerB, e1));

        Assert.Equal(1, layers.MemberCount);
        Assert.Equal(1, layers.GetEntityCount(layerA));
        Assert.Equal(0, layers.GetEntityCount(layerB));

        layers.Freeze();
        Assert.Throws<ArgumentException>(() => layers.IsActive(default));
        Assert.Throws<ArgumentException>(() => layers.IsActive(foreignLayer));
        Assert.Throws<ArgumentException>(() => layers.IsLocalVisible(default));
        Assert.Throws<ArgumentException>(() => layers.IsLocalVisible(foreignEntity));
        Assert.Throws<ArgumentException>(() => layers.SetLocalVisible(default, false));
        Assert.Throws<ArgumentException>(() => layers.SetLocalVisible(foreignEntity, false));
    }

    [Fact]
    public void LifecycleOrderAndFreezeContractAreEnforced()
    {
        var scene = new GameScene();
        var e1 = scene.Add(Primitives.Cube(), new(0, 0, 0));

        var layers = new SceneLayerController(scene, layerCapacity: 2, memberCapacity: 2);
        var layerA = layers.CreateLayer(initiallyActive: true);
        layers.Assign(layerA, e1);

        // Mutations before Freeze are rejected.
        Assert.Throws<InvalidOperationException>(() => layers.Show(layerA));
        Assert.Throws<InvalidOperationException>(() => layers.Hide(layerA));
        Assert.Throws<InvalidOperationException>(() => layers.SetActive(layerA, false));
        Assert.Throws<InvalidOperationException>(() => layers.Switch(layerA, layerA));

        layers.Freeze();
        Assert.True(layers.IsFrozen);
        // Freeze is idempotent.
        layers.Freeze();

        // Configuration after Freeze is rejected.
        Assert.Throws<InvalidOperationException>(() => layers.CreateLayer());
        Assert.Throws<InvalidOperationException>(() => layers.Assign(layerA, e1));
    }

    [Fact]
    public void InvalidTargetDuringSwitchLeavesSourceUnchanged()
    {
        var scene = new GameScene();
        var renderer = new RecordingRenderer();
        var e1 = scene.Add(Primitives.Cube(), new(0, 0, 0));

        var layers = new SceneLayerController(scene, layerCapacity: 1, memberCapacity: 1);
        var otherLayers = new SceneLayerController(scene, layerCapacity: 1, memberCapacity: 0);
        var layerA = layers.CreateLayer(initiallyActive: true);
        var foreignLayer = otherLayers.CreateLayer(initiallyActive: false);
        layers.Assign(layerA, e1);
        layers.Freeze();
        otherLayers.Freeze();
        scene.Initialize(renderer);

        Assert.Throws<ArgumentException>(() => layers.Switch(layerA, default));
        Assert.Throws<ArgumentException>(() => layers.Switch(layerA, foreignLayer));
        Assert.Throws<ArgumentException>(() => layers.Switch(default, layerA));
        Assert.Throws<ArgumentException>(() => layers.Switch(foreignLayer, layerA));

        Assert.True(layers.IsActive(layerA));
        Assert.True(e1.Visible);
        scene.Draw(renderer);
        Assert.Empty(renderer.Updates);
    }

    [Fact]
    public void TwoIndependentScenesAndRebuiltControllersDoNotInterfere()
    {
        var scene1 = new GameScene();
        var scene2 = new GameScene();
        var renderer1 = new RecordingRenderer();
        var renderer2 = new RecordingRenderer();

        var e1 = scene1.Add(Primitives.Cube(), new(0, 0, 0));
        var e2 = scene2.Add(Primitives.Cube(), new(0, 0, 0));

        var layers1 = new SceneLayerController(scene1, layerCapacity: 1, memberCapacity: 1);
        var l1 = layers1.CreateLayer(initiallyActive: true);
        layers1.Assign(l1, e1);
        layers1.Freeze();

        var layers2 = new SceneLayerController(scene2, layerCapacity: 1, memberCapacity: 1);
        var l2 = layers2.CreateLayer(initiallyActive: false);
        layers2.Assign(l2, e2);
        layers2.Freeze();

        scene1.Initialize(renderer1);
        scene2.Initialize(renderer2);

        Assert.True(renderer1.Batches[0].Instances[0].Visible);
        Assert.False(renderer2.Batches[0].Instances[0].Visible);

        layers1.Hide(l1);
        scene1.Draw(renderer1);
        scene2.Draw(renderer2);
        Assert.False(renderer1.Batches[0].Instances[0].Visible);
        Assert.False(renderer2.Batches[0].Instances[0].Visible);
        Assert.Empty(renderer2.Updates);

        // Rebuild a fresh controller on a fresh scene without global residue.
        var scene3 = new GameScene();
        var renderer3 = new RecordingRenderer();
        var e3 = scene3.Add(Primitives.Cube(), new(0, 0, 0));
        var layers3 = new SceneLayerController(scene3, layerCapacity: 1, memberCapacity: 1);
        var l3 = layers3.CreateLayer(initiallyActive: true);
        layers3.Assign(l3, e3);
        layers3.Freeze();
        scene3.Initialize(renderer3);
        Assert.True(renderer3.Batches[0].Instances[0].Visible);
    }

    [Fact]
    public void ProlongedCyclesAllocateZeroManagedBytesAndKeepStableUpdateCounts()
    {
        const int persistentCount = 64;
        const int layerACount = 128;
        const int layerBCount = 128;

        var scene = new GameScene();
        var renderer = new RecordingRenderer { RecordUpdates = false };

        for (int i = 0; i < persistentCount; i++)
            scene.Add(Primitives.Cube(), new(i, 0, 0));

        var aEntities = new Entity[layerACount];
        var bEntities = new Entity[layerBCount];
        for (int i = 0; i < layerACount; i++)
            aEntities[i] = scene.Add(Primitives.Cube(), new(i, 1, 0));
        for (int i = 0; i < layerBCount; i++)
            bEntities[i] = scene.Add(Primitives.Cube(), new(i, 2, 0));

        var layers = new SceneLayerController(scene, layerCapacity: 2, memberCapacity: layerACount + layerBCount);
        var areaA = layers.CreateLayer(initiallyActive: true);
        var areaB = layers.CreateLayer(initiallyActive: false);
        for (int i = 0; i < layerACount; i++)
            layers.Assign(areaA, aEntities[i]);
        for (int i = 0; i < layerBCount; i++)
            layers.Assign(areaB, bEntities[i]);
        layers.Freeze();
        scene.Initialize(renderer);

        // Warm up.
        for (int i = 0; i < 64; i++)
        {
            layers.Switch(areaA, areaB);
            scene.Draw(renderer);
            layers.Switch(areaB, areaA);
            scene.Draw(renderer);
        }

        renderer.ResetUpdates();
        long before = GC.GetAllocatedBytesForCurrentThread();
        const int cycles = 500;
        for (int i = 0; i < cycles; i++)
        {
            layers.Switch(areaA, areaB);
            scene.Draw(renderer);
            layers.Switch(areaB, areaA);
            scene.Draw(renderer);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
        Assert.Equal(cycles * 2 * (layerACount + layerBCount), renderer.UpdateCount);
    }
}
