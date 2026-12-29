using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Orientation mode for ribbon cross-sections.</summary>
public enum RibbonAlignment : byte
{
    /// <summary>Ribbon width faces the active camera position.</summary>
    CameraFacing = 0,
    /// <summary>Ribbon normal aligns with a caller-supplied axis (e.g. ground normal for tire skids or blade swing plane).</summary>
    CustomAxis = 1
}

/// <summary>Configuration for a zero-allocation <see cref="RibbonTrailSystem"/>.</summary>
public readonly record struct RibbonTrailConfig
{
    public RibbonTrailConfig() { }

    /// <summary>Duration in seconds that each emitted trail point remains alive.</summary>
    public float LifetimeSeconds { get; init; } = 0.5f;

    /// <summary>Minimum world-space distance between consecutive trail points.</summary>
    public float MinPointDistance { get; init; } = 0.05f;

    /// <summary>Ribbon width in metres at the newest (head) end of the trail.</summary>
    public float StartWidth { get; init; } = 0.16f;

    /// <summary>Ribbon width in metres at the oldest (tail) end of the trail.</summary>
    public float EndWidth { get; init; } = 0.0f;

    /// <summary>Linear RGB color at the newest (head) end of the trail.</summary>
    public Vector3 StartColor { get; init; } = Vector3.One;

    /// <summary>Linear RGB color at the oldest (tail) end of the trail.</summary>
    public Vector3 EndColor { get; init; } = new(0.65f, 0.78f, 1.0f);

    /// <summary>Opacity at the newest (head) end of the trail (0..1).</summary>
    public float StartOpacity { get; init; } = 0.9f;

    /// <summary>Opacity at the oldest (tail) end of the trail (0..1).</summary>
    public float EndOpacity { get; init; } = 0.0f;

    /// <summary>How the ribbon width axis is oriented.</summary>
    public RibbonAlignment Alignment { get; init; } = RibbonAlignment.CameraFacing;

    /// <summary>Fallback surface normal used when <see cref="Alignment"/> is <see cref="RibbonAlignment.CustomAxis"/>.</summary>
    public Vector3 CustomUpAxis { get; init; } = Vector3.UnitY;

    /// <summary>
    /// World-space metres per U texture repeat along the trail.
    /// Zero stretches U from 0 (oldest tail) to 1 (newest head).
    /// </summary>
    public float TextureTileLength { get; init; }

    /// <summary>World-space depth-fade distance in metres for soft particle blending near geometry.</summary>
    public float SoftParticleDistance { get; init; } = 0.2f;

    public static RibbonTrailConfig ProjectileTrail { get; } = new()
    {
        LifetimeSeconds = 0.35f,
        MinPointDistance = 0.08f,
        StartWidth = 0.12f,
        EndWidth = 0.0f,
        StartColor = new Vector3(1.0f, 0.85f, 0.45f),
        EndColor = new Vector3(0.95f, 0.32f, 0.06f),
        StartOpacity = 0.95f,
        EndOpacity = 0.0f,
        Alignment = RibbonAlignment.CameraFacing,
        SoftParticleDistance = 0.15f
    };

    public static RibbonTrailConfig BladeSlash { get; } = new()
    {
        LifetimeSeconds = 0.22f,
        MinPointDistance = 0.04f,
        StartWidth = 0.32f,
        EndWidth = 0.04f,
        StartColor = new Vector3(0.85f, 0.94f, 1.0f),
        EndColor = new Vector3(0.25f, 0.55f, 0.95f),
        StartOpacity = 0.88f,
        EndOpacity = 0.0f,
        Alignment = RibbonAlignment.CustomAxis,
        CustomUpAxis = Vector3.UnitY,
        SoftParticleDistance = 0.1f
    };

    public static RibbonTrailConfig WingtipContrail { get; } = new()
    {
        LifetimeSeconds = 1.6f,
        MinPointDistance = 0.18f,
        StartWidth = 0.09f,
        EndWidth = 0.38f,
        StartColor = new Vector3(0.92f, 0.94f, 0.98f),
        EndColor = new Vector3(0.75f, 0.80f, 0.88f),
        StartOpacity = 0.55f,
        EndOpacity = 0.0f,
        Alignment = RibbonAlignment.CameraFacing,
        SoftParticleDistance = 0.4f
    };

    public static RibbonTrailConfig TireSkid { get; } = new()
    {
        LifetimeSeconds = 6.0f,
        MinPointDistance = 0.12f,
        StartWidth = 0.26f,
        EndWidth = 0.26f,
        StartColor = new Vector3(0.10f, 0.10f, 0.10f),
        EndColor = new Vector3(0.10f, 0.10f, 0.10f),
        StartOpacity = 0.72f,
        EndOpacity = 0.0f,
        Alignment = RibbonAlignment.CustomAxis,
        CustomUpAxis = Vector3.UnitY,
        TextureTileLength = 0.5f,
        SoftParticleDistance = 0.0f
    };
}

