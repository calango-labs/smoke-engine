using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Configuration for the optional compute-backed GPU particle simulation pass.
/// Allocated on the GPU only when enabled on a renderer.
/// </summary>
public sealed record GpuParticleSystemDescription
{
    public const int MaxSupportedParticles = 1_048_576;

    /// <summary>Maximum number of live particles allocated in the GPU simulation buffer.</summary>
    public int MaxParticles { get; init; } = 16_384;

    /// <summary>World-space emitter origin in metres.</summary>
    public Vector3 Origin { get; init; }

    /// <summary>Primary emission direction (normalized during simulation).</summary>
    public Vector3 BaseDirection { get; init; } = Vector3.UnitY;

    /// <summary>Half-angle emission cone in radians (0..pi).</summary>
    public float SpreadRadians { get; init; } = 0.65f;

    /// <summary>World-space emission sphere radius in metres.</summary>
    public float SpawnRadius { get; init; } = 0.5f;

    public float MinSpeed { get; init; } = 1.0f;
    public float MaxSpeed { get; init; } = 4.0f;
    public float MinLifetimeSeconds { get; init; } = 0.8f;
    public float MaxLifetimeSeconds { get; init; } = 2.0f;
    public Vector3 Gravity { get; init; } = new(0f, -4.5f, 0f);
    public float Drag { get; init; } = 0.45f;
    public float StartScale { get; init; } = 0.10f;
    public float EndScale { get; init; } = 0.35f;
    public Vector3 StartColor { get; init; } = new(1.0f, 0.72f, 0.28f);
    public Vector3 EndColor { get; init; } = new(0.55f, 0.18f, 0.04f);
    public float StartOpacity { get; init; } = 0.90f;
    public float EndOpacity { get; init; } = 0.0f;

    /// <summary>Continuous ambient emission rate in particles per second (0 for burst-only systems).</summary>
    public float EmitRatePerSecond { get; init; } = 512f;

    /// <summary>World-space depth-fade distance in metres for soft particle blending against opaque geometry.</summary>
    public float SoftParticleDistance { get; init; } = 0.35f;

    /// <summary>Optional flipbook atlas animation evaluated per particle in the GPU particle shader.</summary>
    public ParticleFlipbookConfig Flipbook { get; init; }

    /// <summary>When true, uses additive blending (SrcAlpha + One); otherwise uses standard alpha blending.</summary>
    public bool Additive { get; init; }

    /// <summary>Deterministic RNG seed for GPU particle spawning.</summary>
    public uint Seed { get; init; } = 0x5EED_C0DEu;

    public static GpuParticleSystemDescription AmbientEmbers { get; } = new()
    {
        MaxParticles = 16_384,
        BaseDirection = Vector3.UnitY,
        SpreadRadians = 0.75f,
        SpawnRadius = 4.0f,
        MinSpeed = 0.8f,
        MaxSpeed = 2.4f,
        MinLifetimeSeconds = 1.2f,
        MaxLifetimeSeconds = 3.2f,
        Gravity = new Vector3(0.35f, 0.9f, 0.15f),
        Drag = 0.4f,
        StartScale = 0.07f,
        EndScale = 0.02f,
        StartColor = new Vector3(1.0f, 0.65f, 0.16f),
        EndColor = new Vector3(0.85f, 0.16f, 0.02f),
        StartOpacity = 0.95f,
        EndOpacity = 0.0f,
        EmitRatePerSecond = 800f,
        SoftParticleDistance = 0.25f,
        Additive = true
    };

    public static GpuParticleSystemDescription DustMotes { get; } = new()
    {
        MaxParticles = 8_192,
        BaseDirection = Vector3.UnitY,
        SpreadRadians = MathF.PI,
        SpawnRadius = 10.0f,
        MinSpeed = 0.05f,
        MaxSpeed = 0.25f,
        MinLifetimeSeconds = 3.0f,
        MaxLifetimeSeconds = 6.5f,
        Gravity = new Vector3(0.06f, 0.02f, -0.04f),
        Drag = 0.25f,
        StartScale = 0.05f,
        EndScale = 0.09f,
        StartColor = new Vector3(0.95f, 0.90f, 0.78f),
        EndColor = new Vector3(0.75f, 0.72f, 0.64f),
        StartOpacity = 0.45f,
        EndOpacity = 0.0f,
        EmitRatePerSecond = 450f,
        SoftParticleDistance = 0.5f,
        Additive = false
    };

    /// <summary>Validates all configuration parameters before allocating GPU resources.</summary>
    public void Validate()
    {
        if (MaxParticles is < 1 or > MaxSupportedParticles)
            throw new ArgumentOutOfRangeException(nameof(MaxParticles), MaxParticles,
                $"MaxParticles must be in [1, {MaxSupportedParticles}].");
        ValidateFinite(Origin, nameof(Origin));
        ValidateFinite(BaseDirection, nameof(BaseDirection));
        ValidateFinite(Gravity, nameof(Gravity));
        ValidateFinite(StartColor, nameof(StartColor));
        ValidateFinite(EndColor, nameof(EndColor));
        ValidateNonNegative(SpreadRadians, nameof(SpreadRadians));
        ValidateNonNegative(SpawnRadius, nameof(SpawnRadius));
        ValidateNonNegative(MinSpeed, nameof(MinSpeed));
        ValidateNonNegative(MaxSpeed, nameof(MaxSpeed));
        ValidatePositive(MinLifetimeSeconds, nameof(MinLifetimeSeconds));
        ValidatePositive(MaxLifetimeSeconds, nameof(MaxLifetimeSeconds));
        ValidateNonNegative(Drag, nameof(Drag));
        ValidatePositive(StartScale, nameof(StartScale));
        ValidateNonNegative(EndScale, nameof(EndScale));
        ValidateNonNegative(EmitRatePerSecond, nameof(EmitRatePerSecond));
        ValidateNonNegative(SoftParticleDistance, nameof(SoftParticleDistance));
        if (!float.IsFinite(StartOpacity) || StartOpacity is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(StartOpacity), StartOpacity, "StartOpacity must be in [0, 1].");
        if (!float.IsFinite(EndOpacity) || EndOpacity is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(EndOpacity), EndOpacity, "EndOpacity must be in [0, 1].");
    }

    private static void ValidateFinite(Vector3 value, string name)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z))
            throw new ArgumentOutOfRangeException(name, value, $"{name} must contain finite components.");
    }

    private static void ValidateNonNegative(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0f)
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be finite and non-negative.");
    }

    private static void ValidatePositive(float value, string name)
    {
        if (!float.IsFinite(value) || value <= 0f)
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be finite and positive.");
    }
}

/// <summary>An immediate burst emitted into an active GPU particle simulation.</summary>
public readonly record struct GpuParticleBurst(
    Vector3 Origin,
    int Count,
    float SpeedScale = 1f,
    float ScaleMultiplier = 1f);
