using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class NavMeshStreamingTests
{
    private static readonly Vector3 HalfExtents = new(2f, 4f, 2f);
    private static readonly NavMeshBuildSettings Settings = NavMeshBuildSettings.HumanoidDefault;

    // Tile edge is 12.5 m, so a 25 m chunk is exactly two tiles per side.
    private const float ChunkSize = 25f;
    private static readonly Vector2 Origin = new(100f, 200f);

    private static NavMeshTileSet BakeChunk(int chunkX, int chunkZ, Action<NavMeshGeometryBuilder, Vector2>? extra = null)
    {
        var min = Origin + new Vector2(chunkX * ChunkSize, chunkZ * ChunkSize);
        var geometry = new NavMeshGeometryBuilder();
        // Floor reaches 2 m past the chunk so the tile border erodes against real ground, not the geometry edge.
        geometry.AddBox(new Vector3(min.X + ChunkSize / 2f, -0.5f, min.Y + ChunkSize / 2f), new Vector3(ChunkSize + 4f, 1f, ChunkSize + 4f), Quaternion.Identity);
        extra?.Invoke(geometry, min);
        return NavMeshWorld.BakeTiles(geometry, Settings, Origin, min, new Vector2(ChunkSize, ChunkSize));
    }

    private static NavMeshWorld CreateWorld() => NavMeshWorld.CreateStreaming(Origin, Settings, maxResidentTiles: 64);

    [Fact]
    public void ChunkTilesStreamInAndOutAndRouteAcrossTheSeam()
    {
        var west = BakeChunk(0, 0);
        var east = BakeChunk(1, 0);
        Assert.True(west.TileCount >= 4, $"Chunk should bake at least its 2x2 tiles, got {west.TileCount}.");

        var world = CreateWorld();
        var query = world.CreateQuery();
        var start = new Vector3(Origin.X + 5f, 0f, Origin.Y + 12f);
        var goal = new Vector3(Origin.X + ChunkSize + 15f, 0f, Origin.Y + 12f);
        Span<Vector3> path = stackalloc Vector3[16];

        Assert.Equal(0, query.FindPath(start, goal, path, HalfExtents));

        var westHandle = world.AddTiles(west);
        var eastHandle = world.AddTiles(east);
        Assert.Equal(west.TileCount + east.TileCount, world.PendingTileBuilds);
        var version = world.StructureVersion;
        while (world.PumpTileBuilds(3) > 0) { }
        Assert.NotEqual(version, world.StructureVersion);
        Assert.Equal(west.TileCount + east.TileCount, world.BuiltTileCount);

        var count = query.FindPath(start, goal, path, HalfExtents, out var partial);
        Assert.True(count >= 2 && !partial, "Path must cross the chunk seam when both chunks are resident.");
        Assert.InRange(path[count - 1].X, goal.X - 1f, goal.X + 1f);

        world.RemoveTiles(eastHandle);
        Assert.Equal(west.TileCount, world.BuiltTileCount);
        var afterUnload = query.FindPath(start, goal, path, HalfExtents, out var partialAfter);
        Assert.True(afterUnload == 0 || partialAfter, "With the east chunk unloaded the goal is unreachable.");

        var reloaded = world.AddTiles(east);
        while (world.PumpTileBuilds(8) > 0) { }
        Assert.True(query.FindPath(start, goal, path, HalfExtents, out var partialBack) >= 2 && !partialBack,
            "Reloading the chunk restores the route.");

        world.RemoveTiles(westHandle);
        world.RemoveTiles(reloaded);
        Assert.Equal(0, world.BuiltTileCount);
    }

    [Fact]
    public void UnloadingBeforeTilesFinishBuildingLeavesNoStaleBuilds()
    {
        var world = CreateWorld();
        var handle = world.AddTiles(BakeChunk(0, 0));
        _ = world.PumpTileBuilds(1);
        world.RemoveTiles(handle);
        Assert.Equal(0, world.PumpTileBuilds(64));
        Assert.Equal(0, world.BuiltTileCount);
    }

    [Fact]
    public void TileSetBlobRoundTripsAndRejectsGarbage()
    {
        var baked = BakeChunk(0, 0, (geometry, min) =>
            geometry.AddOffMeshLink(new Vector3(min.X + 5f, 0f, min.Y + 5f), new Vector3(min.X + 8f, 0f, min.Y + 5f), 0.4f));
        Assert.Equal(1, baked.LinkCount);

        var blob = baked.ToArray();
        var restored = NavMeshTileSet.Read(blob);
        Assert.Equal(baked.TileCount, restored.TileCount);
        Assert.Equal(baked.LinkCount, restored.LinkCount);
        Assert.Equal(blob, restored.ToArray());

        Assert.Throws<InvalidDataException>(() => NavMeshTileSet.Read(blob.AsSpan(0, blob.Length - 3)));
        Assert.Throws<InvalidDataException>(() => NavMeshTileSet.Read(new byte[32]));
    }

    [Fact]
    public void CompressedTileSetRoundTripsAndReducesPayloadSize()
    {
        var baked = BakeChunk(0, 0, (geometry, min) =>
        {
            geometry.AddBox(new Vector3(min.X + 8f, 1.0f, min.Y + 8f), new Vector3(3f, 2f, 3f), Quaternion.Identity);
            geometry.AddOffMeshLink(new Vector3(min.X + 5f, 0f, min.Y + 5f), new Vector3(min.X + 8f, 0f, min.Y + 5f), 0.4f);
        });

        var raw = baked.ToArray();
        var compressed = baked.ToCompressedArray();
        Assert.True(compressed.Length <= raw.Length);

        var restored = NavMeshTileSet.Read(compressed);
        Assert.Equal(baked.TileCount, restored.TileCount);
        Assert.Equal(baked.LinkCount, restored.LinkCount);
        Assert.Equal(raw, restored.ToArray());
    }

    [Fact]
    public void BakedLinkBridgesAWallOnceItsChunkLoads()
    {
        var baked = BakeChunk(0, 0, (geometry, min) =>
        {
            geometry.AddBox(new Vector3(min.X + 12.5f, 1.4f, min.Y + 12.5f), new Vector3(30f, 2.8f, 0.6f), Quaternion.Identity);
            geometry.AddOffMeshLink(new Vector3(min.X + 12.5f, 0f, min.Y + 11.6f), new Vector3(min.X + 12.5f, 0f, min.Y + 13.4f), 0.5f);
        });

        var world = CreateWorld();
        _ = world.AddTiles(baked);
        while (world.PumpTileBuilds(8) > 0) { }

        var query = world.CreateQuery();
        var start = new Vector3(Origin.X + 12.5f, 0f, Origin.Y + 6f);
        var goal = new Vector3(Origin.X + 12.5f, 0f, Origin.Y + 19f);
        Assert.True(query.TryFindNextStep(start, goal, HalfExtents, out _));
        Span<Vector3> path = stackalloc Vector3[16];
        Assert.True(query.FindPath(start, goal, path, HalfExtents, out var partial) >= 2 && !partial,
            "The baked link must bridge the wall after streaming in.");
    }

    [Fact]
    public void MisalignedRegionIsRejected()
    {
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new Vector3(0f, -0.5f, 0f), new Vector3(10f, 1f, 10f), Quaternion.Identity);
        Assert.Throws<ArgumentException>(() =>
            NavMeshWorld.BakeTiles(geometry, Settings, Origin, Origin + new Vector2(3f, 0f), new Vector2(ChunkSize, ChunkSize)));
    }

    [Fact]
    public void UnloadingTilesTouchedByObstacleAndRemovingObstacleDoesNotThrowInvalidTileSalt()
    {
        var baked = BakeChunk(0, 0);
        var world = CreateWorld();
        var handle = world.AddTiles(baked);
        while (world.PumpTileBuilds(8) > 0) { }

        var center = new Vector3(Origin.X + 12.5f, 1.0f, Origin.Y + 12.5f);
        var halfExtents = new Vector3(2f, 1.5f, 2f);
        var obstacleId = world.AddBoxObstacle(center, halfExtents);
        Assert.True(world.UpdateDynamicObstacles(maxUpdates: 32));

        world.RemoveTiles(handle);

        var reloadedHandle = world.AddTiles(baked);
        while (world.PumpTileBuilds(8) > 0) { }

        world.RemoveObstacle(obstacleId);
        var reappliedId = world.AddBoxObstacle(center, halfExtents);
        Assert.True(world.UpdateDynamicObstacles(maxUpdates: 32));

        world.RemoveObstacle(reappliedId);
        Assert.True(world.UpdateDynamicObstacles(maxUpdates: 32));

        world.RemoveTiles(reloadedHandle);
    }

    [Fact]
    public void UnloadingTilesWhileObstacleUpdateIsPendingDoesNotThrowInvalidTileSalt()
    {
        var baked = BakeChunk(0, 0);
        var world = CreateWorld();
        var handle = world.AddTiles(baked);
        while (world.PumpTileBuilds(8) > 0) { }

        var obstacleId = world.AddBoxObstacle(
            new Vector3(Origin.X + 12.5f, 1.0f, Origin.Y + 12.5f),
            new Vector3(3f, 1.5f, 3f));
        _ = world.UpdateDynamicObstacles(maxUpdates: 1);

        world.RemoveTiles(handle);

        Assert.True(world.UpdateDynamicObstacles(maxUpdates: 32));
        world.RemoveObstacle(obstacleId);
        Assert.True(world.UpdateDynamicObstacles(maxUpdates: 32));
    }

    [Fact]
    public void ReplacingChunkWithEqualOffMeshLinkCountRefreshesLinkCache()
    {
        var chunkA = BakeChunk(0, 0, (geometry, min) =>
        {
            geometry.AddBox(new Vector3(min.X + 12.5f, 1.4f, min.Y + 12.5f), new Vector3(30f, 2.8f, 0.6f), Quaternion.Identity);
            geometry.AddOffMeshLink(new Vector3(min.X + 8f, 0f, min.Y + 11.6f), new Vector3(min.X + 8f, 0f, min.Y + 13.4f), 0.5f);
        });
        var chunkB = BakeChunk(0, 0, (geometry, min) =>
        {
            geometry.AddBox(new Vector3(min.X + 12.5f, 1.4f, min.Y + 12.5f), new Vector3(30f, 2.8f, 0.6f), Quaternion.Identity);
            geometry.AddOffMeshLink(new Vector3(min.X + 18f, 0f, min.Y + 11.6f), new Vector3(min.X + 18f, 0f, min.Y + 13.4f), 0.5f);
        });
        Assert.Equal(1, chunkA.LinkCount);
        Assert.Equal(1, chunkB.LinkCount);

        var world = CreateWorld();
        var handleA = world.AddTiles(chunkA);
        while (world.PumpTileBuilds(8) > 0) { }
        world.RemoveTiles(handleA);

        _ = world.AddTiles(chunkB);
        while (world.PumpTileBuilds(8) > 0) { }

        var query = world.CreateQuery();
        Span<Vector3> path = stackalloc Vector3[16];
        var start = new Vector3(Origin.X + 18f, 0f, Origin.Y + 6f);
        var goal = new Vector3(Origin.X + 18f, 0f, Origin.Y + 19f);
        var count = query.FindPath(start, goal, path, HalfExtents, out var partial);
        Assert.True(count >= 2 && !partial, "Chunk B's off-mesh link must be used instead of Chunk A's stale cached link.");
        Assert.Contains(path[..count].ToArray(), wp => wp.X > Origin.X + 15f && MathF.Abs(wp.Z - (Origin.Y + 12.5f)) < 2f);
    }
}
