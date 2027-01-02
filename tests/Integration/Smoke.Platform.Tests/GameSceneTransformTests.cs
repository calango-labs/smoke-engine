using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GameSceneTransformTests
{
    private static readonly Quaternion QuarterYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);

    private static void AssertNear(Vector3 expected, Vector3 actual) =>
        Assert.True(Vector3.Distance(expected, actual) < 1e-5f, $"Expected {expected}, actual {actual}.");

    [Fact]
    public void DefaultsKeepInstancesBitIdentical()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var entity = scene.Add(Primitives.Box(new(0.3f, 0.7f, 1.1f)), new(0.1f, 0.2f, 0.3f));
        scene.Attach(entity, Primitives.Sphere(0.35f), new(-0f, 0.9f, -0.4f));
        var other = scene.Add(Primitives.Cube(), new(4, 0, 0));

        Assert.Equal(Quaternion.Identity, entity.Orientation);
        Assert.Equal(Vector3.One, entity.Scale);
        // A transform on another entity switches the scene to the transformed path.
        other.Scale = new(2f);
        scene.Initialize(renderer);

        AssertExact(renderer.Batches[0].Instances[0], new(0.1f, 0.2f, 0.3f), new(0.3f, 0.7f, 1.1f));
        AssertExact(renderer.Batches[1].Instances[0], new Vector3(0.1f, 0.2f, 0.3f) + new Vector3(-0f, 0.9f, -0.4f), new(0.7f));

        static void AssertExact(ViewportMeshInstance instance, Vector3 position, Vector3 scale)
        {
            Assert.Equal(BitsOf(position), BitsOf(instance.Position));
            Assert.Equal(BitsOf(scale), BitsOf(instance.Scale));
            Assert.Equal(Quaternion.Identity, instance.Orientation);
        }

        static (int, int, int) BitsOf(Vector3 v) =>
            (BitConverter.SingleToInt32Bits(v.X), BitConverter.SingleToInt32Bits(v.Y), BitConverter.SingleToInt32Bits(v.Z));
    }

    [Fact]
    public void InvalidTransformsThrowAndLeaveStateUnchanged()
    {
        var scene = new GameScene();
        var entity = scene.Add(Primitives.Cube());

        foreach (var invalid in new Quaternion[]
        {
            default,
            new(1e-8f, 0, 0, 0),
            new(float.NaN, 0, 0, 1),
            new(0, float.PositiveInfinity, 0, 1),
            new(0, 0, 0, float.NegativeInfinity)
        })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => entity.Orientation = invalid);
        }

        foreach (var invalid in new Vector3[]
        {
            default,
            new(0, 1, 1),
            new(1, -1, 1),
            new(1, 1, float.NaN),
            new(float.PositiveInfinity, 1, 1)
        })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => entity.Scale = invalid);
        }

        Assert.Equal(Quaternion.Identity, entity.Orientation);
        Assert.Equal(Vector3.One, entity.Scale);
    }

    [Theory]
    [InlineData(5f)]
    [InlineData(1e30f)]
    [InlineData(1e-4f)]
    public void OrientationIsNormalized(float magnitude)
    {
        var scene = new GameScene();
        var entity = scene.Add(Primitives.Cube());

        entity.Orientation = new(0, magnitude, 0, magnitude);

        Assert.Equal(1f, entity.Orientation.Length(), 5);
        Assert.Equal(QuarterYaw.Y, entity.Orientation.Y, 5);
        Assert.Equal(QuarterYaw.W, entity.Orientation.W, 5);
    }

    [Fact]
    public void AttachedPartsFollowRootRotationAndScale()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var root = scene.Add(Primitives.Box(new(1, 2, 3)), new(10, 0, 0));
        root.Orientation = QuarterYaw;
        root.Scale = new(2, 3, 4);
        // Attached and added after the transform storage exists.
        scene.Attach(root, Primitives.Sphere(0.5f), new(1, 1, 0));
        var later = scene.Add(Primitives.Cube(), new(0, 5, 0));
        scene.Initialize(renderer);

        var body = renderer.Batches[0].Instances[0];
        var sphere = renderer.Batches[1].Instances[0];
        AssertNear(new(10, 0, 0), body.Position);
        Assert.Equal(new Vector3(2, 6, 12), body.Scale);
        // Offset (1, 1, 0) scaled to (2, 3, 0), then yawed +90 degrees: X maps to -Z.
        AssertNear(new(10, 3, -2), sphere.Position);
        Assert.Equal(new Vector3(2, 3, 4), sphere.Scale);
        Assert.Equal(root.Orientation, sphere.Orientation);
        Assert.Equal(Quaternion.Identity, later.Orientation);
        Assert.Equal(Vector3.One, renderer.Batches[0].Instances[1].Scale);
    }

    [Fact]
    public void CopyPartsReturnsEntityRelativeVisualScale()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var root = scene.Add(Primitives.Box(new(1, 2, 3)));
        scene.Attach(root, Primitives.Sphere(0.5f), new(1, 1, 0));
        root.Scale = new(2);
        root.Orientation = QuarterYaw;
        scene.Initialize(renderer);

        var parts = new EntityPart[2];
        Assert.Equal(2, scene.CopyParts(root, parts));

        Assert.Equal(new Vector3(1, 2, 3), parts[0].Scale);
        Assert.Equal(Vector3.One, parts[1].Scale);
        Assert.Equal(new Vector3(1, 1, 0), parts[1].Offset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TransformsFirstSetAfterSealingUpdateDrawnInstancesWithoutCompounding(bool initializeFirst)
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var root = scene.Add(Primitives.Box(new(1, 2, 3)));
        scene.Attach(root, Primitives.Cube(), new(1, 0, 0));
        if (initializeFirst)
            scene.Initialize(renderer);
        else
            scene.Seal();

        root.Scale = new(2);
        root.Orientation = QuarterYaw;
        if (!initializeFirst)
            scene.Initialize(renderer);
        else
            scene.Draw(renderer);
        root.Scale = new(3);
        renderer.Updates.Clear();
        scene.Draw(renderer);

        var updates = renderer.Updates.OrderBy(update => update.Index).ToArray();
        Assert.Equal(new Vector3(3, 6, 9), updates[0].Instance.Scale);
        Assert.Equal(new Vector3(3), updates[1].Instance.Scale);
        AssertNear(new(0, 0, -3), updates[1].Instance.Position);

        root.Scale = Vector3.One;
        root.Orientation = Quaternion.Identity;
        renderer.Updates.Clear();
        scene.Draw(renderer);

        updates = renderer.Updates.OrderBy(update => update.Index).ToArray();
        Assert.Equal(new Vector3(1, 2, 3), updates[0].Instance.Scale);
        Assert.Equal(new Vector3(1, 0, 0), updates[1].Instance.Position);
        Assert.Equal(Quaternion.Identity, updates[1].Instance.Orientation);
    }

    [Fact]
    public void UnchangedTransformsSubmitNothing()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var entity = scene.Add(Primitives.Cube());
        scene.Initialize(renderer);

        entity.Scale = Vector3.One;
        entity.Orientation = Quaternion.Identity;
        entity.Orientation = new(0, 0, 0, 4);
        scene.Draw(renderer);

        Assert.Empty(renderer.Updates);
    }

    [Fact]
    public void PreviewBoundsIncludeRootRotationAndScale()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var root = scene.Add(Primitives.Box(new(4, 1, 1)), new(10, 0, 0));
        root.Orientation = QuarterYaw;
        root.Scale = new(2);
        scene.Initialize(renderer);

        AssertNear(new(9, -1, -4), renderer.Preview!.Value.Min);
        AssertNear(new(11, 1, 4), renderer.Preview.Value.Max);
    }

    [Fact]
    public void TransformUpdatesAllocateZeroBytes()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var root = scene.Add(Primitives.Box(new(1, 1, 2)));
        scene.Attach(root, Primitives.Sphere(0.4f), new(0, 0.8f, 0));
        scene.Initialize(renderer);

        // Warm up, including the one-time allocation of transform storage.
        for (int i = 1; i <= 64; i++)
            Step(i);

        renderer.Updates.EnsureCapacity(4096);
        renderer.Updates.Clear();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 2000; i++)
            Step(i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(4000, renderer.Updates.Count);

        void Step(int i)
        {
            root.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, i * 0.01f);
            root.Scale = new(1f + (i & 7) * 0.1f);
            scene.Draw(renderer);
        }
    }
}

