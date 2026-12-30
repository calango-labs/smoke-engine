using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SceneResidencyControllerTests
{
    internal sealed class TrackingRenderer : IViewportRenderer
    {
        private int _nextHandle = 1;
        public HashSet<MeshBatchHandle> LiveBatches { get; } = [];
        public int SetBatchPreviewCalls { get; private set; }
        public int AddCalls { get; private set; }
        public int RemoveCalls { get; private set; }
        public int UpdateCalls { get; private set; }
        public int FailOnAddCallNumber { get; set; } = -1;

        public string DeviceName => "Tracking";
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

        public void SetBatchPreview(string name, Vector3 boundsMin, Vector3 boundsMax) => SetBatchPreviewCalls++;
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
            AddCalls++;
            if (FailOnAddCallNumber > 0 && AddCalls == FailOnAddCallNumber)
                throw new InvalidOperationException($"Injected upload failure on AddMeshBatch #{AddCalls}.");

            var handle = new MeshBatchHandle(_nextHandle++);
            LiveBatches.Add(handle);
            return handle;
        }

        public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance)
        {
            if (!LiveBatches.Contains(batch))
                throw new InvalidOperationException($"Attempted to update removed batch {batch.Value}.");
            UpdateCalls++;
        }

        public bool RemoveMeshBatch(MeshBatchHandle batch)
        {
            RemoveCalls++;
            return LiveBatches.Remove(batch);
        }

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
    public void AdditiveCommitAndUnloadPreservesPersistentAndOtherAreasWithoutCallingSetBatchPreview()
    {
        var renderer = new TrackingRenderer();
        var controller = new SceneResidencyController(maxResidentScenes: 4);
        var sharedCube = Primitives.Cube();

        var persistentScene = new GameScene();
        var pEntity = persistentScene.Add(sharedCube, new(-3f, 0f, 0f));
        var hPersist = controller.Prepare("persistent", new PreparedScene(persistentScene), isPersistent: true);
        controller.Commit(hPersist, renderer);

        var sceneA = new GameScene();
        var aEntity = sceneA.Add(sharedCube, new(0f, 0f, 0f));
        var hA = controller.Prepare("area-a", new PreparedScene(sceneA));
        controller.Commit(hA, renderer);

        var sceneB = new GameScene();
        var bEntity = sceneB.Add(sharedCube, new(3f, 0f, 0f));
        var hB = controller.Prepare("area-b", new PreparedScene(sceneB));
        controller.Commit(hB, renderer);

        Assert.Equal(0, renderer.SetBatchPreviewCalls);
        Assert.Equal(3, renderer.LiveBatches.Count);
        Assert.Equal(3, controller.ActiveCount);

        // Unload A: B and persistent remain active and drawable.
        Assert.True(controller.Unload(hA, renderer));
        Assert.False(controller.IsHandleValid(hA));
        Assert.Equal(2, renderer.LiveBatches.Count);
        Assert.Equal(2, controller.ActiveCount);

        bEntity.Position = new(4f, 1f, 0f);
        pEntity.Position = new(-4f, 0f, 0f);
        controller.DrawActive(renderer);
        Assert.Equal(2, renderer.UpdateCalls);

        // Unload B: only persistent remains.
        Assert.True(controller.Unload(hB, renderer));
        Assert.Single(renderer.LiveBatches);
        Assert.Equal(1, controller.ActiveCount);

        // UnloadNonPersistent never removes persistent.
        Assert.Equal(0, controller.UnloadNonPersistent(renderer));
        Assert.Single(renderer.LiveBatches);

        // Repeated unload on stale handle is safe no-op.
        Assert.False(controller.Unload(hA, renderer));
        Assert.False(controller.Unload(hB, renderer));

        controller.Shutdown(renderer);
        Assert.Empty(renderer.LiveBatches);
    }

    [Fact]
    public void PartialUploadFailureRollsBackOnlyNewBatchesAndPreservesExistingScenes()
    {
        var renderer = new TrackingRenderer();
        var controller = new SceneResidencyController(maxResidentScenes: 4);
        var cube = Primitives.Cube();
        var sphere = Primitives.Sphere(0.5f);

        var sceneA = new GameScene();
        sceneA.Add(cube, Vector3.Zero);
        var hA = controller.Prepare("area-a", new PreparedScene(sceneA));
        controller.Commit(hA, renderer);
        Assert.Single(renderer.LiveBatches);

        // Area B has 2 batches (cube + sphere); fail on the 3rd AddMeshBatch call (the 2nd batch of Area B).
        var sceneB = new GameScene();
        sceneB.Add(cube, new(2f, 0f, 0f));
        sceneB.Add(sphere, new(2f, 2f, 0f));
        var hB = controller.Prepare("area-b", new PreparedScene(sceneB));

        renderer.FailOnAddCallNumber = 3;
        Assert.Throws<InvalidOperationException>(() => controller.Commit(hB, renderer));

        // Batch 1 of Area B must have been rolled back; Area A's batch must still be intact.
        Assert.Single(renderer.LiveBatches);
        Assert.Equal(1, controller.ActiveCount);
        Assert.Equal(ResidentSceneState.Faulted, controller.GetState(hB));
        Assert.True(controller.TryGetError(hB, out var err) && err is InvalidOperationException);

        // Unload faulted slot and retry cleanly.
        Assert.True(controller.Unload(hB, renderer));
        renderer.FailOnAddCallNumber = -1;
        var sceneBRetry = new GameScene();
        sceneBRetry.Add(cube, new(2f, 0f, 0f));
        sceneBRetry.Add(sphere, new(2f, 2f, 0f));
        var hBRetry = controller.Prepare("area-b", new PreparedScene(sceneBRetry));
        controller.Commit(hBRetry, renderer);
        Assert.Equal(3, renderer.LiveBatches.Count);
    }

    [Fact]
    public async Task AsyncPreparationHandlesCancellationAndLateCompletionSafely()
    {
        var renderer = new TrackingRenderer();
        var controller = new SceneResidencyController(maxResidentScenes: 2);
        var cube = Primitives.Cube();

        // Cancel before completion.
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepTask = controller.PrepareAsync("area-cancel", async ct =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            var s = new GameScene();
            s.Add(cube, Vector3.Zero);
            return new PreparedScene(s);
        }, cancellationToken: cts.Token);

        await started.Task;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepTask.AsTask());
        Assert.Equal(0, controller.OccupiedCount);

        // Late completion after Unload during preparation must invoke onUnload and never publish.
        var unblockLate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool onUnloadCalled = false;
        var lateTask = controller.PrepareAsync("area-late", async _ =>
        {
            lateStarted.TrySetResult();
            await unblockLate.Task;
            var s = new GameScene();
            s.Add(cube, Vector3.Zero);
            return new PreparedScene(s, onUnload: () => onUnloadCalled = true);
        }, cancellationToken: TestContext.Current.CancellationToken);

        await lateStarted.Task;
        Assert.True(controller.TryFindById("area-late", out var preparingHandle));
        Assert.True(controller.Unload(preparingHandle, renderer));
        unblockLate.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lateTask.AsTask());
        Assert.True(onUnloadCalled);
        Assert.Equal(0, controller.OccupiedCount);
    }

    [Fact]
    public void HundredHeadlessCyclesVerifySlotReuseGenerationAndZeroDrawAllocations()
    {
        var renderer = new TrackingRenderer();
        var controller = new SceneResidencyController(maxResidentScenes: 3);
        var cube = Primitives.Cube();

        var persistent = new GameScene();
        persistent.Add(cube, new(-10f, 0f, 0f));
        var hPersist = controller.Prepare("persist", new PreparedScene(persistent), isPersistent: true);
        controller.Commit(hPersist, renderer);

        ResidentSceneHandle previousHandle = default;
        var firstScene = new GameScene();
        firstScene.Add(cube, Vector3.Zero);
        var current = controller.Prepare("area-0", new PreparedScene(firstScene));
        controller.Commit(current, renderer);

        for (int i = 1; i <= 120; i++)
        {
            var nextScene = new GameScene();
            nextScene.Add(cube, new(i, 0f, 0f));
            var next = controller.Prepare($"area-{i}", new PreparedScene(nextScene));
            controller.Replace(current, next, renderer);

            Assert.False(controller.IsHandleValid(current));
            if (previousHandle.IsValid)
                Assert.False(controller.IsHandleValid(previousHandle));

            previousHandle = current;
            current = next;
            Assert.Equal(2, renderer.LiveBatches.Count);
            Assert.Equal(2, controller.ActiveCount);
        }

        // Steady-state DrawActive must allocate 0 bytes.
        controller.DrawActive(renderer);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            controller.DrawActive(renderer);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, alloc);

        controller.Shutdown(renderer);
        Assert.Empty(renderer.LiveBatches);
    }

    [Fact]
    public void BudgetOverflowPoliciesRejectOrEvictExplicitlyAndRendererRecreationReattaches()
    {
        var renderer = new TrackingRenderer();
        var controller = new SceneResidencyController(maxResidentScenes: 4, maxTotalBatches: 2);
        var cube = Primitives.Cube();
        var sphere = Primitives.Sphere(0.5f);

        var sceneA = new GameScene();
        sceneA.Add(cube, Vector3.Zero);
        var hA = controller.Prepare("a", new PreparedScene(sceneA));
        controller.Commit(hA, renderer);

        var sceneB = new GameScene();
        sceneB.Add(cube, new(1f, 0f, 0f));
        sceneB.Add(sphere, new(2f, 0f, 0f));
        var hB = controller.Prepare("b", new PreparedScene(sceneB));

        // 1 + 2 = 3 > 2 -> Reject keeps A intact.
        Assert.Throws<InvalidOperationException>(() =>
            controller.Replace(hA, hB, renderer, ResidencyBudgetOverflowPolicy.Reject));
        Assert.Equal(ResidentSceneState.Active, controller.GetState(hA));
        Assert.Equal(ResidentSceneState.Prepared, controller.GetState(hB));
        Assert.Single(renderer.LiveBatches);

        // EvictSourceFirst unloads A then commits B (0 + 2 <= 2).
        controller.Replace(hA, hB, renderer, ResidencyBudgetOverflowPolicy.EvictSourceFirst);
        Assert.False(controller.IsHandleValid(hA));
        Assert.Equal(ResidentSceneState.Active, controller.GetState(hB));
        Assert.Equal(2, renderer.LiveBatches.Count);

        // Renderer recreation re-attaches active scenes.
        var renderer2 = new TrackingRenderer();
        controller.ReattachToRenderer(renderer2);
        Assert.Equal(2, renderer2.LiveBatches.Count);
    }

    [Fact]
    public void UnloadedSceneIsCollectibleWhenConsumerDropsExternalReferences()
    {
        var renderer = new TrackingRenderer();
        var controller = new SceneResidencyController(maxResidentScenes: 2);

        WeakReference weak = CreateCommitAndUnload(controller, renderer);
        for (int i = 0; i < 5 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);

        static WeakReference CreateCommitAndUnload(SceneResidencyController ctrl, TrackingRenderer r)
        {
            var scene = new GameScene();
            scene.Add(Primitives.Cube(), Vector3.Zero);
            var h = ctrl.Prepare("ephemeral", new PreparedScene(scene));
            ctrl.Commit(h, r);
            var wr = new WeakReference(scene);
            ctrl.Unload(h, r);
            return wr;
        }
    }

    [Fact]
    public void UnloadWithoutRendererArgumentReleasesViaOwningRendererAndRejectsWrongRenderer()
    {
        var rendererA = new TrackingRenderer();
        var rendererB = new TrackingRenderer();
        var controller = new SceneResidencyController(maxResidentScenes: 4);
        var cube = Primitives.Cube();

        // Create a coincident MeshBatchHandle(1) on rendererB that must NEVER be touched by rendererA operations!
        var foreignScene = new GameScene();
        foreignScene.Add(cube, new(10f, 0f, 0f));
        foreignScene.InitializeAdditive(rendererB);
        Assert.Single(rendererB.LiveBatches);

        var sceneA = new GameScene();
        sceneA.Add(cube, Vector3.Zero);
        var handleA = controller.Prepare("area-a", new PreparedScene(sceneA));
        controller.Commit(handleA, rendererA);
        Assert.Single(rendererA.LiveBatches);

        // Passing wrong renderer must reject BEFORE any mutation and never discard rendererB's coincident handle #1.
        Assert.Throws<InvalidOperationException>(() => controller.Unload(handleA, rendererB));
        Assert.True(controller.IsHandleValid(handleA));
        Assert.Equal(1, controller.ActiveCount);
        Assert.Equal(1, controller.OccupiedCount);
        Assert.Equal(1, controller.TotalRegisteredBatches);
        Assert.Single(rendererA.LiveBatches);
        Assert.Single(rendererB.LiveBatches);

        // Replace with wrong renderer must also reject before mutating source or target.
        var sceneNext = new GameScene();
        sceneNext.Add(cube, new(2f, 0f, 0f));
        var handleNext = controller.Prepare("area-next", new PreparedScene(sceneNext));
        Assert.Throws<InvalidOperationException>(() => controller.Replace(handleA, handleNext, rendererB));
        Assert.True(controller.IsHandleValid(handleA));
        Assert.Equal(ResidentSceneState.Active, controller.GetState(handleA));
        Assert.Equal(ResidentSceneState.Prepared, controller.GetState(handleNext));
        Assert.Single(rendererA.LiveBatches);
        Assert.Single(rendererB.LiveBatches);

        // Unload(handle) without renderer argument releases via real owner (rendererA) and leaves rendererB untouched.
        Assert.True(controller.Unload(handleA));
        Assert.False(controller.IsHandleValid(handleA));
        Assert.Empty(rendererA.LiveBatches);
        Assert.Single(rendererB.LiveBatches);
        Assert.Equal(0, controller.ActiveCount);
        Assert.Equal(0, controller.TotalRegisteredBatches);

        // Commit handleNext on rendererA, then reattach to rendererB -> owner switches to rendererB!
        controller.Commit(handleNext, rendererA);
        Assert.Single(rendererA.LiveBatches);
        controller.ReattachToRenderer(rendererB);
        Assert.Equal(2, rendererB.LiveBatches.Count);

        // Old rendererA is now rejected; no-arg Unload releases from new owner rendererB.
        Assert.Throws<InvalidOperationException>(() => controller.Unload(handleNext, rendererA));
        Assert.True(controller.IsHandleValid(handleNext));
        Assert.True(controller.Unload(handleNext));
        Assert.Single(rendererB.LiveBatches); // only foreignScene remains on rendererB!

        foreignScene.ReleaseRendererResources(rendererB);
        Assert.Empty(rendererB.LiveBatches);
    }

    [Fact]
    public void UnloadNonPersistentAndShutdownEnforceRendererOwnershipAndSurviveThrowingCallbacks()
    {
        var rendererA = new TrackingRenderer();
        var rendererB = new TrackingRenderer();
        var controller = new SceneResidencyController(maxResidentScenes: 6);
        var cube = Primitives.Cube();

        var pScene = new GameScene();
        pScene.Add(cube, new(-1, 0, 0));
        var hPersist = controller.Prepare("persist", new PreparedScene(pScene), isPersistent: true);
        controller.Commit(hPersist, rendererA);

        int secondCallbackCalls = 0;
        var s1 = new GameScene();
        s1.Add(cube, new(1, 0, 0));
        var h1 = controller.Prepare("temp-1", new PreparedScene(s1, onUnload: () => throw new InvalidOperationException("boom-1")));
        controller.Commit(h1, rendererA);

        var s2 = new GameScene();
        s2.Add(cube, new(2, 0, 0));
        var h2 = controller.Prepare("temp-2", new PreparedScene(s2, onUnload: () => secondCallbackCalls++));
        controller.Commit(h2, rendererA);

        // Wrong renderer rejected before any mutation.
        Assert.Throws<InvalidOperationException>(() => controller.UnloadNonPersistent(rendererB));
        Assert.Equal(3, controller.ActiveCount);
        Assert.Equal(3, rendererA.LiveBatches.Count);

        // No-arg UnloadNonPersistent throws boom-1 BUT still unloads temp-2 and releases BOTH GPU batches!
        var ex = Assert.Throws<InvalidOperationException>(() => controller.UnloadNonPersistent());
        Assert.Equal("boom-1", ex.Message);
        Assert.Equal(1, secondCallbackCalls);
        Assert.Equal(1, controller.ActiveCount);
        Assert.Single(rendererA.LiveBatches);
        Assert.True(controller.IsHandleValid(hPersist));

        // Shutdown with wrong renderer rejects before marking disposed, allowing retry with Shutdown().
        Assert.Throws<InvalidOperationException>(() => controller.Shutdown(rendererB));
        Assert.Single(rendererA.LiveBatches);
        Assert.True(controller.IsHandleValid(hPersist));

        // Add another scene with throwing callback before Shutdown().
        var s3 = new GameScene();
        s3.Add(cube, new(3, 0, 0));
        var h3 = controller.Prepare("temp-3", new PreparedScene(s3, onUnload: () => throw new InvalidOperationException("boom-3")));
        controller.Commit(h3, rendererA);
        Assert.Equal(2, rendererA.LiveBatches.Count);

        var shutdownEx = Assert.Throws<InvalidOperationException>(() => controller.Shutdown());
        Assert.Equal("boom-3", shutdownEx.Message);
        Assert.Empty(rendererA.LiveBatches);
        Assert.Equal(0, controller.ActiveCount);
        Assert.Equal(0, controller.OccupiedCount);

        // Double shutdown is a safe no-op.
        controller.Shutdown();
        Assert.Empty(rendererA.LiveBatches);
    }
}
