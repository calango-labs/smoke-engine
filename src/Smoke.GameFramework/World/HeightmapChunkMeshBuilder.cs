using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.World;

/// <summary>Vertex tint palette used by <see cref="HeightmapChunkMeshBuilder.BuildChunkMesh"/>.</summary>
public readonly record struct TerrainColorPalette(
    Vector3 LowGroundColor,
    Vector3 MidGroundColor,
    Vector3 RockColor,
    Vector3 RoadColor)
{
    public static TerrainColorPalette Default { get; } = new(
        LowGroundColor: new Vector3(0.13f, 0.17f, 0.08f),
        MidGroundColor: new Vector3(0.20f, 0.19f, 0.09f),
        RockColor: new Vector3(0.15f, 0.14f, 0.13f),
        RoadColor: new Vector3(0.25f, 0.13f, 0.07f));
}

/// <summary>
/// Deterministically builds 3D visual terrain chunk meshes matching <see cref="WorldHeightmapDescriptor"/>
/// and <see cref="PhysicsWorld.AddStaticHeightmapChunk"/> with seamless inter-chunk normals, UVs, and
/// configurable vertex colors or splat control UVs.
/// </summary>
public static class HeightmapChunkMeshBuilder
{
    public static MeshData BuildChunkMesh(
        in WorldHeightmapDescriptor descriptor,
        int chunkX,
        int chunkZ,
        ReadOnlySpan<ushort> heightSamples,
        int sampleStep = 1,
        Func<float, float, float>? dirtRoadMask = null,
        bool textured = false,
        TerrainColorPalette? palette = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleStep);
        if (heightSamples.Length < descriptor.TotalSampleCount)
            throw new ArgumentException($"Expected at least {descriptor.TotalSampleCount} height samples.", nameof(heightSamples));

        var colors = palette ?? TerrainColorPalette.Default;
        var slice = descriptor.GetChunkSampleSlice(chunkX, chunkZ);
        var maxSampleX = slice.StartX + slice.SampleCountX - 1;
        var maxSampleZ = slice.StartZ + slice.SampleCountZ - 1;
        var cellsX = (slice.SampleCountX - 1 + sampleStep - 1) / sampleStep;
        var cellsZ = (slice.SampleCountZ - 1 + sampleStep - 1) / sampleStep;

        if (cellsX <= 0 || cellsZ <= 0)
            throw new ArgumentException($"Chunk ({chunkX}, {chunkZ}) slice has no cells.", nameof(chunkX));

        var vertsX = cellsX + 1;
        var vertsZ = cellsZ + 1;
        var vertices = new MeshVertex[vertsX * vertsZ];
        var indices = new uint[cellsX * cellsZ * 6];
        var invHeightRange = descriptor.HeightRangeMeters > 1e-4f ? 1f / descriptor.HeightRangeMeters : 0f;

        for (var gz = 0; gz < vertsZ; gz++)
        {
            var sz = gz == cellsZ ? maxSampleZ : Math.Min(slice.StartZ + gz * sampleStep, maxSampleZ);
            var zD = Math.Max(0, sz - 1);
            var zU = Math.Min(descriptor.SampleHeight - 1, sz + 1);
            var dz = MathF.Max(1e-4f, (zU - zD) * descriptor.HorizontalScaleZ);

            for (var gx = 0; gx < vertsX; gx++)
            {
                var sx = gx == cellsX ? maxSampleX : Math.Min(slice.StartX + gx * sampleStep, maxSampleX);
                var xL = Math.Max(0, sx - 1);
                var xR = Math.Min(descriptor.SampleWidth - 1, sx + 1);
                var dx = MathF.Max(1e-4f, (xR - xL) * descriptor.HorizontalScaleX);

                var pos = descriptor.GetSampleWorldPosition(sx, sz, heightSamples[descriptor.GetSampleIndex(sx, sz)]);
                var hL = descriptor.DecodeHeightMeters(heightSamples[descriptor.GetSampleIndex(xL, sz)]);
                var hR = descriptor.DecodeHeightMeters(heightSamples[descriptor.GetSampleIndex(xR, sz)]);
                var hD = descriptor.DecodeHeightMeters(heightSamples[descriptor.GetSampleIndex(sx, zD)]);
                var hU = descriptor.DecodeHeightMeters(heightSamples[descriptor.GetSampleIndex(sx, zU)]);

                var normal = Vector3.Normalize(new Vector3((hL - hR) / dx, 1f, (hD - hU) / dz));
                var tangent = Vector3.Normalize(new Vector3(dx, hR - hL, 0f));

                var color = EvaluateTerrainColor(
                    pos,
                    normal,
                    (pos.Y - descriptor.MinHeightMeters) * invHeightRange,
                    in colors,
                    dirtRoadMask);
                if (textured)
                    color = Vector3.Clamp(color * 3.1f + new Vector3(0.18f, 0.17f, 0.14f), new Vector3(0.35f), Vector3.One);

                var uvScale = textured ? 1f / 8f : 1f / 16f;
                vertices[gz * vertsX + gx] = new MeshVertex(
                    pos.X, pos.Y, pos.Z,
                    color.X, color.Y, color.Z,
                    normal.X, normal.Y, normal.Z,
                    pos.X * uvScale, pos.Z * uvScale,
                    tangent.X, tangent.Y, tangent.Z, 1f);
            }
        }