internal sealed class RecordingViewportRenderer : IViewportRenderer
{
    public sealed record BatchRecord(MeshBatchHandle Handle, MeshData Mesh, List<ViewportMeshInstance> Instances,
        RgbaTextureImage[] Images, MeshTexture[] Textures);
    public readonly record struct InstanceUpdate(MeshBatchHandle Handle, int Index, ViewportMeshInstance Instance);

    /// <summary>One skinned batch with the palettes last submitted to it.</summary>
    public sealed record SkinnedRecord(SkinnedBatchHandle Handle, SkinnedMeshData Mesh, ViewportMeshInstance[] Instances,
        Vector3 BoundsMin, Vector3 BoundsMax, Matrix4x4[] Palettes)
    {
        public int PaletteSubmissions { get; set; }
        public Span<Matrix4x4> Palette(int instance) => Palettes.AsSpan(instance * Mesh.JointCount, Mesh.JointCount);
    }
    public readonly record struct SkinnedUpdate(SkinnedBatchHandle Handle, int Index, ViewportMeshInstance Instance);

    public List<SkinnedRecord> SkinnedBatches { get; } = [];
    public List<SkinnedUpdate> SkinnedUpdates { get; } = [];
    /// <summary>Handle values passed to the remove calls, in order.</summary>
    public List<int> Removed { get; } = [];
    /// <summary>The upload, counted from zero over both batch kinds, that throws.</summary>
    public int FailingUpload { get; set; } = -1;
    public bool FailPalettes { get; set; }
    /// <summary>False makes the renderer refuse to resize batches, as the interface allows.</summary>
    public bool CanResize { get; set; } = true;
    public int Resizes { get; private set; }
    public int Uploads => _uploads;
    public List<(Vector3 Min, Vector3 Max)> SceneBounds { get; } = [];
    public void SetSceneBounds(Vector3 boundsMin, Vector3 boundsMax) => SceneBounds.Add((boundsMin, boundsMax));
    /// <summary>The instances that each static batch holds now, without the removed batches.</summary>
    public Dictionary<int, List<ViewportMeshInstance>> Resident { get; } = [];
    public IEnumerable<ViewportMeshInstance> Visible => Resident.Values.SelectMany(static batch => batch).Where(static pose => pose.Visible);
    private int _uploads;

