using Smoke.Assets;
using Smoke.Assets.World;
using Smoke.Hosting;
using Smoke.Physics;
using System.Numerics;
using Xunit;
using static Smoke.Platform.Tests.GlbWorld.AuthoredWorldFixture;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>Headless proofs for loading a cooked world into a scene and physics world.</summary>
public sealed class AuthoredWorldTests
{
    private static readonly Vector3 LedgeCenter = new(5f, 0.5f, 0f);
    private static readonly Vector3 GhostCenter = new(-6f, 0.5f, -6f);
    private static readonly Vector3 CrateA = new(-4f, 0.5f, 4f);
    private static readonly Vector3 CrateB = new(-4f, 0.5f, 6f);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PhysicsWorld CreatePhysics() => new(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);

    /// <summary>Height of the first surface below (x, 5, z), or null when nothing is there.</summary>
    private static float? SurfaceHeight(PhysicsWorld physics, float x, float z) =>
        physics.Raycast(new Vector3(x, 5f, z), -Vector3.UnitY, 10f, out var hit) ? hit.Position.Y : null;

    [Fact]
    public async Task GetObject_FindsSpawnAndNamesMissingIds()
    {
        using var fixture = await CookYardAsync();
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);

        Assert.Equal(new Vector3(1f, 0f, 2f), (Vector3)world.GetObject(IdSpawn).WorldPosition);
        Assert.False(world.TryGetObject("nope", out _));
        Assert.Contains("nope", Assert.Throws<KeyNotFoundException>(() => world.GetObject("nope")).Message);
        Assert.False(world.TryGetEntity(IdLedge, out _));

        world.Populate(new GameScene());

