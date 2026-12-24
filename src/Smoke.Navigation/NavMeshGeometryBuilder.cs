using DotRecast.Recast;
using DotRecast.Recast.Geom;
using System.Numerics;

namespace Smoke.Navigation;

/// <summary>
/// Collects triangle soup from heightmap patches, oriented boxes, and arbitrary meshes for 3D NavMesh baking.
/// Expects right-handed counter-clockwise winding where <c>Cross(p1 - p0, p2 - p0)</c> points outward.
/// </summary>
public sealed class NavMeshGeometryBuilder
{

    /// <summary>Adds nondegenerate oriented boxes to build geometry.</summary>
    public void AddBoxes(ReadOnlySpan<(Vector3 Center, Vector3 Size, Quaternion Rotation)> staticBoxes)
    {
        for (var i = 0; i < staticBoxes.Length; i++)
        {
            var (center, size, rotation) = staticBoxes[i];
            if (size.X <= 0f || size.Y <= 0f || size.Z <= 0f)
                continue;
            AddBox(center, size, rotation);
        }
    }
    private readonly List<float> _vertices = [];
    private readonly List<int> _indices = [];
    private readonly List<AreaVolume> _areaVolumes = [];
    private readonly List<OffMeshLink> _offMeshLinks = [];
    private Vector3 _boundsMin = new(float.PositiveInfinity);
    private Vector3 _boundsMax = new(float.NegativeInfinity);

    public bool IsEmpty => _indices.Count == 0;
    public int VertexCount => _vertices.Count / 3;
    public int TriangleCount => _indices.Count / 3;
    public Vector3 BoundsMin => IsEmpty ? Vector3.Zero : _boundsMin;
    public Vector3 BoundsMax => IsEmpty ? Vector3.Zero : _boundsMax;

    public void Clear()
    {
        _vertices.Clear();
        _indices.Clear();
        _areaVolumes.Clear();
        _offMeshLinks.Clear();
        _boundsMin = new Vector3(float.PositiveInfinity);
        _boundsMax = new Vector3(float.NegativeInfinity);
    }

    public void AddTriangles(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices)
    {
        if (indices.Length % 3 != 0)
            throw new ArgumentException("Triangle index count must be a multiple of 3.", nameof(indices));
        if (vertices.IsEmpty || indices.IsEmpty)
            return;

        var baseVertex = _vertices.Count / 3;
        for (var i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            _vertices.Add(v.X);
            _vertices.Add(v.Y);
            _vertices.Add(v.Z);
            _boundsMin = Vector3.Min(_boundsMin, v);
            _boundsMax = Vector3.Max(_boundsMax, v);
        }

        for (var i = 0; i < indices.Length; i++)
        {
            var idx = indices[i];
            if ((uint)idx >= (uint)vertices.Length)
                throw new ArgumentOutOfRangeException(nameof(indices), $"Vertex index {idx} out of range [0, {vertices.Length}).");
            _indices.Add(baseVertex + idx);
        }
    }

    /// <summary>Appends a solid oriented box whose outward normals match Recast's slope/wall classifier.</summary>
    public void AddBox(Vector3 center, Vector3 size, Quaternion rotation)
    {
        if (size.X <= 0f || size.Y <= 0f || size.Z <= 0f)
            return;

        var q = rotation == default ? Quaternion.Identity : Quaternion.Normalize(rotation);
        var half = size * 0.5f;

        Span<Vector3> corners = stackalloc Vector3[8];
        corners[0] = center + Vector3.Transform(new Vector3(-half.X, -half.Y, -half.Z), q);
        corners[1] = center + Vector3.Transform(new Vector3(half.X, -half.Y, -half.Z), q);
        corners[2] = center + Vector3.Transform(new Vector3(half.X, -half.Y, half.Z), q);
        corners[3] = center + Vector3.Transform(new Vector3(-half.X, -half.Y, half.Z), q);
        corners[4] = center + Vector3.Transform(new Vector3(-half.X, half.Y, -half.Z), q);
        corners[5] = center + Vector3.Transform(new Vector3(half.X, half.Y, -half.Z), q);
        corners[6] = center + Vector3.Transform(new Vector3(half.X, half.Y, half.Z), q);
        corners[7] = center + Vector3.Transform(new Vector3(-half.X, half.Y, half.Z), q);

        // Winding ensures Cross(p1 - p0, p2 - p0) points outward on all 6 faces (+Y top is walkable).
        ReadOnlySpan<int> boxIndices =
        [
            4, 7, 6, 4, 6, 5, // +Y top
            0, 1, 2, 0, 2, 3, // -Y bottom
            3, 2, 6, 3, 6, 7, // +Z front
            0, 4, 5, 0, 5, 1, // -Z back
            1, 5, 6, 1, 6, 2, // +X right
            0, 3, 7, 0, 7, 4, // -X left
        ];

        AddTriangles(corners, boxIndices);
    }

