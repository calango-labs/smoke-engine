using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Allocation-free vertical surface height queries over a posed triangle-list <see cref="MeshData"/>.
/// Reuses triangle storage across <see cref="Reset"/> calls and supports layered surfaces via <see cref="HeightBelow"/>.
/// </summary>
public sealed class MeshSurfaceQuery
{
    private Vector3[] _triangles = [];
    private int _vertexCount;
    private float _floor;

    public MeshSurfaceQuery()
    {
    }

    public MeshSurfaceQuery(MeshData mesh, Vector3 position, Vector3 scale) =>
        Reset(mesh, position, scale);

    public int TriangleCount => _vertexCount / 3;

    public void Reset(MeshData mesh) => Reset(mesh, Vector3.Zero, Vector3.One);

    /// <summary>Poses <paramref name="mesh"/> by scaling vertices then translating them, reusing backing storage.</summary>
    public void Reset(MeshData mesh, Vector3 position, Vector3 scale)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        var vertices = mesh.Vertices.Span;
        var indices = mesh.Indices.Span;
        if (_triangles.Length < indices.Length)
            _triangles = new Vector3[indices.Length];
        _vertexCount = indices.Length;
        _floor = float.PositiveInfinity;
        for (var index = 0; index < indices.Length; index++)
        {
            var vertex = vertices[(int)indices[index]];
            var world = position + new Vector3(vertex.X, vertex.Y, vertex.Z) * scale;
            _triangles[index] = world;
            _floor = Math.Min(_floor, world.Y);
        }
    }

    public float HeightAt(float x, float z) => HeightBelow(x, z, float.PositiveInfinity);

    /// <summary>Finds the shortest distance from a point to any triangle in the surface.</summary>
    public float DistanceToSurface(Vector3 point)
    {
        var best = float.PositiveInfinity;
        for (var i = 0; i < _vertexCount; i += 3)
        {
            var a = _triangles[i];
            var b = _triangles[i + 1];
            var c = _triangles[i + 2];
            var min = Vector3.Min(a, Vector3.Min(b, c));
            var max = Vector3.Max(a, Vector3.Max(b, c));
            if (Vector3.DistanceSquared(point, Vector3.Clamp(point, min, max)) >= best)
                continue;

            var ab = b - a;
            var ac = c - a;
            var normal = Vector3.Cross(ab, ac);
            var normalSquared = normal.LengthSquared();
            if (normalSquared <= 1e-20f)
                continue;

            var fromA = point - a;
            var height = Vector3.Dot(fromA, normal);
            var v = Vector3.Dot(Vector3.Cross(fromA, ac), normal);
            var w = Vector3.Dot(Vector3.Cross(ab, fromA), normal);
            var squared = v >= 0f && w >= 0f && v + w <= normalSquared
                ? height * height / normalSquared
                : MathF.Min(EdgeDistanceSquared(point, a, ab),
                    MathF.Min(EdgeDistanceSquared(point, b, c - b), EdgeDistanceSquared(point, c, -ac)));
            best = MathF.Min(best, squared);
        }
        return MathF.Sqrt(best);
    }

    /// <summary>Tests containment in a closed, consistently wound triangle surface using an oriented ray count.</summary>
    public bool EnclosesPoint(Vector3 point, Vector3 direction)
    {
        var winding = 0;
        for (var i = 0; i < _vertexCount; i += 3)
        {
            var a = _triangles[i];
            var edge1 = _triangles[i + 1] - a;
            var edge2 = _triangles[i + 2] - a;
            var cross = Vector3.Cross(direction, edge2);
            var determinant = Vector3.Dot(edge1, cross);
            if (MathF.Abs(determinant) < 1e-10f)
                continue;
            var inverse = 1f / determinant;
            var offset = point - a;
            var u = Vector3.Dot(offset, cross) * inverse;
            if (u < 0f || u >= 1f)
                continue;
            var q = Vector3.Cross(offset, edge1);
            var v = Vector3.Dot(direction, q) * inverse;
            if (v < 0f || u + v >= 1f || Vector3.Dot(edge2, q) * inverse <= 1e-5f)
                continue;
            winding += determinant > 0f ? 1 : -1;
        }
        return winding != 0;
    }

    private static float EdgeDistanceSquared(Vector3 point, Vector3 start, Vector3 edge)
    {
        var offset = point - start;
        var along = Math.Clamp(Vector3.Dot(offset, edge) / edge.LengthSquared(), 0f, 1f);
        return (offset - along * edge).LengthSquared();
    }

    /// <summary>Returns the highest triangle height under <c>(x, z)</c> at or below <paramref name="maxY"/>, or the mesh floor.</summary>
    public float HeightBelow(float x, float z, float maxY)
    {
        var height = float.NegativeInfinity;
        var point = new Vector2(x, z);
        for (var index = 0; index + 2 < _vertexCount; index += 3)
        {
            var a = _triangles[index];
            var b = _triangles[index + 1];
            var c = _triangles[index + 2];
            var ab = new Vector2(b.X - a.X, b.Z - a.Z);
            var ac = new Vector2(c.X - a.X, c.Z - a.Z);
            var determinant = ab.X * ac.Y - ab.Y * ac.X;
            if (MathF.Abs(determinant) < 1e-8f)
                continue;
            var ap = point - new Vector2(a.X, a.Z);
            var u = (ap.X * ac.Y - ap.Y * ac.X) / determinant;
            var v = (ab.X * ap.Y - ab.Y * ap.X) / determinant;
            if (u < -1e-5f || v < -1e-5f || u + v > 1f + 1e-5f)
                continue;
            var hit = a.Y + u * (b.Y - a.Y) + v * (c.Y - a.Y);
            if (hit <= maxY)
                height = Math.Max(height, hit);
        }
        return float.IsNegativeInfinity(height) ? _floor : height;
    }
}
