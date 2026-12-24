using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Emission and simulation parameters for a zero-allocation <see cref="ParticleSystem"/>.</summary>
public readonly record struct ParticleEmitterConfig
{
    public ParticleEmitterConfig() { }

    public float MinLifetimeSeconds { get; init; } = 0.6f;
    public float MaxLifetimeSeconds { get; init; } = 1.4f;
    public float MinSpeed { get; init; } = 0.5f;
    public float MaxSpeed { get; init; } = 2.0f;
    public float SpreadRadians { get; init; } = 0.45f;
    public float SpawnRadius { get; init; } = 0.1f;
    public Vector3 BaseDirection { get; init; } = Vector3.UnitY;
    public Vector3 Gravity { get; init; } = new(0f, -2.5f, 0f);
    public float Drag { get; init; } = 0.8f;
    public float StartScale { get; init; } = 0.25f;
    public float EndScale { get; init; } = 0.85f;
    public Vector3 StartColor { get; init; } = new(0.85f, 0.82f, 0.78f);
    public Vector3 EndColor { get; init; } = new(0.35f, 0.34f, 0.33f);
    public float StartOpacity { get; init; } = 0.75f;
    public float EndOpacity { get; init; }
    public bool FaceCamera { get; init; } = true;

    public static ParticleEmitterConfig SmokePlume { get; } = new()
    {
        MinLifetimeSeconds = 1.6f,
        MaxLifetimeSeconds = 2.8f,
        MinSpeed = 0.45f,
        MaxSpeed = 1.15f,
        SpreadRadians = 0.35f,
        SpawnRadius = 0.22f,
        BaseDirection = Vector3.UnitY,
        Gravity = new Vector3(0.18f, 0.35f, 0.08f),
        Drag = 0.55f,
        StartScale = 0.35f,
        EndScale = 1.45f,
        StartColor = new Vector3(0.42f, 0.40f, 0.38f),
        EndColor = new Vector3(0.22f, 0.22f, 0.22f),
        StartOpacity = 0.68f,
        EndOpacity = 0f,
        FaceCamera = true
    };

    public static ParticleEmitterConfig FireEmbers { get; } = new()
    {
        MinLifetimeSeconds = 0.55f,
        MaxLifetimeSeconds = 1.35f,
        MinSpeed = 0.9f,
        MaxSpeed = 2.6f,
        SpreadRadians = 0.65f,
        SpawnRadius = 0.35f,
        BaseDirection = Vector3.UnitY,
        Gravity = new Vector3(0.25f, 1.2f, 0.1f),
        Drag = 1.2f,
        StartScale = 0.09f,
        EndScale = 0.02f,
        StartColor = new Vector3(1.0f, 0.62f, 0.14f),
        EndColor = new Vector3(0.85f, 0.16f, 0.02f),
        StartOpacity = 0.95f,
        EndOpacity = 0f,
        FaceCamera = true
    };

    public static ParticleEmitterConfig DriftingMist { get; } = new()
    {
        MinLifetimeSeconds = 2.2f,
        MaxLifetimeSeconds = 4.0f,
        MinSpeed = 0.15f,
        MaxSpeed = 0.45f,
        SpreadRadians = 1.2f,
        SpawnRadius = 0.9f,
        BaseDirection = Vector3.UnitY,
        Gravity = new Vector3(0.08f, 0.04f, -0.05f),
        Drag = 0.6f,
        StartScale = 0.30f,
        EndScale = 0.95f,
        StartColor = new Vector3(0.56f, 0.64f, 0.26f),
        EndColor = new Vector3(0.32f, 0.38f, 0.16f),
        StartOpacity = 0.52f,
        EndOpacity = 0f,
        FaceCamera = true
    };

    public static ParticleEmitterConfig DustImpact { get; } = new()
    {
        MinLifetimeSeconds = 0.25f,
        MaxLifetimeSeconds = 0.55f,
        MinSpeed = 1.4f,
        MaxSpeed = 3.8f,
        SpreadRadians = 0.85f,
        SpawnRadius = 0.05f,
        BaseDirection = Vector3.UnitY,
        Gravity = new Vector3(0f, -6.5f, 0f),
        Drag = 2.4f,
        StartScale = 0.12f,
        EndScale = 0.36f,
        StartColor = new Vector3(0.62f, 0.52f, 0.40f),
        EndColor = new Vector3(0.45f, 0.38f, 0.30f),
        StartOpacity = 0.78f,
        EndOpacity = 0f,
        FaceCamera = true
    };
}

