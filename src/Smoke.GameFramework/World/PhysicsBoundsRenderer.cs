using Smoke.Graphics.Abstractions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.World;

/// <summary>Draws nearby simulation geometry using depth-tested edges.</summary>
public sealed class PhysicsBoundsRenderer : IColliderGeometryVisitor
{
    private const int Capacity = 16384;
    private const int RingSegments = 16;
    private static readonly Vector3 StaticColor = new(1f, 0.67f, 0.12f);
    private static readonly Vector3 BodyColor = new(0.28f, 1f, 0.30f);
    private static readonly Vector3 CharacterColor = new(0.1f, 0.85f, 1f);
    private static readonly Vector3 TerrainColor = new(0.45f, 0.55f, 1f);
    private static readonly Vector3 TriggerColor = new(0.88f, 0.25f, 1f);
    private ViewportMeshInstance[]? _edges;
    private MeshBatchHandle? _batch;
    private int _count;
    private int _previousCount;

    public bool Enabled { get; set; }

    public void Draw(IViewportRenderer renderer, PhysicsWorld world, Vector3 eye)
    {
        if (!Enabled)
        {
            Release(renderer);
            return;
        }

        _edges ??= new ViewportMeshInstance[Capacity];
        _count = 0;
        world.VisitColliderGeometry(this, eye, rigidRange: 60f, terrainRange: 8f);
        if (_batch is not { } batch)
        {
            Array.Fill(_edges, Hidden, _count, Capacity - _count);
            _batch = renderer.AddMeshBatch(CreateEdgeMesh(), _edges);
        }
        else
        {
            for (var i = 0; i < _count; i++)
                renderer.SetMeshBatchInstance(batch, i, _edges[i]);
            for (var i = _count; i < _previousCount; i++)
                renderer.SetMeshBatchInstance(batch, i, Hidden);
        }
        _previousCount = _count;
    }

    public void Release(IViewportRenderer renderer)
    {
        if (_batch is not { } batch)
            return;
        renderer.RemoveMeshBatch(batch);
        _batch = null;
        _previousCount = 0;
    }

    void IColliderGeometryVisitor.Box(Vector3 center, Quaternion orientation, Vector3 halfSize, bool isStatic, bool isTrigger)
    {
        var color = isTrigger ? TriggerColor : isStatic ? StaticColor : BodyColor;
        Span<Vector3> corners = stackalloc Vector3[8];
        for (var i = 0; i < corners.Length; i++)
        {
            var sign = new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1);
            corners[i] = center + Vector3.Transform(sign * halfSize, orientation);
        }
        for (var i = 0; i < corners.Length; i++)
            for (var bit = 1; bit <= 4; bit <<= 1)
                if ((i & bit) == 0)
                    Edge(corners[i], corners[i | bit], color);
    }

    void IColliderGeometryVisitor.Capsule(Vector3 center, Quaternion orientation, float radius, float halfLength,
        bool isCharacter) => Capsule(center, orientation, radius, halfLength, isCharacter ? CharacterColor : BodyColor);

    void IColliderGeometryVisitor.Sphere(Vector3 center, float radius) =>
        Capsule(center, Quaternion.Identity, radius, 0f, BodyColor);

    void IColliderGeometryVisitor.TerrainTriangle(Vector3 a, Vector3 b, Vector3 c)
    {
        Edge(a, b, TerrainColor);
        Edge(b, c, TerrainColor);
        Edge(c, a, TerrainColor);
    }

    private void Capsule(Vector3 center, Quaternion orientation, float radius, float halfLength, Vector3 color)
    {
        var right = Vector3.Transform(Vector3.UnitX, orientation);
        var up = Vector3.Transform(Vector3.UnitY, orientation);
        var forward = Vector3.Transform(Vector3.UnitZ, orientation);
        var top = center + up * halfLength;
        var bottom = center - up * halfLength;
        Ring(top, right, forward, radius, color);
        if (halfLength > 0f)
        {
            Ring(bottom, right, forward, radius, color);
            foreach (var axis in (ReadOnlySpan<Vector3>)[right, -right, forward, -forward])
                Edge(bottom + axis * radius, top + axis * radius, color);
        }
        Arc(top, right, up, radius, color);
        Arc(top, forward, up, radius, color);
        Arc(bottom, right, -up, radius, color);
        Arc(bottom, forward, -up, radius, color);
    }

    private void Ring(Vector3 center, Vector3 u, Vector3 v, float radius, Vector3 color) =>
        Arc(center, u, v, radius, color, RingSegments);

    private void Arc(Vector3 center, Vector3 u, Vector3 v, float radius, Vector3 color, int segments = RingSegments / 2)
    {
        var previous = center + u * radius;
        for (var i = 1; i <= segments; i++)
        {
            var (sin, cos) = MathF.SinCos(i * (MathF.Tau / RingSegments));
            var next = center + (u * cos + v * sin) * radius;
            Edge(previous, next, color);
            previous = next;
        }
    }

    private void Edge(Vector3 a, Vector3 b, Vector3 color)
    {
        var delta = b - a;
        var length = delta.Length();
        if (length <= 1e-5f || _count >= Capacity)
            return;
        var forward = delta / length;
        var orientation = Quaternion.CreateFromYawPitchRoll(MathF.Atan2(forward.X, forward.Z),
            -MathF.Asin(Math.Clamp(forward.Y, -1f, 1f)), 0f);
        _edges![_count++] = new ViewportMeshInstance((a + b) * 0.5f, orientation, new Vector3(0.018f, 0.018f, length))
        {
            Tint = color,
            CastsShadow = false
        };
    }

    private static ViewportMeshInstance Hidden =>
        new(Vector3.Zero, Quaternion.Identity, Vector3.One) { Visible = false, CastsShadow = false };

    private static MeshData CreateEdgeMesh() =>
        new("Physics bounds edge",
        [
            new(-0.5f, 0f, -0.5f, 1f, 1f, 1f), new(0.5f, 0f, -0.5f, 1f, 1f, 1f),
            new(0.5f, 0f, 0.5f, 1f, 1f, 1f), new(-0.5f, 0f, 0.5f, 1f, 1f, 1f),
            new(0f, -0.5f, -0.5f, 1f, 1f, 1f), new(0f, 0.5f, -0.5f, 1f, 1f, 1f),
            new(0f, 0.5f, 0.5f, 1f, 1f, 1f), new(0f, -0.5f, 0.5f, 1f, 1f, 1f)
        ],
        [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7],
        [new MeshPrimitive(0, 12, 0)],
        [MeshMaterial.PreviewDefault with { ShaderPreset = MaterialShaderPreset.UnlitEmissive, DoubleSided = true }]);
}
