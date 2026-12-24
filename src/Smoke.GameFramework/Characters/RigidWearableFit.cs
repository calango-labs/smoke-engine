using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>Fits a rigid wearable to a skinned surface along its authored attachment axis.</summary>
/// <remarks>Measure during preparation or on a geometry change. Pose offsets need only the current joint palette.</remarks>
public sealed class RigidWearableFit
{
    private readonly SkinnedMeshData _wearable;
    private readonly Matrix4x4 _bindMount;
    private readonly Matrix4x4[] _restPalette;
    private readonly int _joint;
    private Vector3[] _mountVertices = [];

    public RigidWearableFit(SkinnedMeshData wearable, Matrix4x4 bindMount, Matrix4x4[] restPalette)
    {
        _wearable = wearable;
        _bindMount = bindMount;
        _restPalette = restPalette;
        _joint = wearable.Weights.Span[0].Joint0;
    }

    public Matrix4x4 MountFrame(ReadOnlySpan<Matrix4x4> palette) => _bindMount * palette[_joint];

    public Vector3 PosedOffset(Vector3 bindOffset, ReadOnlySpan<Matrix4x4> palette) =>
        Vector3.TransformNormal(bindOffset, palette[_joint]);

    public Vector3 FitBindOffset(SkinnedMeshData body, float clearance)
    {
        var gap = MeasureGap(body, _restPalette, Vector3.Zero);
        return float.IsFinite(gap) ? Vector3.TransformNormal(new(0f, 0f, clearance - gap), _bindMount) : Vector3.Zero;
    }

    public float MeasureGap(SkinnedMeshData body, ReadOnlySpan<Matrix4x4> palette, Vector3 bindOffset)
    {
        if (!Matrix4x4.Invert(MountFrame(palette), out var toMount))
            return float.PositiveInfinity;

        var vertexCapacity = Math.Max(body.Mesh.Vertices.Length, _wearable.Mesh.Vertices.Length);
        if (_mountVertices.Length < vertexCapacity)
            Array.Resize(ref _mountVertices, vertexCapacity);

        var backSurface = SurfaceDepth(body, palette, in toMount, rearSurface: true);
        var packToMount = Matrix4x4.CreateTranslation(PosedOffset(bindOffset, palette)) * toMount;
        var packPanel = SurfaceDepth(_wearable, palette, in packToMount, rearSurface: false);
        return packPanel - backSurface;
    }

    private float SurfaceDepth(SkinnedMeshData mesh, ReadOnlySpan<Matrix4x4> palette, in Matrix4x4 toMount, bool rearSurface)
    {
        var vertices = mesh.Mesh.Vertices.Span;
        var weights = mesh.Weights.Span;
        for (var i = 0; i < vertices.Length; i++)
        {
            var v = new Vector3(vertices[i].X, vertices[i].Y, vertices[i].Z);
            var w = weights[i];
            var posed = Vector3.Transform(v, palette[w.Joint0]) * w.Weight0 +
                        Vector3.Transform(v, palette[w.Joint1]) * w.Weight1 +
                        Vector3.Transform(v, palette[w.Joint2]) * w.Weight2 +
                        Vector3.Transform(v, palette[w.Joint3]) * w.Weight3;
            _mountVertices[i] = Vector3.Transform(posed, toMount);
        }

        var surface = rearSurface ? float.NegativeInfinity : float.PositiveInfinity;
        var indices = mesh.Mesh.Indices.Span;
        Span<Vector2> samples =
        [
            Vector2.Zero,
            new(0.075f, 0f),
            new(-0.075f, 0f),
            new(0f, 0.075f),
            new(0f, -0.075f)
        ];

        for (var i = 0; i < indices.Length; i += 3)
        {
            var a = _mountVertices[indices[i]];
            var b = _mountVertices[indices[i + 1]];
            var c = _mountVertices[indices[i + 2]];
            for (var s = 0; s < samples.Length; s++)
            {
                var p = samples[s];
                var ax = a.X - p.X; var ay = a.Y - p.Y;
                var bx = b.X - p.X; var by = b.Y - p.Y;
                var cx = c.X - p.X; var cy = c.Y - p.Y;
                var bc = bx * cy - by * cx;
                var ca = cx * ay - cy * ax;
                var ab = ax * by - ay * bx;
                var area = bc + ca + ab;
                if (MathF.Abs(area) < 1e-8f || bc / area < 0f || ca / area < 0f || ab / area < 0f)
                    continue;
                var depth = (bc * a.Z + ca * b.Z + ab * c.Z) / area;
                surface = rearSurface ? MathF.Max(surface, depth) : MathF.Min(surface, depth);
            }
        }
        return surface;
    }
}