        TerrainGridIndices.Write(indices, cellsX, cellsZ);

        var material = new MeshMaterial("TerrainChunk", 1f, 1f, 1f, 1f, Metallic: 0f, Roughness: textured ? 0.92f : 0.90f)
        {
            ShaderPreset = MaterialShaderPreset.TerrainSplat,
            BreaksUpTiling = true
        };
        if (textured)
        {
            material = material with
            {
                BaseColorTextureIndex = 0,
                NormalTextureIndex = 1,
                MetallicRoughnessTextureIndex = 2
            };
        }
        var primitive = new MeshPrimitive(0, (uint)indices.Length, 0, HasVertexNormals: true);
        return MeshData.CreateFromOwnedArrays(
            $"TerrainChunk_{chunkX}_{chunkZ}",
            vertices,
            indices,
            [primitive],
            [material],
            MeshMemoryCategory.Terrain);
    }

    /// <summary>
    /// Builds a splat-textured chunk (<see cref="MeshMaterial.TerrainSplat"/>): UVs in world metres, the layers weighted by the
    /// control map over <paramref name="controlRect"/> (images 0 and 1 are the albedo and normal arrays, image 2 the control
    /// map), each layer tiled at its size in <paramref name="layerMetersA"/>/<paramref name="layerMetersB"/>, and a skirt hanging
    /// <paramref name="skirtDepth"/> metres below the chunk edges to hide cracks against neighbours of another
    /// resolution or source. <paramref name="bareGround"/> is <see cref="MeshMaterial.SplatBareGround"/>.
    /// </summary>
    public static MeshData BuildSplatChunkMesh(
        in WorldHeightmapDescriptor descriptor,
        int chunkX,
        int chunkZ,
        ReadOnlySpan<ushort> heightSamples,
        SplatControlRect controlRect,
        Vector4 layerMetersA,
        Vector4 layerMetersB,
        int sampleStep = 1,
        float skirtDepth = 1.5f,
        float bareGround = 0f)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleStep);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(bareGround);
        var slice = descriptor.GetChunkSampleSlice(chunkX, chunkZ);
        var maxSampleX = slice.StartX + slice.SampleCountX - 1;
        var maxSampleZ = slice.StartZ + slice.SampleCountZ - 1;
        var cellsX = (slice.SampleCountX - 1 + sampleStep - 1) / sampleStep;
        var cellsZ = (slice.SampleCountZ - 1 + sampleStep - 1) / sampleStep;
        var vertsX = cellsX + 1;
        var vertsZ = cellsZ + 1;
        var perimeter = 2 * (vertsX + vertsZ) - 4;
        var vertices = new MeshVertex[vertsX * vertsZ + perimeter];
        var indices = new uint[cellsX * cellsZ * 6 + perimeter * 6];
        for (var gz = 0; gz < vertsZ; gz++)
        {
            var sz = gz == cellsZ ? maxSampleZ : Math.Min(slice.StartZ + gz * sampleStep, maxSampleZ);
            var zD = Math.Max(0, sz - 1);
            var zU = Math.Min(descriptor.SampleHeight - 1, sz + 1);
            var dz = MathF.Max(1e-4f, (zU - zD) * descriptor.HorizontalScaleZ);
            for (var gx = 0; gx < vertsX; gx++)
            {
                var sx = gx == cellsX ? maxSampleX : Math.Min(slice.StartX + gx * sampleStep, maxSampleX);
                var xL = Math.Max(0, sx - 1);
                var xR = Math.Min(descriptor.SampleWidth - 1, sx + 1);
                var dx = MathF.Max(1e-4f, (xR - xL) * descriptor.HorizontalScaleX);
                var pos = descriptor.GetSampleWorldPosition(sx, sz, heightSamples[descriptor.GetSampleIndex(sx, sz)]);
                var hL = descriptor.DecodeHeightMeters(heightSamples[descriptor.GetSampleIndex(xL, sz)]);
                var hR = descriptor.DecodeHeightMeters(heightSamples[descriptor.GetSampleIndex(xR, sz)]);
                var hD = descriptor.DecodeHeightMeters(heightSamples[descriptor.GetSampleIndex(sx, zD)]);
                var hU = descriptor.DecodeHeightMeters(heightSamples[descriptor.GetSampleIndex(sx, zU)]);
                var normal = Vector3.Normalize(new Vector3((hL - hR) / dx, 1f, (hD - hU) / dz));
                var tangent = Vector3.Normalize(new Vector3(dx, hR - hL, 0f));
                vertices[gz * vertsX + gx] = new MeshVertex(pos.X, pos.Y, pos.Z, 1f, 1f, 1f,
                    normal.X, normal.Y, normal.Z, pos.X, pos.Z, tangent.X, tangent.Y, tangent.Z, 1f);
            }
        }

        var idx = TerrainGridIndices.Write(indices, cellsX, cellsZ);

        // Skirt: walk the border counter-clockwise and hang a strip below each edge.
        Span<int> ring = perimeter <= 4096 ? stackalloc int[perimeter] : new int[perimeter];
        var r = 0;
        for (var gx = 0; gx < vertsX; gx++) ring[r++] = gx;
        for (var gz = 1; gz < vertsZ; gz++) ring[r++] = gz * vertsX + vertsX - 1;
        for (var gx = vertsX - 2; gx >= 0; gx--) ring[r++] = (vertsZ - 1) * vertsX + gx;
        for (var gz = vertsZ - 2; gz >= 1; gz--) ring[r++] = gz * vertsX;
        var skirtBase = vertsX * vertsZ;
        for (var k = 0; k < perimeter; k++)
        {
            var top = vertices[ring[k]];
            vertices[skirtBase + k] = new MeshVertex(top.X, top.Y - skirtDepth, top.Z, top.R, top.G, top.B,
                top.NX, top.NY, top.NZ, top.U, top.V, top.TX, top.TY, top.TZ, top.TW);
        }
        for (var k = 0; k < perimeter; k++)
        {
            var a = (uint)ring[k];
            var b = (uint)ring[(k + 1) % perimeter];
            var sa = (uint)(skirtBase + k);
            var sb = (uint)(skirtBase + (k + 1) % perimeter);
            indices[idx++] = a;
            indices[idx++] = sa;
            indices[idx++] = sb;
            indices[idx++] = a;
            indices[idx++] = sb;
            indices[idx++] = b;
        }

        var material = new MeshMaterial("TerrainSplat", 1f, 1f, 1f, 1f, Metallic: 0f, Roughness: 1f)
        {
            SplatAlbedoTextureIndex = 0,
            SplatNormalTextureIndex = 1,
            SplatControlTextureIndex = 2,
            ControlRect = controlRect,
            TerrainSplat = true,
            DoubleSided = true,
            SplatLayerMetersA = layerMetersA,
            SplatLayerMetersB = layerMetersB,
            SplatBareGround = bareGround
        };
        return MeshData.CreateFromOwnedArrays($"TerrainSplat_{chunkX}_{chunkZ}", vertices, indices,
            [new MeshPrimitive(0, (uint)idx, 0, HasVertexNormals: true)], [material], MeshMemoryCategory.Terrain);
    }

    private static Vector3 EvaluateTerrainColor(
        Vector3 worldPosition,
        Vector3 normal,
        float heightNormalized,
        in TerrainColorPalette palette,
        Func<float, float, float>? dirtRoadMask)
    {
        var slope = Math.Clamp(1f - normal.Y, 0f, 1f);
        var heightClamped = Math.Clamp(heightNormalized, 0f, 1f);
        var macro = 0.5f + 0.5f * MathF.Sin(worldPosition.X * 0.037f + MathF.Cos(worldPosition.Z * 0.031f) * 1.3f)
            * MathF.Cos(worldPosition.Z * 0.041f);

        var pasture = Vector3.Lerp(palette.LowGroundColor, palette.MidGroundColor, macro);
        var serraBlend = Math.Clamp(MathF.Max((slope - 0.07f) * 5.5f, (heightClamped - 0.35f) * 1.8f), 0f, 1f);
        var color = Vector3.Lerp(pasture, palette.RockColor, serraBlend);

        if (dirtRoadMask is not null)
        {
            var roadWeight = Math.Clamp(dirtRoadMask(worldPosition.X, worldPosition.Z), 0f, 1f);
            if (roadWeight > 0f)
                color = Vector3.Lerp(color, palette.RoadColor, roadWeight * (1f - serraBlend * 0.35f));
        }

        return Vector3.Clamp(color, Vector3.Zero, Vector3.One);
    }
}
