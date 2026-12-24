using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Tile and depth-slice layout plus zero-allocation CPU culling for clustered local lights (up to 256 lights).
/// </summary>
public sealed class ClusteredLightGrid
{
    public const int MaxLights = 256;
    public const int TilesX = 16;
    public const int TilesY = 9;
    public const int SlicesZ = 24;
    public const int ClusterCount = TilesX * TilesY * SlicesZ;
    public const int MaxClusterLightIndices = 65536;
    private const int MaskWordsPerCluster = MaxLights / 64;

    private readonly ulong[] _masks = new ulong[ClusterCount * MaskWordsPerCluster];
    private readonly uint[] _cellOffsets = new uint[ClusterCount];
    private readonly uint[] _cellCounts = new uint[ClusterCount];
    private readonly uint[] _lightIndices = new uint[MaxClusterLightIndices];
    private readonly float[] _sliceDepths = new float[SlicesZ + 1];
    private readonly float[] _tileSlopesX = new float[TilesX + 1];
    private readonly float[] _tileSlopesY = new float[TilesY + 1];

    public int ActiveLightCount { get; private set; }
    public int TotalIndexEntries { get; private set; }
    public float LogSliceFactor { get; private set; } = 1f;

    public ReadOnlySpan<uint> CellOffsets => _cellOffsets;
    public ReadOnlySpan<uint> CellCounts => _cellCounts;
    public ReadOnlySpan<uint> LightIndices => _lightIndices.AsSpan(0, TotalIndexEntries);

    /// <summary>
    /// Assigns up to <see cref="MaxLights"/> local lights into the 16×9×24 logarithmic view-space cluster grid
    /// with zero managed heap allocations.
    /// </summary>
    public void Assign(
        ReadOnlySpan<LocalLight> lights,
        Vector3 modelCenter,
        float modelScale,
        in Matrix4x4 view,
        float nearPlane,
        float farPlane,
        float focalLength,
        float aspect)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(modelCenter);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(modelScale);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(nearPlane);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(farPlane);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(focalLength);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(aspect);

        var clampedFar = MathF.Max(farPlane, nearPlane + 1e-3f);
        var depthRatio = clampedFar / nearPlane;
        var logFactor = SlicesZ / MathF.Log(depthRatio);
        LogSliceFactor = logFactor;

        var lightCount = Math.Min(lights.Length, MaxLights);
        ActiveLightCount = lightCount;

        if (lightCount == 0)
        {
            Array.Clear(_cellOffsets);
            Array.Clear(_cellCounts);
            TotalIndexEntries = 0;
            return;
        }

        var activeWords = (lightCount + 63) >> 6;
        if (activeWords == MaskWordsPerCluster)
        {
            Array.Clear(_masks);
        }
        else
        {
            for (var cluster = 0; cluster < ClusterCount; cluster++)
            {
                var baseMask = cluster * MaskWordsPerCluster;
                for (var w = 0; w < activeWords; w++)
                    _masks[baseMask + w] = 0UL;
            }
        }

        var tanHalfFovY = 1f / focalLength;
        var tanHalfFovX = aspect * tanHalfFovY;
        var invLogFactor = 1f / logFactor;
        var invNearPlane = 1f / nearPlane;

        _sliceDepths[0] = 0f;
        for (var sz = 1; sz <= SlicesZ; sz++)
            _sliceDepths[sz] = nearPlane * MathF.Exp(sz * invLogFactor);

        const float invTilesX = 1f / TilesX;
        const float invTilesY = 1f / TilesY;
        for (var tx = 0; tx <= TilesX; tx++)
            _tileSlopesX[tx] = ((tx * invTilesX) * 2f - 1f) * tanHalfFovX;
        for (var ty = 0; ty <= TilesY; ty++)
            _tileSlopesY[ty] = -((ty * invTilesY) * 2f - 1f) * tanHalfFovY;