/// <summary>
/// Fixed-capacity, deterministic, zero-allocation particle simulator that outputs <see cref="ViewportMeshInstance"/>
/// poses ready for GPU-instanced rendering with <see cref="MaterialAlphaMode.Blend"/>.
/// </summary>
public sealed class ParticleSystem
{
    private struct Particle
    {
        public Vector3 Position;
        public Vector3 Velocity;
        public Vector3 Gravity;
        public Vector3 StartColor;
        public Vector3 EndColor;
        public float Age;
        public float Lifetime;
        public float Drag;
        public float StartScale;
        public float EndScale;
        public float StartOpacity;
        public float EndOpacity;
        public float Roll;
        public bool FaceCamera;
    }

    private readonly Particle[] _particles;
    private int _activeCount;
    private uint _rngState;

    public ParticleSystem(int capacity = 256, uint seed = 0x5EED_CAFEu)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _particles = new Particle[capacity];
        _rngState = seed == 0 ? 1u : seed;
    }

    public int Capacity => _particles.Length;
    public int ActiveCount => _activeCount;

    public void Clear() => _activeCount = 0;

    /// <summary>Emits a single particle at <paramref name="origin"/> without allocating.</summary>
    public bool Emit(Vector3 origin, in ParticleEmitterConfig config)
    {
        if (_activeCount >= _particles.Length)
            return false;

        var dir = config.BaseDirection.LengthSquared() > 1e-6f
            ? Vector3.Normalize(config.BaseDirection)
            : Vector3.UnitY;

        var spreadDir = SampleConeDirection(dir, Math.Clamp(config.SpreadRadians, 0f, MathF.PI));
        var speed = Lerp(config.MinSpeed, MathF.Max(config.MinSpeed, config.MaxSpeed), NextFloat01());
        var lifetime = MathF.Max(0.02f, Lerp(config.MinLifetimeSeconds, MathF.Max(config.MinLifetimeSeconds, config.MaxLifetimeSeconds), NextFloat01()));
        var offset = config.SpawnRadius > 0f
            ? new Vector3(NextFloat01() * 2f - 1f, NextFloat01() * 2f - 1f, NextFloat01() * 2f - 1f) * (config.SpawnRadius * 0.57735f)
            : Vector3.Zero;

        _particles[_activeCount++] = new Particle
        {
            Position = origin + offset,
            Velocity = spreadDir * speed,
            Gravity = config.Gravity,
            StartColor = ClampColor(config.StartColor),
            EndColor = ClampColor(config.EndColor),
            Age = 0f,
            Lifetime = lifetime,
            Drag = MathF.Max(0f, config.Drag),
            StartScale = MathF.Max(1e-3f, config.StartScale),
            EndScale = MathF.Max(1e-3f, config.EndScale),
            StartOpacity = Math.Clamp(config.StartOpacity, 0f, 1f),
            EndOpacity = Math.Clamp(config.EndOpacity, 0f, 1f),
            Roll = NextFloat01() * MathF.Tau,
            FaceCamera = config.FaceCamera
        };
        return true;
    }

    /// <summary>Emits up to <paramref name="count"/> particles in one burst without allocating.</summary>
    public int EmitBurst(Vector3 origin, in ParticleEmitterConfig config, int count)
    {
        var emitted = 0;
        for (var i = 0; i < count; i++)
        {
            if (!Emit(origin, in config))
                break;
            emitted++;
        }
        return emitted;
    }

    /// <summary>Advances all active particles by <paramref name="deltaSeconds"/> and compacts expired entries in place.</summary>
    public void Update(float deltaSeconds)
    {
        if (deltaSeconds <= 0f || !float.IsFinite(deltaSeconds))
            return;

        var i = 0;
        while (i < _activeCount)
        {
            ref var p = ref _particles[i];
            p.Age += deltaSeconds;
            if (p.Age >= p.Lifetime)
            {
                _particles[i] = _particles[--_activeCount];
                continue;
            }

            var damping = MathF.Exp(-p.Drag * deltaSeconds);
            p.Velocity = p.Velocity * damping + p.Gravity * deltaSeconds;
            p.Position += p.Velocity * deltaSeconds;
            i++;
        }
    }

    /// <summary>
    /// Writes GPU instances for all active particles into <paramref name="output"/> and marks remaining slots invisible.
    /// Returns the number of visible particle instances written.
    /// </summary>
    public int BuildInstances(Vector3 cameraPosition, Span<ViewportMeshInstance> output)
    {
        var count = Math.Min(_activeCount, output.Length);
        for (var i = 0; i < count; i++)
        {
            ref readonly var p = ref _particles[i];
            var t = Math.Clamp(p.Age / p.Lifetime, 0f, 1f);
            var scale = Lerp(p.StartScale, p.EndScale, t);
            var color = Vector3.Lerp(p.StartColor, p.EndColor, t);
            var opacity = Lerp(p.StartOpacity, p.EndOpacity, t);
            var orientation = p.FaceCamera
                ? ComputeBillboardOrientation(p.Position, cameraPosition, p.Roll)
                : Quaternion.CreateFromAxisAngle(Vector3.UnitZ, p.Roll);

            output[i] = new ViewportMeshInstance(p.Position, orientation, new Vector3(scale))
            {
                Tint = color,
                Opacity = opacity,
                Visible = opacity > 1e-3f,
                CastsShadow = false
            };
        }

        for (var i = count; i < output.Length; i++)
            output[i] = new ViewportMeshInstance(Vector3.Zero, Quaternion.Identity, Vector3.One) { Visible = false, CastsShadow = false };

        return count;
    }

    /// <summary>Creates a unit alpha-blended billboard quad mesh in the XY plane facing +Z.</summary>
    public static MeshData CreateBillboardQuadMesh(string name = "VfxBillboardQuad", bool emissive = false)
    {
        MeshVertex[] vertices =
        [
            new(-0.5f, -0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 0f, 1f),
            new( 0.5f, -0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 1f, 1f),
            new( 0.5f,  0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 1f, 0f),
            new(-0.5f,  0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 0f, 0f)
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        var material = new MeshMaterial(name, 1f, 1f, 1f, 1f, 0f, 0.95f)
        {
            AlphaMode = MaterialAlphaMode.Blend,
            DoubleSided = true,
            EmissiveRed = emissive ? 1f : 0f,
            EmissiveGreen = emissive ? 1f : 0f,
            EmissiveBlue = emissive ? 1f : 0f
        };
        return MeshData.CreateFromOwnedArrays(name, vertices, indices, [new MeshPrimitive(0, 6, 0)], [material]);
    }

    /// <summary>Creates a multi-lobe organic billowy alpha-blended billboard quad mesh with an embedded RGBA cloud-puff texture.</summary>
    public static (MeshData Mesh, RgbaTextureImage[] Images, MeshTexture[] Textures) CreateSoftBillboardQuadMesh(
        string name = "VfxSoftBillboardQuad", bool emissive = false, int size = 64)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 4);
        ReadOnlySpan<(float X, float Y, float R, float W)> lobes =
        [
            ( 0.00f,  0.04f, 0.76f, 0.72f),
            (-0.30f, -0.06f, 0.60f, 0.58f),
            ( 0.32f, -0.08f, 0.58f, 0.56f),
            (-0.16f,  0.30f, 0.54f, 0.52f),
            ( 0.22f,  0.26f, 0.52f, 0.48f),
            ( 0.02f, -0.30f, 0.54f, 0.46f)
        ];
        var pixels = new byte[size * size * 4];
        var inv = 2f / (size - 1);
        for (var y = 0; y < size; y++)
        {
            var py = y * inv - 1f;
            var shade = (byte)Math.Clamp(MathF.Round((0.78f + 0.22f * Math.Clamp((1f - py) * 0.5f, 0f, 1f)) * 255f), 0f, 255f);
            for (var x = 0; x < size; x++)
            {
                var px = x * inv - 1f;
                var outerFade = Math.Clamp((1f - MathF.Sqrt(px * px + py * py)) * 3.2f, 0f, 1f);
                var density = 0f;
                for (var l = 0; l < lobes.Length; l++)
                {
                    var dx = px - lobes[l].X;
                    var dy = py - lobes[l].Y;
                    var d = MathF.Sqrt(dx * dx + dy * dy) / lobes[l].R;
                    if (d >= 1f)
                        continue;
                    var t = 1f - d;
                    var puff = t * t * (3f - 2f * t) * lobes[l].W;
                    density = 1f - (1f - density) * (1f - puff);
                }

                var n1 = 0.5f + 0.5f * MathF.Sin(px * 4.8f + MathF.Cos(py * 3.9f) * 1.6f);
                var n2 = 0.5f + 0.5f * MathF.Cos(py * 8.2f - MathF.Sin(px * 7.4f) * 1.4f);
                var wisp = 0.72f + 0.20f * n1 + 0.14f * n2;
                var alpha = (byte)Math.Clamp(MathF.Round(density * wisp * outerFade * 255f), 0f, 255f);
                var i = (y * size + x) * 4;
                pixels[i] = shade;
                pixels[i + 1] = shade;
                pixels[i + 2] = shade;
                pixels[i + 3] = alpha;
            }
        }

        MeshVertex[] vertices =
        [
            new(-0.5f, -0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 0f, 1f),
            new( 0.5f, -0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 1f, 1f),
            new( 0.5f,  0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 1f, 0f),
            new(-0.5f,  0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 0f, 0f)
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        var material = new MeshMaterial(name, 1f, 1f, 1f, 1f, 0f, 0.95f)
        {
            AlphaMode = MaterialAlphaMode.Blend,
            DoubleSided = true,
            BaseColorTextureIndex = 0,
            EmissiveRed = emissive ? 0.12f : 0f,
            EmissiveGreen = emissive ? 0.12f : 0f,
            EmissiveBlue = emissive ? 0.12f : 0f
        };
        var mesh = MeshData.CreateFromOwnedArrays(name, vertices, indices, [new MeshPrimitive(0, 6, 0)], [material]);
        var images = new[] { new RgbaTextureImage(size, size, pixels, TextureColorSpace.Srgb) };
        var textures = new[]
        {
            new MeshTexture(0, new MeshSampler(
                TextureAddressMode.ClampToEdge, TextureAddressMode.ClampToEdge,
                TextureFilter.Linear, TextureFilter.Linear))
        };
        return (mesh, images, textures);
    }

    private Vector3 SampleConeDirection(Vector3 axis, float maxAngle)
    {
        if (maxAngle <= 1e-4f)
            return axis;

        var cosMax = MathF.Cos(maxAngle);
        var cosTheta = Lerp(cosMax, 1f, NextFloat01());
        var sinTheta = MathF.Sqrt(MathF.Max(0f, 1f - cosTheta * cosTheta));
        var phi = NextFloat01() * MathF.Tau;

        var tangentRef = MathF.Abs(axis.Y) < 0.95f ? Vector3.UnitY : Vector3.UnitX;
        var tangent = Vector3.Normalize(Vector3.Cross(tangentRef, axis));
        var bitangent = Vector3.Cross(axis, tangent);

        return Vector3.Normalize(
            tangent * (sinTheta * MathF.Cos(phi)) +
            bitangent * (sinTheta * MathF.Sin(phi)) +
            axis * cosTheta);
    }

    private static Quaternion ComputeBillboardOrientation(Vector3 position, Vector3 cameraPosition, float rollRadians)
    {
        var toCam = cameraPosition - position;
        if (toCam.LengthSquared() < 1e-6f)
            return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, rollRadians);

        var forward = Vector3.Normalize(toCam);
        var upRef = MathF.Abs(forward.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitZ;
        var right = Vector3.Normalize(Vector3.Cross(upRef, forward));
        var up = Vector3.Cross(forward, right);

        var basis = new Matrix4x4(
            right.X, right.Y, right.Z, 0f,
            up.X, up.Y, up.Z, 0f,
            forward.X, forward.Y, forward.Z, 0f,
            0f, 0f, 0f, 1f);
        var look = Quaternion.CreateFromRotationMatrix(basis);
        return Quaternion.Normalize(look * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, rollRadians));
    }

    private float NextFloat01()
    {
        var x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return (x & 0x00FF_FFFFu) * (1f / 16_777_216f);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static Vector3 ClampColor(Vector3 c) =>
        new(Math.Clamp(c.X, 0f, 1f), Math.Clamp(c.Y, 0f, 1f), Math.Clamp(c.Z, 0f, 1f));
}