        Assert.True(world.TryGetEntity(IdLedge, out _));
        Assert.False(world.TryGetEntity(IdSpawn, out _));
    }

    [Fact]
    public async Task Populate_BakesWorldTransformsVisibilityAndSharesMeshes()
    {
        using var fixture = await CookYardAsync();
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);
        var scene = new GameScene();

        world.Populate(scene);

        Assert.Equal(5, scene.EntityCount);
        Assert.True(world.TryGetEntity(IdLedge, out var ledge));
        Assert.Equal(LedgeCenter, ledge.Position);
        Assert.Equal(6f, ledge.Scale.X, 4);
        Assert.Equal(1f, MathF.Abs(Vector3.Transform(Vector3.UnitX, ledge.Orientation).Z), 4);
        Assert.True(world.TryGetEntity(IdGhost, out var ghost));
        Assert.False(ghost.Visible);
        Assert.True(ledge.Visible);

        var renderer = new InstanceRecorder();
        scene.Initialize(renderer);

        // Floor, unit block and crate: textured instances share a batch too.
        Assert.Equal(3, scene.BatchCount);
        Assert.False(renderer.At(GhostCenter).Visible);
        Assert.True(renderer.At(LedgeCenter).Visible);
        Assert.Equal(1f, MathF.Abs(Vector3.Transform(Vector3.UnitX, renderer.At(LedgeCenter).Orientation).Z), 4);
        Assert.Same(renderer.MeshAt(CrateA), renderer.MeshAt(CrateB));
    }

    [Fact]
    public async Task Populate_AddsCollidersWithBakedRotationAndScale()
    {
        using var fixture = await CookYardAsync();
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);
        using var physics = CreatePhysics();

        world.Populate(new GameScene(), physics);

        // The long axis is Z: an unrotated 6 x 1 box would give the opposite result for both probes.
        Assert.Equal(1f, SurfaceHeight(physics, 5f, 2.5f)!.Value, 3);
        Assert.Equal(0f, SurfaceHeight(physics, 7.5f, 0f)!.Value, 3);
        // The crates have no collider.
        Assert.Equal(0f, SurfaceHeight(physics, CrateA.X, CrateA.Z)!.Value, 3);
        // Hidden objects stay solid.
        Assert.Equal(1f, SurfaceHeight(physics, GhostCenter.X, GhostCenter.Z)!.Value, 3);

        using var character = new CharacterController(physics, new CharacterControllerSettings(), new Vector3(5f, 1.3f, 2.5f));
        const float dt = 1f / 60f;
        for (var i = 0; i < 90; i++)
        {
            character.Step(new CharacterInput(Vector2.Zero), dt);
            physics.Step(dt);
        }
        Assert.True(character.State.IsGrounded);
        Assert.InRange(character.State.Position.Y, 0.95f, 1.05f);
    }

    [Fact]
    public async Task Populate_PredicateExcludesCollidersButKeepsVisuals()
    {
        using var fixture = await CookYardAsync();
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);
        var scene = new GameScene();
        using var physics = CreatePhysics();

        world.Populate(scene, physics, data => data.SemanticId != IdLedge);

        Assert.Equal(0f, SurfaceHeight(physics, 5f, 2.5f)!.Value, 3);
        Assert.Equal(1f, SurfaceHeight(physics, GhostCenter.X, GhostCenter.Z)!.Value, 3);
        Assert.True(world.TryGetEntity(IdLedge, out var ledge));
        Assert.True(ledge.Visible);
    }

    [Fact]
    public async Task Populate_LimitsTheDrawDistancePerObject()
    {
        using var fixture = await CookYardAsync();
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);
        var scene = new GameScene();
        Assert.Throws<ArgumentOutOfRangeException>(() => world.Populate(scene, maxDrawDistance: static _ => float.NaN));
        Assert.Equal(0, scene.EntityCount);

        world.Populate(scene, maxDrawDistance: static data => data.SemanticId == IdCrateA ? 30f : 0f);
        var renderer = new InstanceRecorder();
        scene.Initialize(renderer);

        Assert.Equal(3, scene.BatchCount);
        Assert.Equal(30f, renderer.At(CrateA).DrawDistance.Maximum);
        Assert.Equal(default, renderer.At(CrateB).DrawDistance);
    }

    [Fact]
    public async Task Populate_ReadsShadowsPerObject()
    {
        using var fixture = await CookYardAsync(crateExtras: [ImportedExtraProperty.FromBoolean("castsShadow", false)]);
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);
        var scene = new GameScene();
        world.Populate(scene);
        var renderer = new InstanceRecorder();
        scene.Initialize(renderer);

        Assert.Equal(3, scene.BatchCount);
        Assert.False(renderer.At(CrateA).CastsShadow);
        Assert.True(renderer.At(CrateB).CastsShadow);
    }

    [Theory]
    [InlineData("castsShadow", 1d)]
    [InlineData("lodDistance1", 0d)]
    [InlineData("lodDistance1", -3d)]
    public async Task LoadAsync_RejectsInvalidDrawProperties(string key, double value)
    {
        using var fixture = await CookYardAsync(crateExtras: [ImportedExtraProperty.FromNumber(key, value)]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AuthoredWorld.LoadAsync(fixture.IndexPath, Token));

        Assert.Contains(IdCrateA, error.Message);
        Assert.Contains(key, error.Message);
    }

    [Fact]
    public async Task Populate_ReadsLevelDistancesPerObject()
    {
        using var fixture = await CookLevelsAsync(ImportedExtraProperty.FromNumber("lodDistance1", 12d), ImportedExtraProperty.FromNumber("lodDistance2", 50d));
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);
        var scene = new GameScene();
        world.Populate(scene);
        var renderer = new InstanceRecorder();
        scene.Initialize(renderer);

        Assert.Equal(3, renderer.Instances.Count);
        // The bounds of the mesh can move the limits by a rounding error.
        Assert.Equal(12f, renderer.Instances[0].Instance.DrawDistance.Maximum, 0.01f);
        Assert.Equal(50f, renderer.Instances[1].Instance.DrawDistance.Maximum, 0.01f);
    }

    [Fact]
    public async Task LoadAsync_RejectsALevelWithoutItsDistance()
    {
        using var fixture = await CookLevelsAsync(ImportedExtraProperty.FromNumber("lodDistance1", 12d));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AuthoredWorld.LoadAsync(fixture.IndexPath, Token));

        Assert.Contains("lodDistance2", error.Message);
    }

    [Fact]
    public async Task LoadAsync_IgnoresDistancesOfLevelsTheModelLacks()
    {
        using var fixture = await CookYardAsync(crateExtras: [ImportedExtraProperty.FromNumber("lodDistance1", 20d)]);
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);
        var scene = new GameScene();
        world.Populate(scene);
        var renderer = new InstanceRecorder();
        scene.Initialize(renderer);

        Assert.Equal(default, renderer.At(CrateA).DrawDistance);
    }

    [Fact]
    public async Task Populate_RejectedCallsLeaveSceneAndPhysicsUntouched()
    {
        using var fixture = await CookYardAsync();
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);
        var scene = new GameScene();
        using var physics = CreatePhysics();

        var calls = 0;
        Assert.Throws<NotSupportedException>(() => world.Populate(scene, physics,
            _ => ++calls < 3 ? true : throw new NotSupportedException()));
        Assert.Equal(3, calls);
        AssertUntouched();

        Assert.Throws<ArgumentNullException>(() => world.Populate(null!, physics));

        AssertUntouched();

        var disposed = CreatePhysics();
        disposed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => world.Populate(scene, disposed));
        Assert.Throws<ObjectDisposedException>(() => world.Populate(scene, disposed, _ => false));
        AssertUntouched();

        // A rejected call does not use up the single Populate.
        world.Populate(scene, physics);
        Assert.Equal(5, scene.EntityCount);

        void AssertUntouched()
        {
            Assert.Equal(0, scene.EntityCount);
            Assert.Null(SurfaceHeight(physics, 5f, 2.5f));
            Assert.Null(SurfaceHeight(physics, 0f, 0f));
            Assert.False(world.TryGetEntity(IdLedge, out _));
        }
    }

    [Fact]
    public async Task Remove_TakesTheVisualAndTheCollider()
    {
        using var fixture = await CookYardAsync();
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);
        var scene = new GameScene();
        using var physics = CreatePhysics();
        Assert.False(world.Remove(IdLedge));
        world.Populate(scene, physics);

        Assert.True(world.Remove(IdLedge));

        Assert.Equal(0f, SurfaceHeight(physics, 5f, 2.5f)!.Value, 3);
        Assert.Equal(4, scene.EntityCount);
        Assert.False(world.TryGetEntity(IdLedge, out _));
        Assert.False(world.Remove(IdLedge));
        // An object without anything in the scene, and one that the cook never saw.
        Assert.False(world.Remove(IdSpawn));
        Assert.False(world.Remove("nope"));
        Assert.Equal(1f, SurfaceHeight(physics, GhostCenter.X, GhostCenter.Z)!.Value, 3);
    }

    [Fact]
    public async Task Unpopulate_EmptiesSceneAndPhysicsSoTheWorldCanReturn()
    {
        using var fixture = await CookYardAsync();
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);
        var scene = new GameScene();
        using var physics = CreatePhysics();
        world.Unpopulate();

        for (var visit = 0; visit < 2; visit++)
        {
            world.Populate(scene, physics);
            Assert.Equal(5, scene.EntityCount);
            Assert.Equal(1f, SurfaceHeight(physics, 5f, 2.5f)!.Value, 3);
            // The game can also take an entity out by itself.
            Assert.True(world.TryGetEntity(IdCrateA, out var crate));
            scene.Remove(crate);
            Assert.False(world.TryGetEntity(IdCrateA, out _));

            world.Unpopulate();

            Assert.Equal(0, scene.EntityCount);
            Assert.Null(SurfaceHeight(physics, 5f, 2.5f));
            Assert.Null(SurfaceHeight(physics, 0f, 0f));
        }
    }

    [Fact]
    public async Task Populate_SecondCallThrows()
    {
        using var fixture = await CookYardAsync();
        var world = await AuthoredWorld.LoadAsync(fixture.IndexPath, Token);
        world.Populate(new GameScene());
        var other = new GameScene();

        Assert.Throws<InvalidOperationException>(() => world.Populate(other));
        Assert.Equal(0, other.EntityCount);
    }

    [Fact]
    public async Task LoadAsync_RejectsSemanticIdSharedByTwoRegions()
    {
        using var fixture = await CookDuplicateIdAsync("shared.door");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AuthoredWorld.LoadAsync(fixture.IndexPath, Token));

        Assert.Contains("shared.door", error.Message);
        Assert.Contains("east", error.Message);
        Assert.Contains("west", error.Message);
    }

    [Fact]
    public async Task LoadAsync_RejectsNonBooleanVisible()
    {
        using var fixture = await CookYardAsync(crateExtras: [ImportedExtraProperty.FromString("visible", "false")]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AuthoredWorld.LoadAsync(fixture.IndexPath, Token));

        Assert.Contains(IdCrateA, error.Message);
    }

    [Fact]
    public async Task LoadAsync_RejectsReflectedScale()
    {
        using var fixture = await CookYardAsync(crateScale: new Vector3(-1f, 1f, 1f));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AuthoredWorld.LoadAsync(fixture.IndexPath, Token));

        Assert.Contains(IdCrateA, error.Message);
        Assert.Contains("scale", error.Message);
    }

    [Fact]
    public async Task LoadAsync_RejectsAssetMissingFromIndexAndRegionIdMismatch()
    {
        using var fixture = await CookYardAsync();
        var index = CookedWorldIndex.Load(fixture.IndexPath);

        await (index with { SharedAssets = [] }).SaveAsync(fixture.IndexPath, Token);
        var missing = await Assert.ThrowsAsync<InvalidDataException>(() => AuthoredWorld.LoadAsync(fixture.IndexPath, Token));
        Assert.Contains("missing from the index", missing.Message);

        await (index with { Regions = [index.Regions[0] with { RegionId = "elsewhere" }] }).SaveAsync(fixture.IndexPath, Token);
        var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() => AuthoredWorld.LoadAsync(fixture.IndexPath, Token));
        Assert.Contains("elsewhere", mismatch.Message);
        Assert.Contains("smregion", mismatch.Message);
    }

    [Fact]
    public async Task LoadAsync_NamesMissingAndCorruptFiles()
    {
        using var fixture = await CookYardAsync();
        var index = CookedWorldIndex.Load(fixture.IndexPath);
        var asset = index.SharedAssets[0].AssetRelativePath;
        var assetPath = index.ResolveSafePath(fixture.CookedDirectory, asset);

        File.WriteAllText(assetPath, "not a zip");
        var corrupt = await Assert.ThrowsAsync<InvalidDataException>(() => AuthoredWorld.LoadAsync(fixture.IndexPath, Token));
        Assert.Contains(assetPath, corrupt.Message);

        File.Delete(assetPath);
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() => AuthoredWorld.LoadAsync(fixture.IndexPath, Token));
        Assert.Contains(assetPath, missing.Message);

        var noIndex = Path.Combine(fixture.CookedDirectory, "absent.smworld.json");
        var absent = await Assert.ThrowsAsync<FileNotFoundException>(() => AuthoredWorld.LoadAsync(noIndex, Token));
        Assert.Contains(noIndex, absent.Message);
    }

    [Fact]
    public async Task LoadAsync_HonorsCancellation()
    {
        using var fixture = await CookYardAsync();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => AuthoredWorld.LoadAsync(fixture.IndexPath, cancelled.Token));
    }
}
