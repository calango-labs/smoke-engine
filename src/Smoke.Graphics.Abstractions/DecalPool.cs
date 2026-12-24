using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Semantic category for surface decals (bullet impacts, blood, scorch marks, wear).</summary>
public enum DecalCategory : byte
{
    Impact = 0,
    Blood = 1,
    Scorch = 2,
    Wear = 3
}

/// <summary>Immutable descriptor for spawning a surface-aligned world decal.</summary>
/// <remarks>
/// <see cref="Tangent"/>, when non-zero, points the decal's +X along that direction projected onto the surface (a spatter
/// stretched along the path of the spray); <see cref="RollRadians"/> then rotates from there. <see cref="GrowSeconds"/> above
/// zero grows the decal from <see cref="GrowStartFraction"/> of its size to full size with an ease-out (a pool spreading).
/// </remarks>
public readonly record struct DecalSpawnInfo(
    Vector3 Position,
    Vector3 Normal,
    Vector2 Size,
    Vector3 Tint,
    float Opacity = 0.88f,
    float RollRadians = 0f,
    float LifetimeSeconds = 45f,
    float FadeOutSeconds = 5f,
    DecalCategory Category = DecalCategory.Impact,
    Vector3 Tangent = default,
    float GrowSeconds = 0f,
    float GrowStartFraction = 0.1f);

/// <summary>
/// Fixed-capacity, zero-allocation ring buffer of surface-aligned world decals rendered via GPU instancing
/// with <see cref="MaterialAlphaMode.Blend"/>.
/// </summary>
public sealed class DecalPool
{
    private struct DecalSlot
    {
        public bool Active;
        public Vector3 Position;
        public Quaternion Orientation;
        public Vector3 Scale;
        public Vector3 Tint;
        public float BaseOpacity;
        public float Age;
        public float Lifetime;
        public float FadeOut;
        public float GrowSeconds;
        public float GrowStartFraction;
        public DecalCategory Category;
    }

    /// <summary>Small displacement along the surface normal to avoid depth fighting against the receiver mesh.</summary>
    public const float DefaultSurfaceOffsetMeters = 0.012f;

    private readonly DecalSlot[] _slots;
    private int _writeCursor;
    private int _activeCount;

    public DecalPool(int capacity = 128)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _slots = new DecalSlot[capacity];
    }

    public int Capacity => _slots.Length;
    public int ActiveCount => _activeCount;

    public void Clear()
    {
        Array.Clear(_slots);
        _writeCursor = 0;
        _activeCount = 0;
    }

    /// <summary>
    /// Spawns a decal into the ring buffer without allocating, evicting the oldest slot when at capacity.
    /// </summary>
    public void Spawn(in DecalSpawnInfo info, float surfaceOffsetMeters = DefaultSurfaceOffsetMeters)
    {
        var normal = info.Normal.LengthSquared() > 1e-6f ? Vector3.Normalize(info.Normal) : Vector3.UnitY;
        var orientation = AlignToNormal(normal, info.Tangent, info.RollRadians);

        ref var slot = ref _slots[_writeCursor];
        if (!slot.Active)
            _activeCount++;

        slot = new DecalSlot
        {
            Active = true,
            Position = info.Position + normal * MathF.Max(0f, surfaceOffsetMeters),
            Orientation = orientation,
            Scale = new Vector3(MathF.Max(0.01f, info.Size.X), MathF.Max(0.01f, info.Size.Y), 1f),
            Tint = new Vector3(Math.Clamp(info.Tint.X, 0f, 1f), Math.Clamp(info.Tint.Y, 0f, 1f), Math.Clamp(info.Tint.Z, 0f, 1f)),
            BaseOpacity = Math.Clamp(info.Opacity, 0f, 1f),
            Age = 0f,
            Lifetime = MathF.Max(0.05f, info.LifetimeSeconds),
            FadeOut = MathF.Max(0f, info.FadeOutSeconds),
            GrowSeconds = float.IsFinite(info.GrowSeconds) ? MathF.Max(0f, info.GrowSeconds) : 0f,
            GrowStartFraction = float.IsFinite(info.GrowStartFraction) ? Math.Clamp(info.GrowStartFraction, 0.01f, 1f) : 1f,
            Category = info.Category
        };

        _writeCursor = (_writeCursor + 1) % _slots.Length;
    }

    /// <summary>Advances decal lifetimes and expires finished entries without allocating.</summary>
    public void Update(float deltaSeconds)
    {
        if (deltaSeconds <= 0f || !float.IsFinite(deltaSeconds) || _activeCount == 0)
            return;

        for (var i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            if (!slot.Active)
                continue;

            slot.Age += deltaSeconds;
            if (slot.Age >= slot.Lifetime)
            {
                slot.Active = false;
                _activeCount--;
            }
        }
    }

    /// <summary>
    /// Writes GPU instances for all active decals into <paramref name="output"/> without allocating.
    /// Returns the number of visible decal instances written.
    /// </summary>
    public int BuildInstances(Span<ViewportMeshInstance> output)
    {
        var written = 0;
        for (var i = 0; i < _slots.Length && written < output.Length; i++)
        {
            ref readonly var slot = ref _slots[i];
            if (!slot.Active)
                continue;

            var remaining = slot.Lifetime - slot.Age;
            var fade = slot.FadeOut > 1e-4f && remaining < slot.FadeOut
                ? Math.Clamp(remaining / slot.FadeOut, 0f, 1f)
                : 1f;
            var opacity = slot.BaseOpacity * fade;
            var scale = slot.Scale;
            if (slot.GrowSeconds > 0f && slot.Age < slot.GrowSeconds)
            {
                var t = 1f - slot.Age / slot.GrowSeconds;
                var grown = float.Lerp(slot.GrowStartFraction, 1f, 1f - t * t * t);
                scale = new Vector3(scale.X * grown, scale.Y * grown, scale.Z);
            }

            output[written++] = new ViewportMeshInstance(slot.Position, slot.Orientation, scale)
            {
                Tint = slot.Tint,
                Opacity = opacity,
                Visible = opacity > 1e-3f,
                CastsShadow = false
            };
        }

        for (var i = written; i < output.Length; i++)
            output[i] = new ViewportMeshInstance(Vector3.Zero, Quaternion.Identity, Vector3.One) { Visible = false, CastsShadow = false };

        return written;
    }

    /// <summary>Creates a unit alpha-blended decal quad mesh in the XY plane facing +Z.</summary>
    public static MeshData CreateDecalQuadMesh(string name = "WorldDecalQuad") =>
        ParticleSystem.CreateBillboardQuadMesh(name, emissive: false);

    private static Quaternion AlignToNormal(Vector3 normal, Vector3 tangent, float rollRadians)
    {
        Vector3 right;
        var projected = tangent - normal * Vector3.Dot(tangent, normal);
        if (projected.LengthSquared() > 1e-6f)
        {
            right = Vector3.Normalize(projected);
        }
        else
        {
            var upRef = MathF.Abs(normal.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitZ;
            right = Vector3.Normalize(Vector3.Cross(upRef, normal));
        }
        var up = Vector3.Cross(normal, right);

        var basis = new Matrix4x4(
            right.X, right.Y, right.Z, 0f,
            up.X, up.Y, up.Z, 0f,
            normal.X, normal.Y, normal.Z, 0f,
            0f, 0f, 0f, 1f);
        var align = Quaternion.CreateFromRotationMatrix(basis);
        return Quaternion.Normalize(align * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, rollRadians));
    }
}
