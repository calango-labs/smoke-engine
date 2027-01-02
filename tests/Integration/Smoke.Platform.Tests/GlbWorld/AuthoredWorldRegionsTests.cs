using Smoke.Hosting;
using Smoke.Physics;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>Headless proofs for loading and dropping the regions of a cooked world one by one.</summary>
public sealed class AuthoredWorldRegionsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static bool HasGround(PhysicsWorld physics, float x) => physics.Raycast(new Vector3(x, 5f, 0f), -Vector3.UnitY, 10f, out _);

    [Fact]
    public async Task RegionsLoadAloneAndShareTheirModels()
    {
        using var fixture = await AuthoredWorldFixture.CookDuplicateIdAsync("shared.door");
        var regions = await AuthoredWorldRegions.OpenAsync(fixture.IndexPath, Token);
        Assert.Equal(["east", "west"], regions.Descriptors.Select(static region => region.RegionId).Order());
        Assert.Equal(29.5f, regions.Descriptors.Single(static region => region.RegionId == "east").BoundsMin.X, 3);

        var loaded = await Task.WhenAll(regions.LoadAsync("east", Token), regions.LoadAsync("west", Token));
        Assert.True(loaded[0].TryGetObject("east.block", out _));
        Assert.False(loaded[0].TryGetObject("west.block", out _));

        var scene = new GameScene();
        foreach (var world in loaded)
            world.Populate(scene);
        Assert.Equal((2, 1), (scene.EntityCount, scene.BatchCount));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => regions.LoadAsync("north", Token));
    }

    [Fact]
    public async Task ARegionReusesAModelThatOnlyTheSceneStillHolds()
    {
        using var fixture = await AuthoredWorldFixture.CookDuplicateIdAsync("shared.door");
        var regions = await AuthoredWorldRegions.OpenAsync(fixture.IndexPath, Token);
        var scene = new GameScene();
        await VisitAsync();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        (await regions.LoadAsync("west", Token)).Populate(scene);

        Assert.Equal((1, 1), (scene.EntityCount, scene.BatchCount));

        async Task VisitAsync()
        {
            var east = await regions.LoadAsync("east", Token);
            east.Populate(scene);
            east.Unpopulate();
        }
    }

    [Fact]
    public async Task AStreamerFillsAndEmptiesTheSceneByDistance()
    {
        using var fixture = await AuthoredWorldFixture.CookDuplicateIdAsync("shared.door");
        var regions = await AuthoredWorldRegions.OpenAsync(fixture.IndexPath, Token);
        var scene = new GameScene();
        using var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        await using var streamer = new WorldRegionStreamer<AuthoredWorld>(
            regions.Descriptors,
            (region, _, cancellationToken) => regions.LoadAsync(region.RegionId, cancellationToken),
            (_, world) => world.Populate(scene, physics),
            (_, world) => { world.Unpopulate(); scene.RemoveUnusedVisuals(); },
            static _ => { },
            new() { EnterRadiusMeters = 5f, ExitRadiusMeters = 8f, EnforceStrictThreadAffinity = false });

        foreach (var (x, near, far) in new[] { (0f, "west", "east"), (30f, "east", "west"), (0f, "west", "east") })
        {
            for (var i = 0; i < 1000 && !streamer.IsResident(near); i++)
            {
                streamer.Update(new Vector3(x, 0f, 0f));
                await Task.Delay(5, Token);
            }
            Assert.True(streamer.IsResident(near));
            Assert.False(streamer.IsResident(far));
            Assert.True(HasGround(physics, x));
            Assert.False(HasGround(physics, 30f - x));
            Assert.Equal((1, 1), (scene.EntityCount, scene.BatchCount));
        }
    }
}