    public (Vector3 Min, Vector3 Max)? Preview { get; private set; }
    public List<BatchRecord> Batches { get; } = [];
    public List<InstanceUpdate> Updates { get; } = [];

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
    public void SetBatchPreview(string name, Vector3 boundsMin, Vector3 boundsMax) => Preview = (boundsMin, boundsMax);
    public void SetLocalLights(ReadOnlySpan<LocalLight> lights) { }
    public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) { }
    public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) { }
    public void SetMeshInstance(int index, ViewportMeshInstance instance) { }
    public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
    public Camera3D SubmittedCamera { get; private set; }
    public void SetCamera(in Camera3D camera) => SubmittedCamera = camera;
    public void ClearCustomCamera() { }
    public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
        ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default)
    {
        CountUpload();
        var handle = new MeshBatchHandle(Batches.Count + 1);
        Batches.Add(new BatchRecord(handle, mesh, [.. poses], images.ToArray(), textures.ToArray()));
        Resident.Add(handle.Value, [.. poses]);
        return handle;
    }
    public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance)
    {
        Updates.Add(new InstanceUpdate(batch, index, instance));
        if (Resident.TryGetValue(batch.Value, out var poses))
            poses[index] = instance;
    }
    public bool ReplaceMeshBatchInstances(MeshBatchHandle batch, ReadOnlySpan<ViewportMeshInstance> poses)
    {
        if (!CanResize)
            return false;
        Resizes++;
        Resident[batch.Value] = [.. poses];
        return true;
    }
    public bool RemoveMeshBatch(MeshBatchHandle batch)
    {
        Removed.Add(batch.Value);
        Resident.Remove(batch.Value);
        return true;
    }
    private void CountUpload()
    {
        if (_uploads++ == FailingUpload)
            throw new InvalidOperationException("Upload failed.");
    }
    public SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax,
        ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default)
    {
        CountUpload();
        // Offset from the static handles so that Removed tells them apart.
        var handle = new SkinnedBatchHandle(101 + SkinnedBatches.Count);
        SkinnedBatches.Add(new(handle, mesh, poses.ToArray(), boundsMin, boundsMax, new Matrix4x4[poses.Length * mesh.JointCount]));
        return handle;
    }
    public void SetSkinnedMeshPalettes(SkinnedBatchHandle batch, ReadOnlySpan<Matrix4x4> palettes)
    {
        if (FailPalettes)
            throw new InvalidOperationException("Palette submission failed.");
        var record = SkinnedBatches[batch.Value - 101];
        // Assertions allocate, and the zero-allocation tests draw through this method.
        if (record.Palettes.Length != palettes.Length)
            throw new ArgumentException("Expected every palette of the batch.", nameof(palettes));
        palettes.CopyTo(record.Palettes);
        record.PaletteSubmissions++;
    }
    public void SetSkinnedMeshInstance(SkinnedBatchHandle batch, int index, ViewportMeshInstance instance)
    {
        SkinnedBatches[batch.Value - 101].Instances[index] = instance;
        SkinnedUpdates.Add(new(batch, index, instance));
    }
    public bool ReplaceSkinnedMeshBatchInstances(SkinnedBatchHandle batch, ReadOnlySpan<ViewportMeshInstance> poses,
        Vector3 boundsMin, Vector3 boundsMax)
    {
        if (!CanResize)
            return false;
        Resizes++;
        var record = SkinnedBatches[batch.Value - 101];
        var palettes = record.Palettes;
        Array.Resize(ref palettes, poses.Length * record.Mesh.JointCount);
        SkinnedBatches[batch.Value - 101] = record with { Instances = poses.ToArray(), BoundsMin = boundsMin, BoundsMax = boundsMax, Palettes = palettes };
        return true;
    }
    public bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batch)
    {
        Removed.Add(batch.Value);
        return true;
    }
    public void SetUIFontAtlases(MsdfFontAtlasSet atlases) { }
    public void SetUIDrawList(UIDrawList? drawList) { }
    public void RenderFrame(uint width, uint height) => PresentedFrameCount++;
    public void Dispose() { }
}
