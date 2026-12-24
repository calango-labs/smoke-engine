using System.Numerics;

namespace Smoke.Physics;

/// <summary>Sample window within a 16-bit heightmap covering one 250 m × 250 m chunk.</summary>
public readonly record struct HeightmapChunkSlice(
    int StartX,
    int StartZ,
    int SampleCountX,
    int SampleCountZ,
    Vector3 OriginWorld);

/// <summary>
/// Shared 16-bit heightmap terrain descriptor (Gaea-compatible) covering the 4 km × 4 km open world
/// (16 × 16 chunks of 250 m × 250 m) for both Vulkan rendering and BepuPhysics v2 chunk terrain meshes.
/// </summary>
public readonly struct WorldHeightmapDescriptor
{
    public const int DefaultPlayableGridSize = 16;
    public const float DefaultChunkSizeMeters = 250f;
    public const float DefaultHeightmapExtentMeters = 4096f;
    public const int DefaultSampleResolution = 4097;

    public WorldHeightmapDescriptor(
        int sampleWidth,
        int sampleHeight,
        float worldWidthMeters,
        float worldDepthMeters,
        float minHeightMeters,
        float maxHeightMeters,
        int chunkGridX = DefaultPlayableGridSize,
        int chunkGridZ = DefaultPlayableGridSize,
        float chunkSizeMeters = DefaultChunkSizeMeters)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleWidth, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleHeight, 2);
        if (!float.IsFinite(worldWidthMeters) || worldWidthMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(worldWidthMeters));
        if (!float.IsFinite(worldDepthMeters) || worldDepthMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(worldDepthMeters));
        if (!float.IsFinite(minHeightMeters) || !float.IsFinite(maxHeightMeters) || maxHeightMeters < minHeightMeters)
            throw new ArgumentOutOfRangeException(nameof(maxHeightMeters));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkGridX);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkGridZ);
        if (!float.IsFinite(chunkSizeMeters) || chunkSizeMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(chunkSizeMeters));

        SampleWidth = sampleWidth;
        SampleHeight = sampleHeight;
        WorldWidthMeters = worldWidthMeters;
        WorldDepthMeters = worldDepthMeters;
        MinHeightMeters = minHeightMeters;
        MaxHeightMeters = maxHeightMeters;
        ChunkGridX = chunkGridX;
        ChunkGridZ = chunkGridZ;
        ChunkSizeMeters = chunkSizeMeters;
    }

    public int SampleWidth { get; }
    public int SampleHeight { get; }
    public float WorldWidthMeters { get; }
    public float WorldDepthMeters { get; }
    public float MinHeightMeters { get; }
    public float MaxHeightMeters { get; }
    public int ChunkGridX { get; }
    public int ChunkGridZ { get; }
    public float ChunkSizeMeters { get; }

    public int TotalSampleCount => SampleWidth * SampleHeight;
    public float HeightRangeMeters => MaxHeightMeters - MinHeightMeters;
    public float HorizontalScaleX => WorldWidthMeters / (SampleWidth - 1);
    public float HorizontalScaleZ => WorldDepthMeters / (SampleHeight - 1);
    public float PlayableWidthMeters => ChunkGridX * ChunkSizeMeters;
    public float PlayableDepthMeters => ChunkGridZ * ChunkSizeMeters;

    /// <summary>Creates a 4096 m × 4096 m Gaea-style 16-bit heightmap descriptor mapped over the 16 × 16 chunk world.</summary>
    public static WorldHeightmapDescriptor CreateFourKilometerGaea(
        int sampleResolution = DefaultSampleResolution,
        float minHeightMeters = 0f,
        float maxHeightMeters = 400f) =>
        new(
            sampleResolution,
            sampleResolution,
            DefaultHeightmapExtentMeters,
            DefaultHeightmapExtentMeters,
            minHeightMeters,
            maxHeightMeters,
            DefaultPlayableGridSize,
            DefaultPlayableGridSize,
            DefaultChunkSizeMeters);

    /// <summary>Creates a heightmap descriptor aligned exactly to the playable 4000 m × 4000 m chunk boundaries.</summary>
    public static WorldHeightmapDescriptor CreateExactChunkAligned(
        int sampleResolution = DefaultSampleResolution,
        float chunkSizeMeters = DefaultChunkSizeMeters,
        int gridSize = DefaultPlayableGridSize,
        float minHeightMeters = 0f,
        float maxHeightMeters = 400f)
    {
        var playableMeters = gridSize * chunkSizeMeters;
        return new(
            sampleResolution,
            sampleResolution,
            playableMeters,
            playableMeters,
            minHeightMeters,
            maxHeightMeters,
            gridSize,
            gridSize,
            chunkSizeMeters);
    }

    public int GetSampleIndex(int sampleX, int sampleZ) => sampleZ * SampleWidth + sampleX;

    public float DecodeHeightMeters(ushort raw16Bit) =>
        MinHeightMeters + (raw16Bit / 65535f) * HeightRangeMeters;

    public Vector3 GetSampleWorldPosition(int sampleX, int sampleZ, ushort raw16Bit) =>
        new(sampleX * HorizontalScaleX, DecodeHeightMeters(raw16Bit), sampleZ * HorizontalScaleZ);

    public float SampleHeightMeters(ReadOnlySpan<ushort> heightSamples, float worldX, float worldZ)
    {
        if (heightSamples.Length < TotalSampleCount)
            throw new ArgumentException($"Expected at least {TotalSampleCount} samples.", nameof(heightSamples));

        var gx = Math.Clamp(worldX / HorizontalScaleX, 0f, SampleWidth - 1);
        var gz = Math.Clamp(worldZ / HorizontalScaleZ, 0f, SampleHeight - 1);

        var x0 = (int)MathF.Floor(gx);
        var z0 = (int)MathF.Floor(gz);
        var x1 = Math.Min(x0 + 1, SampleWidth - 1);
        var z1 = Math.Min(z0 + 1, SampleHeight - 1);

        var tx = gx - x0;
        var tz = gz - z0;

        var h00 = DecodeHeightMeters(heightSamples[GetSampleIndex(x0, z0)]);
        var h10 = DecodeHeightMeters(heightSamples[GetSampleIndex(x1, z0)]);
        var h01 = DecodeHeightMeters(heightSamples[GetSampleIndex(x0, z1)]);
        var h11 = DecodeHeightMeters(heightSamples[GetSampleIndex(x1, z1)]);

        var hx0 = h00 + (h10 - h00) * tx;
        var hx1 = h01 + (h11 - h01) * tx;
        return hx0 + (hx1 - hx0) * tz;
    }

    public Vector3 SampleNormal(ReadOnlySpan<ushort> heightSamples, float worldX, float worldZ)
    {
        var dx = HorizontalScaleX;
        var dz = HorizontalScaleZ;
        var hL = SampleHeightMeters(heightSamples, worldX - dx, worldZ);
        var hR = SampleHeightMeters(heightSamples, worldX + dx, worldZ);
        var hD = SampleHeightMeters(heightSamples, worldX, worldZ - dz);
        var hU = SampleHeightMeters(heightSamples, worldX, worldZ + dz);
        return Vector3.Normalize(new Vector3(hL - hR, 2f * MathF.Min(dx, dz), hD - hU));
    }

    public HeightmapChunkSlice GetChunkSampleSlice(int chunkX, int chunkZ)
    {
        if ((uint)chunkX >= ChunkGridX)
            throw new ArgumentOutOfRangeException(nameof(chunkX));
        if ((uint)chunkZ >= ChunkGridZ)
            throw new ArgumentOutOfRangeException(nameof(chunkZ));

        var minWorldX = chunkX * ChunkSizeMeters;
        var maxWorldX = (chunkX + 1) * ChunkSizeMeters;
        var minWorldZ = chunkZ * ChunkSizeMeters;
        var maxWorldZ = (chunkZ + 1) * ChunkSizeMeters;

        var startX = Math.Clamp((int)MathF.Floor(minWorldX / HorizontalScaleX), 0, SampleWidth - 2);
        var endX = Math.Clamp((int)MathF.Ceiling(maxWorldX / HorizontalScaleX), startX + 1, SampleWidth - 1);
        var startZ = Math.Clamp((int)MathF.Floor(minWorldZ / HorizontalScaleZ), 0, SampleHeight - 2);
        var endZ = Math.Clamp((int)MathF.Ceiling(maxWorldZ / HorizontalScaleZ), startZ + 1, SampleHeight - 1);

        return new HeightmapChunkSlice(
            startX,
            startZ,
            endX - startX + 1,
            endZ - startZ + 1,
            new Vector3(startX * HorizontalScaleX, MinHeightMeters, startZ * HorizontalScaleZ));
    }

    public int GetChunkTriangleCount(int chunkX, int chunkZ, int sampleStep = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleStep);
        var slice = GetChunkSampleSlice(chunkX, chunkZ);
        var cellsX = (slice.SampleCountX - 1 + sampleStep - 1) / sampleStep;
        var cellsZ = (slice.SampleCountZ - 1 + sampleStep - 1) / sampleStep;
        return Math.Max(0, cellsX) * Math.Max(0, cellsZ) * 2;
    }
}
