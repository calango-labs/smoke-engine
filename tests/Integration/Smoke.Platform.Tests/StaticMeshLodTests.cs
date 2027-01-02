using Smoke.Assets;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

/// <summary>Levels of detail and draw distance of static meshes in a <see cref="GameScene"/>.</summary>
public sealed class StaticMeshLodTests
{
    private static readonly MeshData Full = PrimitiveMeshBuilder.CreateSphere(32, 24);
    private static readonly MeshData Middle = PrimitiveMeshBuilder.CreateSphere(16, 8);
    private static readonly MeshData Far = PrimitiveMeshBuilder.CreateSphere(6, 4);

    private static readonly MeshLod[] Lods = [new(Middle, 0.25f), new(Far, 0.08f)];

    private static MeshVisual Visual(float maxDrawDistance = 0f) =>
        new(Full) { Lods = Lods, MaxDrawDistance = maxDrawDistance };

    // The bounds of the unit sphere are a unit cube.
    private static float SwitchDistance(float screenSize, float scale = 1f) =>
        MathF.Sqrt(3f) * 0.5f * scale / MathF.Tan(MathF.PI / 6f) / screenSize;

    /// <summary>The single mesh that a renderer draws for an instance at this distance, or null.</summary>
    private static MeshData? DrawnAt(RecordingViewportRenderer renderer, float distance, int index = 0)
    {
        MeshData? drawn = null;
        foreach (var batch in renderer.Batches)
        {
            var pose = batch.Instances[index];
            foreach (var update in renderer.Updates)
            {
                if (update.Handle == batch.Handle && update.Index == index)
                    pose = update.Instance;
            }
            if (!pose.Visible || !pose.DrawDistance.Contains(pose.Position + new Vector3(0f, 0f, distance), pose.Position))
                continue;
            Assert.Null(drawn);
            drawn = batch.Mesh;
        }
        return drawn;
    }

    [Fact]
    public void DistanceChoosesOneLevel()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        scene.Add(Visual(), new(5f, 0f, 0f));
        scene.Initialize(renderer);

