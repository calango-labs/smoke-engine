using Smoke.Extensions;

namespace Smoke.Combat;

/// <summary>Ammunition propellant/projectile formulation affecting damage, barrel wear, smoke, acoustics, and stagger.</summary>
public enum BallisticLoadKind : byte
{
    Standard = 0,
    BlackPowder = 1,
    RockSalt = 2,
    CastSlug = 3
}

/// <summary>Immutable gameplay multipliers for one firearm propellant/projectile formulation.</summary>
public readonly record struct BallisticLoadModifier
{
    public BallisticLoadModifier(
        float damageMultiplier,
        float wearMultiplier,
        float smokeIntensity01,
        float acousticMultiplier,
        float staggerMultiplier)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(damageMultiplier);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(wearMultiplier);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(smokeIntensity01);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(acousticMultiplier);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(staggerMultiplier);

        DamageMultiplier = damageMultiplier;
        WearMultiplier = wearMultiplier;
        SmokeIntensity01 = smokeIntensity01;
        AcousticMultiplier = acousticMultiplier;
        StaggerMultiplier = staggerMultiplier;
    }

    public float DamageMultiplier { get; }
    public float WearMultiplier { get; }
    public float SmokeIntensity01 { get; }
    public float AcousticMultiplier { get; }
    public float StaggerMultiplier { get; }

    public static BallisticLoadModifier Standard => new(
        damageMultiplier: 1.00f,
        wearMultiplier: 1.00f,
        smokeIntensity01: 0.15f,
        acousticMultiplier: 1.00f,
        staggerMultiplier: 1.00f);

    public static BallisticLoadModifier BlackPowder => new(
        damageMultiplier: 0.88f,
        wearMultiplier: 3.00f,
        smokeIntensity01: 0.95f,
        acousticMultiplier: 1.18f,
        staggerMultiplier: 1.10f);

    public static BallisticLoadModifier RockSalt => new(
        damageMultiplier: 0.28f,
        wearMultiplier: 1.60f,
        smokeIntensity01: 0.55f,
        acousticMultiplier: 0.92f,
        staggerMultiplier: 1.45f);

    public static BallisticLoadModifier CastSlug => new(
        damageMultiplier: 1.30f,
        wearMultiplier: 1.35f,
        smokeIntensity01: 0.25f,
        acousticMultiplier: 1.10f,
        staggerMultiplier: 1.50f);

    public static BallisticLoadModifier ForKind(BallisticLoadKind kind) => kind switch
    {
        BallisticLoadKind.BlackPowder => BlackPowder,
        BallisticLoadKind.RockSalt => RockSalt,
        BallisticLoadKind.CastSlug => CastSlug,
        _ => Standard
    };
}