    /// <summary>
    /// Appends triangles covering a world-space rectangular patch of a 16-bit heightmap.
    /// </summary>
    public void AddHeightmapPatch(
        float originX,
        float originZ,
        float widthMeters,
        float depthMeters,
        int sampleCountX,
        int sampleCountZ,
        float minHeightMeters,
        float maxHeightMeters,
        ReadOnlySpan<ushort> samples,
        float patchMinX,
        float patchMinZ,
        float patchMaxX,
        float patchMaxZ,
        int stride = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleCountX, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleCountZ, 2);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stride);
        if (!float.IsFinite(widthMeters) || widthMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(widthMeters));
        if (!float.IsFinite(depthMeters) || depthMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(depthMeters));
        if (!float.IsFinite(minHeightMeters) || !float.IsFinite(maxHeightMeters) || maxHeightMeters < minHeightMeters)
            throw new ArgumentOutOfRangeException(nameof(maxHeightMeters));
        if (samples.Length < sampleCountX * sampleCountZ)
            throw new ArgumentException($"Expected at least {sampleCountX * sampleCountZ} height samples.", nameof(samples));

        if (patchMaxX < patchMinX)
            (patchMinX, patchMaxX) = (patchMaxX, patchMinX);
        if (patchMaxZ < patchMinZ)
            (patchMinZ, patchMaxZ) = (patchMaxZ, patchMinZ);

        var dx = widthMeters / (sampleCountX - 1);
        var dz = depthMeters / (sampleCountZ - 1);
        var minIx = Math.Clamp((int)MathF.Floor((patchMinX - originX) / dx), 0, sampleCountX - 2);
        var maxIx = Math.Clamp((int)MathF.Ceiling((patchMaxX - originX) / dx), minIx + 1, sampleCountX - 1);
        var minIz = Math.Clamp((int)MathF.Floor((patchMinZ - originZ) / dz), 0, sampleCountZ - 2);
        var maxIz = Math.Clamp((int)MathF.Ceiling((patchMaxZ - originZ) / dz), minIz + 1, sampleCountZ - 1);

        var cols = 1 + (maxIx - minIx + stride - 1) / stride;
        var rows = 1 + (maxIz - minIz + stride - 1) / stride;
        var heightRange = maxHeightMeters - minHeightMeters;
        var baseVertex = _vertices.Count / 3;

        for (var rz = 0; rz < rows; rz++)
        {
            var iz = Math.Min(minIz + rz * stride, maxIz);
            var worldZ = originZ + iz * dz;
            var rowOffset = iz * sampleCountX;

            for (var cx = 0; cx < cols; cx++)
            {
                var ix = Math.Min(minIx + cx * stride, maxIx);
                var worldX = originX + ix * dx;
                var worldY = minHeightMeters + (samples[rowOffset + ix] / 65535f) * heightRange;

                _vertices.Add(worldX);
                _vertices.Add(worldY);
                _vertices.Add(worldZ);

                var p = new Vector3(worldX, worldY, worldZ);
                _boundsMin = Vector3.Min(_boundsMin, p);
                _boundsMax = Vector3.Max(_boundsMax, p);
            }
        }

        for (var rz = 0; rz < rows - 1; rz++)
        {
            var row0 = baseVertex + rz * cols;
            var row1 = row0 + cols;
            for (var cx = 0; cx < cols - 1; cx++)
            {
                var i00 = row0 + cx;
                var i10 = i00 + 1;
                var i01 = row1 + cx;
                var i11 = i01 + 1;

                // +Y upward winding
                _indices.Add(i00);
                _indices.Add(i11);
                _indices.Add(i10);

                _indices.Add(i00);
                _indices.Add(i01);
                _indices.Add(i11);
            }
        }
    }

    /// <summary>
    /// Marks every walkable polygon whose surface lies inside the oriented box (yaw in radians) with
    /// <paramref name="area"/>, so <see cref="NavMeshFilterConfig"/> can price it per agent kind.
    /// </summary>
    public void AddAreaVolume(Vector3 center, Vector3 size, float yawRadians, NavMeshArea area)
    {
        if (size.X <= 0f || size.Y <= 0f || size.Z <= 0f)
            throw new ArgumentOutOfRangeException(nameof(size), "Area volume extents must be positive.");
        if (area is not (NavMeshArea.Road or NavMeshArea.Grass or NavMeshArea.Hazard or NavMeshArea.Door))
            throw new ArgumentOutOfRangeException(nameof(area), "Area volumes mark Road, Grass, Hazard or Door.");

        var half = size * 0.5f;
        var cos = MathF.Cos(yawRadians);
        var sin = MathF.Sin(yawRadians);
        var verts = new float[12];
        ReadOnlySpan<(float X, float Z)> corners = [(-half.X, -half.Z), (half.X, -half.Z), (half.X, half.Z), (-half.X, half.Z)];
        for (var i = 0; i < 4; i++)
        {
            var (x, z) = corners[i];
            verts[i * 3] = center.X + x * cos + z * sin;
            verts[i * 3 + 1] = center.Y;
            verts[i * 3 + 2] = center.Z - x * sin + z * cos;
        }

        _areaVolumes.Add(new AreaVolume(verts, center.Y - half.Y, center.Y + half.Y, area));
    }

    /// <summary>
    /// Adds an off-mesh link (vault, window, drop) between two points. Agents reach <paramref name="start"/>
    /// within <paramref name="radius"/> and cross to <paramref name="end"/>; the planner prices it with
    /// <see cref="NavMeshFilterConfig.JumpCost"/>.
    /// </summary>
    public void AddOffMeshLink(Vector3 start, Vector3 end, float radius, bool bidirectional = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        _offMeshLinks.Add(new OffMeshLink(start, end, radius, bidirectional));
        _boundsMin = Vector3.Min(_boundsMin, Vector3.Min(start, end));
        _boundsMax = Vector3.Max(_boundsMax, Vector3.Max(start, end));
    }

    internal IReadOnlyList<OffMeshLink> OffMeshLinks => _offMeshLinks;

    /// <summary>
    /// Stable hash of everything that shapes the bake (triangles, area volumes, off-mesh links) mixed with
    /// <paramref name="salt"/> (build settings, region). Equal keys mean a cached tile set is still valid.
    /// </summary>
    public string ComputeContentHash(string salt)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        hash.AppendData(System.Text.Encoding.UTF8.GetBytes(salt));
        hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_vertices)));
        hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_indices)));
        Span<float> scratch = stackalloc float[8];
        foreach (var volume in _areaVolumes)
        {
            hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(volume.Vertices.AsSpan()));
            scratch[0] = volume.MinY;
            scratch[1] = volume.MaxY;
            scratch[2] = (float)volume.Area;
            hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(scratch[..3]));
        }

        foreach (var link in _offMeshLinks)
        {
            scratch[0] = link.Start.X; scratch[1] = link.Start.Y; scratch[2] = link.Start.Z;
            scratch[3] = link.End.X; scratch[4] = link.End.Y; scratch[5] = link.End.Z;
            scratch[6] = link.Radius; scratch[7] = link.Bidirectional ? 1f : 0f;
            hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(scratch));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal RcSampleInputGeomProvider CreateGeomProvider()
    {
        var geom = new RcSampleInputGeomProvider(_vertices, _indices);
        foreach (var volume in _areaVolumes)
            geom.AddConvexVolume(volume.Vertices, volume.MinY, volume.MaxY, new RcAreaModification((int)volume.Area));
        return geom;
    }

    internal readonly record struct OffMeshLink(Vector3 Start, Vector3 End, float Radius, bool Bidirectional);

    private readonly record struct AreaVolume(float[] Vertices, float MinY, float MaxY, NavMeshArea Area);
}