        Assert.Equal(1, scene.BatchCount);
        Assert.Equal([Full, Middle, Far], renderer.Batches.Select(static batch => batch.Mesh));
        float middle = SwitchDistance(0.25f), far = SwitchDistance(0.08f);
        Assert.Same(Full, DrawnAt(renderer, 0f));
        Assert.Same(Full, DrawnAt(renderer, middle * 0.99f));
        Assert.Same(Middle, DrawnAt(renderer, middle * 1.01f));
        Assert.Same(Middle, DrawnAt(renderer, far * 0.99f));
        Assert.Same(Far, DrawnAt(renderer, far * 1.01f));
        Assert.Same(Far, DrawnAt(renderer, 1e6f));
    }

    [Fact]
    public void LargerEntitiesKeepTheirDetailFarther()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var entity = scene.Add(Visual());
        scene.Initialize(renderer);
        entity.Scale = new(1f, 3f, 1f);
        scene.Draw(renderer);

        float middle = SwitchDistance(0.25f, scale: 3f);
        Assert.Same(Full, DrawnAt(renderer, middle * 0.99f));
        Assert.Same(Middle, DrawnAt(renderer, middle * 1.01f));
    }

    [Fact]
    public void LevelsWaitForTheCenterOfAnOffsetMesh()
    {
        static MeshData Moved(MeshData mesh) => new(mesh.Name,
            [.. mesh.Vertices.ToArray().Select(static vertex => new MeshVertex(vertex.X + 100f, vertex.Y, vertex.Z, 1f, 1f, 1f))],
            mesh.Indices.ToArray(), mesh.Primitives.ToArray(), mesh.Materials.ToArray());
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var full = Moved(Full);
        scene.Add(new MeshVisual(full) { Lods = new MeshLod[] { new(Moved(Middle), 0.25f) } });
        scene.Initialize(renderer);

        // The camera can stand on the mesh at this distance from its origin.
        Assert.Same(full, DrawnAt(renderer, 100f));
        Assert.NotSame(full, DrawnAt(renderer, 101f + SwitchDistance(0.25f)));
    }

    [Fact]
    public void DrawDistanceLimitsEveryLevel()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        float middle = SwitchDistance(0.25f), far = SwitchDistance(0.08f);
        scene.Add(Visual(far * 2f));
        scene.Add(Visual(middle * 2f));
        scene.Add(Visual(middle * 0.5f));
        scene.Initialize(renderer);

        Assert.Equal(3, renderer.Batches.Count);
        Assert.Same(Far, DrawnAt(renderer, far * 1.9f, 0));
        Assert.Null(DrawnAt(renderer, far * 2.1f, 0));
        Assert.Same(Middle, DrawnAt(renderer, middle * 1.9f, 1));
        Assert.Null(DrawnAt(renderer, middle * 2.1f, 1));
        Assert.Same(Full, DrawnAt(renderer, middle * 0.4f, 2));
        Assert.Null(DrawnAt(renderer, middle * 0.6f, 2));
    }

    [Fact]
    public void FixedDistancesReplaceScreenSizesWhateverTheScale()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        scene.Add(Visual() with { LodDistances = new[] { 10f, 40f } }).Scale = new(3f);
        scene.Add(Visual() with { LodDistances = new[] { 10f, 40f } });
        scene.Add(Visual());
        scene.Initialize(renderer);

        Assert.Equal(2, scene.BatchCount);
        for (var i = 0; i < 2; i++)
        {
            var distances = renderer.Batches.Take(3).Select(batch => batch.Instances[i].DrawDistance).ToArray();
            Assert.Equal([10f, 40f, float.PositiveInfinity], distances.Select(static distance => distance.Maximum));
        }
        Assert.Equal(SwitchDistance(0.25f), renderer.Batches[3].Instances[0].DrawDistance.Maximum, 1e-3f);
    }

    [Fact]
    public void InvalidFixedDistancesAreRefused()
    {
        foreach (var distances in new float[][] { [10f], [10f, 10f], [0f, 5f], [10f, float.PositiveInfinity] })
            Assert.Throws<ArgumentException>(() => Visual() with { LodDistances = distances });
        Assert.Throws<ArgumentException>(static () => new MeshVisual(Full) { LodDistances = new[] { 1f } });
        Assert.True((Visual() with { LodDistances = new[] { 1f, 2f }, Lods = Lods }).LodDistances.IsEmpty);
    }

    [Fact]
    public void ShadowsAreChosenPerEntityAndCopiedToPools()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var visual = Visual() with { CastsShadow = false };
        scene.Add(Visual());
        var pool = new EntityPool(scene, scene.Add(visual), 2);
        scene.Initialize(renderer);

        Assert.Equal(1, scene.BatchCount);
        Assert.Equal(3, renderer.Batches.Count);
        Assert.All(renderer.Batches, static batch =>
            Assert.Equal([true, .. Enumerable.Repeat(false, batch.Instances.Count - 1)], batch.Instances.Select(static pose => pose.CastsShadow)));
    }

    [Fact]
    public void DrawDistanceWorksWithoutLevelsAndInPools()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var visual = new MeshVisual(Full) { MaxDrawDistance = 20f };
        scene.Add(visual);
        var pool = new EntityPool(scene, scene.Add(visual), 2);
        scene.Initialize(renderer);

        var batch = Assert.Single(renderer.Batches);
        Assert.All(batch.Instances, static pose => Assert.Equal(new MeshDistanceRange(0f, 20f), pose.DrawDistance));
    }

    [Fact]
    public void ModelsWithoutLevelsAreSubmittedAsBefore()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var entity = scene.Add(new StaticModelAsset(Full, [], []).ToVisual(), new(1f, 2f, 3f));
        scene.Add(new MeshVisual(Full));
        scene.Initialize(renderer);

        var batch = Assert.Single(renderer.Batches);
        Assert.Equal(new ViewportMeshInstance(new(1f, 2f, 3f), Quaternion.Identity, Vector3.One), batch.Instances[0]);
        entity.Position = Vector3.Zero;
        scene.Draw(renderer);
        Assert.Equal(new ViewportMeshInstance(Vector3.Zero, Quaternion.Identity, Vector3.One), Assert.Single(renderer.Updates).Instance);
    }

    [Fact]
    public void CookedModelsBringTheirLevels()
    {
        var model = new StaticModelAsset(Full, [], []);
        Assert.Equal([Middle, Far], Meshes(model with { Lod1Mesh = Middle, Lod2Mesh = Far }));
        Assert.Equal([Middle], Meshes(model with { Lod1Mesh = Middle }));
        Assert.Equal([Far], Meshes(model with { Lod2Mesh = Far }));

        static IEnumerable<MeshData> Meshes(StaticModelAsset model) => model.ToVisual().Lods.ToArray().Select(static lod => lod.Mesh);
    }

    [Fact]
    public void EntitiesShareTheBatchOfOneVisualOnly()
    {
        var scene = new GameScene();
        var visual = Visual();
        scene.Add(visual);
        scene.Add(visual, new(1f, 0f, 0f));
        var root = scene.Add(new MeshVisual(Full));
        scene.Attach(root, visual);
        Assert.Equal(2, scene.BatchCount);
    }

    [Fact]
    public void MovingAndIdleEntitiesAllocateNothing()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var visual = Visual(200f);
        var moving = scene.Add(visual);
        scene.Add(visual, new(3f, 0f, 0f));
        scene.Initialize(renderer);
        for (int i = 1; i <= 64; i++)
            Step(i);
        renderer.Updates.EnsureCapacity(8192);
        renderer.Updates.Clear();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 1000; i++)
            Step(i);
        for (int i = 0; i < 1000; i++)
            scene.Draw(renderer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(3000, renderer.Updates.Count);

        void Step(int i)
        {
            moving.Position = new(i * 0.1f, 0f, 0f);
            scene.Draw(renderer);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void FailedUploadRemovesTheLevelsBeforeIt(int failing)
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer { FailingUpload = failing };
        scene.Add(Visual());
        Assert.Throws<InvalidOperationException>(() => scene.Initialize(renderer));
        Assert.Equal(Enumerable.Range(1, failing).Order(), renderer.Removed.Order());
    }

    [Fact]
    public void ReleaseRemovesTheSourceOfTheTexturesLast()
    {
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        scene.Add(Visual());
        scene.Initialize(renderer);
        Assert.Equal(1, scene.ReleaseRendererResources(renderer));
        Assert.Equal([3, 2, 1], renderer.Removed);
    }

    [Fact]
    public void InvalidLevelsAndDistancesAreRejected()
    {
        var visual = new MeshVisual(Full);
        Reject(new MeshLod(null!, 0.5f));
        Reject(new MeshLod(Middle, 0f));
        Reject(new MeshLod(Middle, 1.1f));
        Reject(new MeshLod(Middle, float.NaN));
        Reject(new(Middle, 0.2f), new(Far, 0.2f));
        Reject(new MeshLod(new MeshData("Two", Full.Vertices.ToArray(), Full.Indices.ToArray(), Full.Primitives.ToArray(),
            [MeshMaterial.PreviewDefault, MeshMaterial.PreviewDefault]), 0.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => visual with { MaxDrawDistance = -1f });
        Assert.Throws<ArgumentOutOfRangeException>(() => visual with { MaxDrawDistance = float.PositiveInfinity });

        void Reject(params MeshLod[] lods) => Assert.Throws<ArgumentException>(() => visual with { Lods = lods });
    }

    [Fact]
    public void LevelLimitsFollowTheZoomButTheDrawDistanceDoesNot()
    {
        var level = MeshDistanceRange.ForLevel(10f, 20f, offset: 3f, drawDistance: 60f);
        Assert.Equal(23f, level.Maximum);
        AssertRange(level, 1f, 13f, 23f);
        AssertRange(level, 2f, 23f, 43f);
        AssertRange(level, 0.5f, 8f, 13f);
        AssertRange(level, 4f, 43f, 60f);
        // Beyond the draw distance nothing is left of the level.
        for (float distance = 0f; distance < 200f; distance += 0.5f)
        {
            Assert.False(level.Contains(new(distance, 0f, 0f), Vector3.Zero, zoom: 8f));
            Assert.Equal(0f, level.EvaluateFadeFactor(new(distance, 0f, 0f), Vector3.Zero, 12f, zoom: 8f));
            Assert.False(level.CastsShadow(new(distance, 0f, 0f), Vector3.Zero, 12f, zoom: 8f));
        }
        AssertRange(new MeshDistanceRange(10f, 20f), 4f, 10f, 20f);
        Assert.NotEqual(MeshDistanceRange.ForLevel(10f, 20f), new MeshDistanceRange(10f, 20f));
        Assert.Throws<ArgumentOutOfRangeException>(() => MeshDistanceRange.ForLevel(10f, 20f, offset: -1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => MeshDistanceRange.ForLevel(10f, 20f, drawDistance: 0f));

        static void AssertRange(MeshDistanceRange range, float zoom, float minimum, float maximum)
        {
            Assert.False(range.Contains(new(minimum - 0.01f, 0f, 0f), Vector3.Zero, zoom));
            Assert.True(range.Contains(new(minimum, 0f, 0f), Vector3.Zero, zoom));
            Assert.True(range.Contains(new(maximum - 0.01f, 0f, 0f), Vector3.Zero, zoom));
            Assert.False(range.Contains(new(maximum, 0f, 0f), Vector3.Zero, zoom));
        }
    }

    [Theory]
    [InlineData(0f, 1f)]
    [InlineData(12f, 1f)]
    [InlineData(12f, 3f)]
    [InlineData(0.5f, 0.5f)]
    public void OneCompleteLevelCastsTheShadow(float fadeMeters, float zoom)
    {
        MeshDistanceRange[] levels =
        [
            MeshDistanceRange.ForLevel(0f, 12f, 1f, 50f),
            MeshDistanceRange.ForLevel(12f, 37.5f, 1f, 50f),
            MeshDistanceRange.ForLevel(37.5f, float.PositiveInfinity, 1f, 50f)
        ];
        for (float distance = 0f; distance < 60f; distance += 0.01f)
        {
            var eye = new Vector3(distance, 0f, 0f);
            var casters = levels.Where(level => level.CastsShadow(eye, Vector3.Zero, fadeMeters, zoom)).ToArray();
            if (distance >= 50f)
            {
                Assert.Empty(casters);
                continue;
            }
            var opacity = Assert.Single(casters).EvaluateFadeFactor(eye, Vector3.Zero, fadeMeters, zoom);
            // Only the end of the draw distance dissolves the caster.
            if (distance < 50f - 6.25f)
                Assert.Equal(1f, opacity, 3);
        }
    }

    [Fact]
    public void SwayAcrossALimitKeepsTheLevel()
    {
        var range = MeshDistanceRange.ForLevel(0f, 12f);
        var eye = VulkanViewportRenderer.FollowLevelEye(new(500f, 0f, 0f), new(11.9f, 0f, 0f));
        Assert.Equal(11.9f, eye.X);
        bool? previous = null;
        int switches = 0;
        for (int frame = 0; frame < 600; frame++)
        {
            var camera = new Vector3(12f + MathF.Sin(frame * 0.1f) * 0.04f, 0f, 0f);
            eye = VulkanViewportRenderer.FollowLevelEye(eye, camera);
            Assert.InRange(Vector3.Distance(eye, camera), 0f, 0.0501f);
            var contains = range.Contains(eye, Vector3.Zero);
            switches += previous is { } last && last != contains ? 1 : 0;
            previous = contains;
        }
        Assert.InRange(switches, 0, 1);
        for (float x = 11.9f; x < 12.2f; x += 0.01f)
            eye = VulkanViewportRenderer.FollowLevelEye(eye, new(x, 0f, 0f));
        Assert.False(range.Contains(eye, Vector3.Zero));
    }

    [Theory]
    [InlineData(2f, 12f)]
    [InlineData(30f, 4f)]
    [InlineData(200f, 12f)]
    public void AdjacentRangesNeverFadeAtTheSameTime(float limit, float fadeMeters)
    {
        var near = new MeshDistanceRange(0f, limit);
        var far = new MeshDistanceRange(limit, limit * 4f);
        Assert.Equal(limit, near.Maximum);
        Assert.Equal(float.PositiveInfinity, new MeshDistanceRange(limit).Maximum);
        bool nearFaded = false, farFaded = false;
        for (float distance = 0f; distance < limit * 2f; distance += limit / 500f)
        {
            var eye = new Vector3(distance, 0f, 0f);
            float nearOpacity = near.EvaluateFadeFactor(eye, Vector3.Zero, fadeMeters);
            float farOpacity = far.EvaluateFadeFactor(eye, Vector3.Zero, fadeMeters);
            // Both levels dissolve with one pattern, so partial opacities do not add up.
            Assert.Equal(1f, MathF.Max(nearOpacity, farOpacity), 4);
            nearFaded |= nearOpacity is > 0f and < 1f;
            farFaded |= farOpacity is > 0f and < 1f;
            if (distance < limit * 0.75f)
                Assert.Equal(0f, farOpacity, 4);
        }
        Assert.True(nearFaded && farFaded);
        Assert.Equal(0f, far.EvaluateFadeFactor(new(limit * 4f, 0f, 0f), Vector3.Zero, fadeMeters));
    }
}