        for (var lightIdx = 0; lightIdx < lightCount; lightIdx++)
        {
            ref readonly var light = ref lights[lightIdx];
            var scenePos = (light.Position - modelCenter) * modelScale;
            var radius = light.Range * modelScale;
            if (radius <= 0f)
                continue;

            var viewPos = Vector3.Transform(scenePos, view);
            var depth = -viewPos.Z; // Camera looks along -Z in view space.

            if (depth + radius < 0f || depth - radius > clampedFar)
                continue;

            var zMinClamped = MathF.Max(nearPlane, depth - radius);
            var zMaxClamped = Math.Clamp(depth + radius, nearPlane, clampedFar);
            var szMin = depth - radius <= nearPlane
                ? 0
                : Math.Clamp((int)MathF.Floor(MathF.Log(zMinClamped * invNearPlane) * logFactor), 0, SlicesZ - 1);
            var szMax = Math.Clamp((int)MathF.Floor(MathF.Log(zMaxClamped * invNearPlane) * logFactor), 0, SlicesZ - 1);

            int txMin = 0, txMax = TilesX - 1;
            int tyMin = 0, tyMax = TilesY - 1;

            // Project conservative view-space bounds when sphere stays cleanly in front of the eye plane.
            var minSafeDepth = depth - radius;
            if (minSafeDepth > nearPlane * 0.5f)
            {
                var invMinDepthX = 1f / (minSafeDepth * tanHalfFovX);
                var invMaxDepthX = 1f / ((depth + radius) * tanHalfFovX);
                var minX = MathF.Min((viewPos.X - radius) * invMinDepthX, (viewPos.X - radius) * invMaxDepthX);
                var maxX = MathF.Max((viewPos.X + radius) * invMinDepthX, (viewPos.X + radius) * invMaxDepthX);

                // Vulkan clip space flips +Y down, so ndcY = -viewY / (depth * tanHalfFovY).
                var invMinDepthY = 1f / (minSafeDepth * tanHalfFovY);
                var invMaxDepthY = 1f / ((depth + radius) * tanHalfFovY);
                var minY = MathF.Min(-(viewPos.Y + radius) * invMinDepthY, -(viewPos.Y + radius) * invMaxDepthY);
                var maxY = MathF.Max(-(viewPos.Y - radius) * invMinDepthY, -(viewPos.Y - radius) * invMaxDepthY);

                if (maxX < -1f || minX > 1f || maxY < -1f || minY > 1f)
                    continue;

                txMin = Math.Clamp((int)MathF.Floor((minX * 0.5f + 0.5f) * TilesX), 0, TilesX - 1);
                txMax = Math.Clamp((int)MathF.Floor((maxX * 0.5f + 0.5f) * TilesX), 0, TilesX - 1);
                tyMin = Math.Clamp((int)MathF.Floor((minY * 0.5f + 0.5f) * TilesY), 0, TilesY - 1);
                tyMax = Math.Clamp((int)MathF.Floor((maxY * 0.5f + 0.5f) * TilesY), 0, TilesY - 1);
            }

            var wordOffset = lightIdx >> 6;
            var bit = 1UL << (lightIdx & 63);
            var radiusSq = radius * radius;

            for (var sz = szMin; sz <= szMax; sz++)
            {
                var z0 = _sliceDepths[sz];
                var z1 = _sliceDepths[sz + 1];
                var dz = depth < z0 ? z0 - depth : (depth > z1 ? depth - z1 : 0f);
                var dzSq = dz * dz;
                if (dzSq > radiusSq)
                    continue;

                var sliceOffset = sz * (TilesX * TilesY);
                for (var ty = tyMin; ty <= tyMax; ty++)
                {
                    var nyTop = _tileSlopesY[ty];
                    var nyBot = _tileSlopesY[ty + 1];
                    var minY = MathF.Min(nyBot * z0, nyBot * z1);
                    var maxY = MathF.Max(nyTop * z0, nyTop * z1);

                    // Reject entire row along Y before entering X loop.
                    var dy = viewPos.Y < minY ? minY - viewPos.Y : (viewPos.Y > maxY ? viewPos.Y - maxY : 0f);
                    var dyzSq = dy * dy + dzSq;
                    if (dyzSq > radiusSq)
                        continue;

                    var rowOffset = sliceOffset + ty * TilesX;
                    for (var tx = txMin; tx <= txMax; tx++)
                    {
                        var nxLeft = _tileSlopesX[tx];
                        var nxRight = _tileSlopesX[tx + 1];
                        var minX = MathF.Min(nxLeft * z0, nxLeft * z1);
                        var maxX = MathF.Max(nxRight * z0, nxRight * z1);

                        var dx = viewPos.X < minX ? minX - viewPos.X : (viewPos.X > maxX ? viewPos.X - maxX : 0f);
                        if (dx * dx + dyzSq > radiusSq)
                            continue;

                        var cluster = rowOffset + tx;
                        _masks[cluster * MaskWordsPerCluster + wordOffset] |= bit;
                    }
                }
            }
        }

        var cursor = 0;
        for (var cluster = 0; cluster < ClusterCount; cluster++)
        {
            var baseMask = cluster * MaskWordsPerCluster;
            _cellOffsets[cluster] = (uint)cursor;
            var startCursor = cursor;

            for (var w = 0; w < activeWords; w++)
            {
                var word = _masks[baseMask + w];
                var lightBase = (uint)(w << 6);
                while (word != 0UL && cursor < MaxClusterLightIndices)
                {
                    var bitIndex = System.Numerics.BitOperations.TrailingZeroCount(word);
                    _lightIndices[cursor++] = lightBase + (uint)bitIndex;
                    word &= word - 1UL;
                }
            }

            _cellCounts[cluster] = (uint)(cursor - startCursor);
        }

        TotalIndexEntries = cursor;
    }
}

/// <summary>
/// Atlas tile packing layout for shadow-casting local spot lights inside a 2048×2048 depth texture (4×4 512×512 tiles).
/// </summary>
public static class LocalShadowAtlasLayout
{
    public const int AtlasResolution = 2048;
    public const int TileResolution = 512;
    public const int TilesPerRow = AtlasResolution / TileResolution; // 4
    public const int MaxShadowLights = 8;

    public static void GetTilePixelRect(int slot, out int x, out int y, out int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, MaxShadowLights);
        var col = slot % TilesPerRow;
        var row = slot / TilesPerRow;
        x = col * TileResolution;
        y = row * TileResolution;
        size = TileResolution;
    }

    public static Vector4 GetTileUvRect(int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, MaxShadowLights);
        var col = slot % TilesPerRow;
        var row = slot / TilesPerRow;
        const float scale = 1f / TilesPerRow;
        return new Vector4(col * scale, row * scale, scale, scale);
    }
}
