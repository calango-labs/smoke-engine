using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Evaluated flipbook atlas sample for a single particle at a point in its lifetime.</summary>
public readonly record struct FlipbookFrameSample(
    int FrameIndex,
    int NextFrameIndex,
    float BlendFactor,
    Vector4 CurrentUvRect,
    Vector4 NextUvRect,
    uint PackedGpuFrame)
{
    /// <summary>Transforms a normalized quad UV in <c>[0, 1]</c> into the current atlas cell UV.</summary>
    public Vector2 TransformUv(Vector2 uv) =>
        new(CurrentUvRect.X + uv.X * CurrentUvRect.Z, CurrentUvRect.Y + uv.Y * CurrentUvRect.W);

    /// <summary>Transforms a normalized quad UV in <c>[0, 1]</c> into the next atlas cell UV for cross-fading.</summary>
    public Vector2 TransformNextUv(Vector2 uv) =>
        new(NextUvRect.X + uv.X * NextUvRect.Z, NextUvRect.Y + uv.Y * NextUvRect.W);
}

/// <summary>Grid layout and playback settings for flipbook texture atlas animation on particles.</summary>
public readonly record struct ParticleFlipbookConfig
{
    public const int MaxGridDimension = 16;

    public ParticleFlipbookConfig() { }

    /// <summary>Number of horizontal cells in the texture atlas (1..16).</summary>
    public int Columns { get; init; } = 1;

    /// <summary>Number of vertical cells in the texture atlas (1..16).</summary>
    public int Rows { get; init; } = 1;

    /// <summary>Total active frames in the atlas; 0 or negative uses <c>Columns * Rows</c>.</summary>
    public int FrameCount { get; init; }

    /// <summary>Playback rate in frames per second; 0 maps the full frame sequence across the particle's lifetime.</summary>
    public float FramesPerSecond { get; init; }

    /// <summary>Whether playback wraps around when <see cref="FramesPerSecond"/> advances past the last frame.</summary>
    public bool Loop { get; init; }

    /// <summary>Whether consecutive flipbook frames cross-fade smoothly in the shader.</summary>
    public bool BlendFrames { get; init; } = true;

    /// <summary>Randomizes the starting frame per emitted particle.</summary>
    public bool RandomStartFrame { get; init; }

    /// <summary>True when the atlas defines more than a single cell.</summary>
    public bool IsEnabled => ClampedColumns > 1 || ClampedRows > 1;

    public int ClampedColumns => Math.Clamp(Columns, 1, MaxGridDimension);
    public int ClampedRows => Math.Clamp(Rows, 1, MaxGridDimension);

    /// <summary>Effective number of frames clamped to <c>[1, ClampedColumns * ClampedRows]</c>.</summary>
    public int EffectiveFrameCount
    {
        get
        {
            var maxFrames = ClampedColumns * ClampedRows;
            return FrameCount > 0 ? Math.Min(FrameCount, maxFrames) : maxFrames;
        }
    }

    /// <summary>Evaluates the current frame, next frame, blend factor, UV rects, and packed GPU word.</summary>
    public FlipbookFrameSample Evaluate(float ageSeconds, float lifetimeSeconds, float startFrameOffset = 0f)
    {
        var cols = ClampedColumns;
        var rows = ClampedRows;
        var frameCount = EffectiveFrameCount;
        if (cols == 1 && rows == 1)
        {
            var full = new Vector4(0f, 0f, 1f, 1f);
            return new FlipbookFrameSample(0, 0, 0f, full, full, 0u);
        }

        var safeAge = float.IsFinite(ageSeconds) ? MathF.Max(0f, ageSeconds) : 0f;
        var safeLife = float.IsFinite(lifetimeSeconds) && lifetimeSeconds > 1e-5f ? lifetimeSeconds : 1f;
        var start = float.IsFinite(startFrameOffset) ? MathF.Max(0f, startFrameOffset) : 0f;

        float rawFrame;
        if (FramesPerSecond > 0f && float.IsFinite(FramesPerSecond))
        {
            rawFrame = start + safeAge * FramesPerSecond;
            if (Loop)
            {
                rawFrame %= frameCount;
                if (rawFrame < 0f)
                    rawFrame += frameCount;
            }
            else
            {
                rawFrame = Math.Clamp(rawFrame, 0f, frameCount - 1f);
            }
        }
        else
        {
            var t = Math.Clamp(safeAge / safeLife, 0f, 1f);
            rawFrame = start + t * (frameCount - 1);
            if (Loop)
            {
                rawFrame %= frameCount;
                if (rawFrame < 0f)
                    rawFrame += frameCount;
            }
            else
            {
                rawFrame = Math.Clamp(rawFrame, 0f, frameCount - 1f);
            }
        }

        var frameIndex = Math.Clamp((int)MathF.Floor(rawFrame), 0, frameCount - 1);
        var frac = Math.Clamp(rawFrame - frameIndex, 0f, 1f);
        var nextFrame = frameIndex + 1;
        if (nextFrame >= frameCount)
            nextFrame = Loop ? 0 : frameCount - 1;

        var blend = BlendFrames && nextFrame != frameIndex ? frac : 0f;
        var currentRect = ComputeUvRect(cols, rows, frameIndex);
        var nextRect = ComputeUvRect(cols, rows, nextFrame);
        var packed = PackFrame(cols, rows, frameIndex, nextFrame, blend);
        return new FlipbookFrameSample(frameIndex, nextFrame, blend, currentRect, nextRect, packed);
    }

    /// <summary>Computes <c>(uMin, vMin, uScale, vScale)</c> for a cell index in row-major order.</summary>
    public static Vector4 ComputeUvRect(int columns, int rows, int frameIndex)
    {
        var cols = Math.Clamp(columns, 1, MaxGridDimension);
        var r = Math.Clamp(rows, 1, MaxGridDimension);
        var maxIndex = cols * r - 1;
        var idx = Math.Clamp(frameIndex, 0, maxIndex);
        var col = idx % cols;
        var row = idx / cols;
        var uScale = 1f / cols;
        var vScale = 1f / r;
        return new Vector4(col * uScale, row * vScale, uScale, vScale);
    }

    /// <summary>
    /// Packs grid dimensions (1..16), current frame (0..255), next frame (0..255), and blend factor (0..1) into one 32-bit word.
    /// Returns 0 for a 1x1 grid so the GPU shader skips flipbook evaluation with zero overhead.
    /// </summary>
    public static uint PackFrame(int columns, int rows, int frameIndex, int nextFrameIndex, float blendFactor)
    {
        var cols = Math.Clamp(columns, 1, MaxGridDimension);
        var r = Math.Clamp(rows, 1, MaxGridDimension);
        if (cols == 1 && r == 1)
            return 0u;

        var maxFrame = cols * r - 1;
        var a = (uint)Math.Clamp(frameIndex, 0, maxFrame);
        var b = (uint)Math.Clamp(nextFrameIndex, 0, maxFrame);
        var blend = (uint)MathF.Round(Math.Clamp(blendFactor, 0f, 1f) * 255f);
        return ((uint)(cols - 1) & 0xFu)
            | (((uint)(r - 1) & 0xFu) << 4)
            | ((a & 0xFFu) << 8)
            | ((b & 0xFFu) << 16)
            | ((blend & 0xFFu) << 24);
    }

    /// <summary>Unpacks a 32-bit flipbook word created by <see cref="PackFrame"/>.</summary>
    public static bool UnpackFrame(uint packed, out int columns, out int rows, out int frameIndex, out int nextFrameIndex, out float blendFactor)
    {
        if (packed == 0u)
        {
            columns = 1;
            rows = 1;
            frameIndex = 0;
            nextFrameIndex = 0;
            blendFactor = 0f;
            return false;
        }

        columns = (int)(packed & 0xFu) + 1;
        rows = (int)((packed >> 4) & 0xFu) + 1;
        frameIndex = (int)((packed >> 8) & 0xFFu);
        nextFrameIndex = (int)((packed >> 16) & 0xFFu);
        blendFactor = ((packed >> 24) & 0xFFu) * (1f / 255f);
        return true;
    }
}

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

    /// <summary>Optional flipbook texture atlas animation configuration for emitted particles.</summary>
    public ParticleFlipbookConfig Flipbook { get; init; }

    /// <summary>
    /// Recommended world-space depth-fade distance in metres for soft particle materials created for this emitter.
    /// Zero disables depth-buffer softening.
    /// </summary>
    public float SoftParticleDistance { get; init; }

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
        FaceCamera = true,
        SoftParticleDistance = 0.45f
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
        FaceCamera = true,
        SoftParticleDistance = 0.65f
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
        FaceCamera = true,
        SoftParticleDistance = 0.25f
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
        public float StartFrameOffset;
        public ParticleFlipbookConfig Flipbook;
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
        var startFrameOffset = config.Flipbook.IsEnabled && config.Flipbook.RandomStartFrame
            ? NextFloat01() * config.Flipbook.EffectiveFrameCount
            : 0f;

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
            StartFrameOffset = startFrameOffset,
            Flipbook = config.Flipbook,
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
            var flipbookFrame = p.Flipbook.IsEnabled
                ? p.Flipbook.Evaluate(p.Age, p.Lifetime, p.StartFrameOffset).PackedGpuFrame
                : 0u;

            output[i] = new ViewportMeshInstance(p.Position, orientation, new Vector3(scale))
            {
                Tint = color,
                Opacity = opacity,
                Visible = opacity > 1e-3f,
                CastsShadow = false,
                FlipbookFrame = flipbookFrame
            };
        }

        for (var i = count; i < output.Length; i++)
            output[i] = new ViewportMeshInstance(Vector3.Zero, Quaternion.Identity, Vector3.One) { Visible = false, CastsShadow = false };

        return count;
    }

    /// <summary>Creates a unit alpha-blended billboard quad mesh in the XY plane facing +Z.</summary>
    public static MeshData CreateBillboardQuadMesh(string name = "VfxBillboardQuad", bool emissive = false)
        => CreateBillboardQuadMesh(0f, name, emissive);

    public static MeshData CreateBillboardQuadMesh(float softParticleDistance, string name = "VfxBillboardQuad", bool emissive = false)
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
            SoftParticleDistance = MathF.Max(0f, float.IsFinite(softParticleDistance) ? softParticleDistance : 0f),
            EmissiveRed = emissive ? 1f : 0f,
            EmissiveGreen = emissive ? 1f : 0f,
            EmissiveBlue = emissive ? 1f : 0f
        };
        return MeshData.CreateFromOwnedArrays(name, vertices, indices, [new MeshPrimitive(0, 6, 0)], [material]);
    }

    /// <summary>Creates a multi-lobe organic billowy alpha-blended billboard quad mesh with an embedded RGBA cloud-puff texture.</summary>
    public static (MeshData Mesh, RgbaTextureImage[] Images, MeshTexture[] Textures) CreateSoftBillboardQuadMesh(
        string name = "VfxSoftBillboardQuad", bool emissive = false, int size = 64)
        => CreateSoftBillboardQuadMesh(0f, name, emissive, size);

    public static (MeshData Mesh, RgbaTextureImage[] Images, MeshTexture[] Textures) CreateSoftBillboardQuadMesh(float softParticleDistance,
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
            SoftParticleDistance = MathF.Max(0f, float.IsFinite(softParticleDistance) ? softParticleDistance : 0f),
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