/// <summary>
/// Fixed-capacity, zero-allocation ribbon/trail emitter that stores points in a ring buffer, ages and expires
/// points in place, and writes triangle-list strip geometry directly into caller-provided spans.
/// </summary>
public sealed class RibbonTrailSystem
{
    private struct TrailPoint
    {
        public Vector3 Position;
        public Vector3 Axis;
        public float Age;
        public float ArcLength;
    }

    private readonly TrailPoint[] _points;
    private RibbonTrailConfig _config;
    private int _head; // Index of oldest point in ring buffer.
    private int _count;
    private float _totalArcLength;

    public RibbonTrailSystem(in RibbonTrailConfig config, int maxPoints = 64)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPoints, 2);
        _points = new TrailPoint[maxPoints];
        _config = config;
    }

    public int Capacity => _points.Length;
    public int PointCount => _count;
    public bool HasGeometry => _count >= 2;
    public int RequiredVertexCount => _count >= 2 ? _count * 2 : 0;
    public int RequiredIndexCount => _count >= 2 ? (_count - 1) * 6 : 0;

    public RibbonTrailConfig Config
    {
        get => _config;
        set => _config = value;
    }

    public void Clear()
    {
        _head = 0;
        _count = 0;
        _totalArcLength = 0f;
    }

    /// <summary>
    /// Appends a new control point if it is at least <see cref="RibbonTrailConfig.MinPointDistance"/> away from
    /// the most recent point. When at capacity, the oldest point is overwritten in place without allocating.
    /// </summary>
    public bool AddPoint(Vector3 position, Vector3? customAxis = null)
    {
        if (!IsFinite(position))
            return false;

        var axis = customAxis is { } explicitAxis && explicitAxis.LengthSquared() > 1e-6f && IsFinite(explicitAxis)
            ? Vector3.Normalize(explicitAxis)
            : (_config.CustomUpAxis.LengthSquared() > 1e-6f && IsFinite(_config.CustomUpAxis)
                ? Vector3.Normalize(_config.CustomUpAxis)
                : Vector3.UnitY);

        var minDist = MathF.Max(0f, float.IsFinite(_config.MinPointDistance) ? _config.MinPointDistance : 0f);
        if (_count > 0)
        {
            ref readonly var newest = ref _points[SlotIndex(_count - 1)];
            var delta = position - newest.Position;
            var distSq = delta.LengthSquared();
            if (distSq < minDist * minDist)
                return false;
            _totalArcLength += MathF.Sqrt(distSq);
        }
        else
        {
            _totalArcLength = 0f;
        }

        int writeSlot;
        if (_count < _points.Length)
        {
            writeSlot = SlotIndex(_count);
            _count++;
        }
        else
        {
            writeSlot = _head;
            _head = (_head + 1) % _points.Length;
        }

        _points[writeSlot] = new TrailPoint
        {
            Position = position,
            Axis = axis,
            Age = 0f,
            ArcLength = _totalArcLength
        };
        return true;
    }

    /// <summary>Advances all point ages by <paramref name="deltaSeconds"/> and drops expired points from the tail.</summary>
    public void Update(float deltaSeconds)
    {
        if (deltaSeconds <= 0f || !float.IsFinite(deltaSeconds) || _count == 0)
            return;

        var lifetime = EffectiveLifetime();
        for (var i = 0; i < _count; i++)
            _points[SlotIndex(i)].Age += deltaSeconds;

        while (_count > 0 && _points[_head].Age >= lifetime)
        {
            _head = (_head + 1) % _points.Length;
            _count--;
        }

        if (_count == 0)
            _head = 0;
    }

    /// <summary>
    /// Evaluates the interpolated properties of trail point <paramref name="index"/> (0 = oldest tail, <see cref="PointCount"/> - 1 = newest head).
    /// </summary>
    public void EvaluatePoint(
        int index,
        out Vector3 position,
        out float width,
        out Vector3 color,
        out float opacity,
        out float normalizedAge)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _count);

        ref readonly var pt = ref _points[SlotIndex(index)];
        var t = Math.Clamp(pt.Age / EffectiveLifetime(), 0f, 1f);
        position = pt.Position;
        normalizedAge = t;
        width = MathF.Max(0f, Lerp(_config.StartWidth, _config.EndWidth, t));
        color = ClampColor(Vector3.Lerp(_config.StartColor, _config.EndColor, t));
        opacity = Math.Clamp(Lerp(_config.StartOpacity, _config.EndOpacity, t), 0f, 1f);
    }

    /// <summary>
    /// Generates triangle-list ribbon geometry directly into caller-provided spans with zero allocations.
    /// Returns <see langword="false"/> if fewer than two points exist or the destination spans are too small.
    /// </summary>
    public bool BuildGeometry(
        Vector3 cameraPosition,
        Span<MeshVertex> vertices,
        Span<uint> indices,
        out int vertexCount,
        out int indexCount)
    {
        vertexCount = 0;
        indexCount = 0;
        if (_count < 2)
            return false;

        var reqVerts = _count * 2;
        var reqIndices = (_count - 1) * 6;
        if (vertices.Length < reqVerts || indices.Length < reqIndices)
            return false;

        var lifetime = EffectiveLifetime();
        var tileLength = float.IsFinite(_config.TextureTileLength) && _config.TextureTileLength > 1e-4f
            ? _config.TextureTileLength
            : 0f;
        var startArc = _points[_head].ArcLength;
        var invCount = 1f / (_count - 1);

        for (var i = 0; i < _count; i++)
        {
            ref readonly var pt = ref _points[SlotIndex(i)];
            var t = Math.Clamp(pt.Age / lifetime, 0f, 1f);
            var halfWidth = MathF.Max(0f, Lerp(_config.StartWidth, _config.EndWidth, t)) * 0.5f;
            var color = ClampColor(Vector3.Lerp(_config.StartColor, _config.EndColor, t));
            var opacity = Math.Clamp(Lerp(_config.StartOpacity, _config.EndOpacity, t), 0f, 1f);
            // Modulate vertex color by opacity so trails fade smoothly even with an un-textured or additive material.
            var shadedColor = color * opacity;

            Vector3 tangent;
            if (i == 0)
                tangent = _points[SlotIndex(1)].Position - pt.Position;
            else if (i == _count - 1)
                tangent = pt.Position - _points[SlotIndex(i - 1)].Position;
            else
                tangent = _points[SlotIndex(i + 1)].Position - _points[SlotIndex(i - 1)].Position;

            tangent = tangent.LengthSquared() > 1e-8f ? Vector3.Normalize(tangent) : Vector3.UnitZ;

            Vector3 normal;
            if (_config.Alignment == RibbonAlignment.CustomAxis)
            {
                normal = pt.Axis;
            }
            else
            {
                var toCam = cameraPosition - pt.Position;
                normal = toCam.LengthSquared() > 1e-8f ? Vector3.Normalize(toCam) : Vector3.UnitY;
            }

            var side = Vector3.Cross(tangent, normal);
            if (side.LengthSquared() <= 1e-8f)
            {
                var fallback = MathF.Abs(tangent.Y) < 0.95f ? Vector3.UnitY : Vector3.UnitX;
                side = Vector3.Cross(tangent, fallback);
            }
            side = Vector3.Normalize(side);
            normal = Vector3.Normalize(Vector3.Cross(side, tangent));

            var leftPos = pt.Position - side * halfWidth;
            var rightPos = pt.Position + side * halfWidth;
            var u = tileLength > 0f ? (pt.ArcLength - startArc) / tileLength : i * invCount;

            var vBase = i * 2;
            vertices[vBase] = new MeshVertex(
                leftPos.X, leftPos.Y, leftPos.Z,
                shadedColor.X, shadedColor.Y, shadedColor.Z,
                normal.X, normal.Y, normal.Z,
                u, 0f,
                tangent.X, tangent.Y, tangent.Z, 1f);
            vertices[vBase + 1] = new MeshVertex(
                rightPos.X, rightPos.Y, rightPos.Z,
                shadedColor.X, shadedColor.Y, shadedColor.Z,
                normal.X, normal.Y, normal.Z,
                u, 1f,
                tangent.X, tangent.Y, tangent.Z, 1f);
        }

        for (var seg = 0; seg < _count - 1; seg++)
        {
            var v0 = (uint)(seg * 2);
            var v1 = v0 + 1;
            var v2 = v0 + 2;
            var v3 = v0 + 3;
            var iBase = seg * 6;
            indices[iBase] = v0;
            indices[iBase + 1] = v2;
            indices[iBase + 2] = v1;
            indices[iBase + 3] = v1;
            indices[iBase + 4] = v2;
            indices[iBase + 5] = v3;
        }

        vertexCount = reqVerts;
        indexCount = reqIndices;
        return true;
    }

    /// <summary>Creates a double-sided alpha-blended material configured for this ribbon trail.</summary>
    public MeshMaterial CreateTrailMaterial(string name = "VfxRibbonTrail", bool emissive = true) =>
        new(name, 1f, 1f, 1f, 1f, 0f, 0.95f)
        {
            AlphaMode = MaterialAlphaMode.Blend,
            ShaderPreset = emissive ? MaterialShaderPreset.UnlitEmissive : MaterialShaderPreset.StandardPbr,
            DoubleSided = true,
            SoftParticleDistance = MathF.Max(0f, float.IsFinite(_config.SoftParticleDistance) ? _config.SoftParticleDistance : 0f),
            EmissiveRed = emissive ? 1f : 0f,
            EmissiveGreen = emissive ? 1f : 0f,
            EmissiveBlue = emissive ? 1f : 0f
        };

    /// <summary>Creates a smooth cross-section and tail-fading RGBA texture for ribbon trails.</summary>
    public static (RgbaTextureImage Image, MeshTexture Texture) CreateSoftRibbonTexture(int width = 64, int height = 32)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 4);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 4);

        var pixels = new byte[width * height * 4];
        var invW = 1f / (width - 1);
        var invH = 1f / (height - 1);
        for (var y = 0; y < height; y++)
        {
            var v = y * invH;
            var edge = 1f - MathF.Abs(v * 2f - 1f);
            var acrossAlpha = edge * edge * (3f - 2f * edge);
            for (var x = 0; x < width; x++)
            {
                var u = x * invW;
                var tailFade = u * u * (3f - 2f * u);
                var alpha = (byte)Math.Clamp(MathF.Round(acrossAlpha * tailFade * 255f), 0f, 255f);
                var idx = (y * width + x) * 4;
                pixels[idx] = 255;
                pixels[idx + 1] = 255;
                pixels[idx + 2] = 255;
                pixels[idx + 3] = alpha;
            }
        }

        var image = new RgbaTextureImage(width, height, pixels, TextureColorSpace.Srgb);
        var texture = new MeshTexture(0, new MeshSampler(
            TextureAddressMode.ClampToEdge, TextureAddressMode.ClampToEdge,
            TextureFilter.Linear, TextureFilter.Linear));
        return (image, texture);
    }

    private int SlotIndex(int logicalIndex) => (_head + logicalIndex) % _points.Length;

    private float EffectiveLifetime() =>
        float.IsFinite(_config.LifetimeSeconds) && _config.LifetimeSeconds > 1e-3f ? _config.LifetimeSeconds : 0.5f;

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static Vector3 ClampColor(Vector3 c) =>
        new(Math.Clamp(c.X, 0f, 1f), Math.Clamp(c.Y, 0f, 1f), Math.Clamp(c.Z, 0f, 1f));

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
