using Smoke.Extensions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>Recoil, sway, bloom, and muscular fatigue attenuation multipliers produced by <see cref="WeaponBracingController"/>.</summary>
public readonly record struct WeaponBraceState(
    bool IsBraced,
    float VerticalRecoilMultiplier,
    float HorizontalRecoilMultiplier,
    float BreathSwayMultiplier,
    float FatigueAttenuation,
    float BloomMultiplier,
    SupportSurfaceContact Contact)
{
    public static WeaponBraceState Unbraced => new(
        IsBraced: false,
        VerticalRecoilMultiplier: 1f,
        HorizontalRecoilMultiplier: 1f,
        BreathSwayMultiplier: 1f,
        FatigueAttenuation: 0f,
        BloomMultiplier: 1f,
        Contact: SupportSurfaceContact.None);
}

/// <summary>
/// Allocation-free state tracker that applies recoil, breath sway, bloom, and extended-aim fatigue attenuation
/// when a firearm is braced against rigid horizontal cover.
/// </summary>
public struct WeaponBracingController
{
    public const float BracedVerticalRecoilMultiplier = 0.35f;
    public const float BracedHorizontalRecoilMultiplier = 0.55f;
    public const float BracedBreathSwayMultiplier = 0.08f;
    public const float BracedBloomMultiplier = 0.45f;
    public const float FatigueAttenuationRampSeconds = 3.0f;
    public const float FatigueAttenuationDecayPerSecond = 1.2f;

    public bool IsBraced { get; private set; }
    public float BracedDurationSeconds { get; private set; }
    public float FatigueAttenuation { get; private set; }
    public SupportSurfaceContact LastContact { get; private set; }

    public WeaponBraceState Step(bool canBrace, in SupportSurfaceContact contact, float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        if (canBrace && contact.IsBraced)
        {
            IsBraced = true;
            LastContact = contact;
            BracedDurationSeconds += deltaSeconds;
            FatigueAttenuation = Math.Clamp(
                FatigueAttenuation + deltaSeconds / FatigueAttenuationRampSeconds,
                0f,
                1f);
            return new WeaponBraceState(
                IsBraced: true,
                VerticalRecoilMultiplier: BracedVerticalRecoilMultiplier,
                HorizontalRecoilMultiplier: BracedHorizontalRecoilMultiplier,
                BreathSwayMultiplier: BracedBreathSwayMultiplier,
                FatigueAttenuation: FatigueAttenuation,
                BloomMultiplier: BracedBloomMultiplier,
                Contact: contact);
        }

        IsBraced = false;
        BracedDurationSeconds = 0f;
        LastContact = SupportSurfaceContact.None;
        FatigueAttenuation = MathF.Max(0f, FatigueAttenuation - deltaSeconds * FatigueAttenuationDecayPerSecond);
        return new WeaponBraceState(
            IsBraced: false,
            VerticalRecoilMultiplier: 1f,
            HorizontalRecoilMultiplier: 1f,
            BreathSwayMultiplier: 1f,
            FatigueAttenuation: FatigueAttenuation,
            BloomMultiplier: 1f,
            Contact: SupportSurfaceContact.None);
    }

    public void Reset()
    {
        IsBraced = false;
        BracedDurationSeconds = 0f;
        FatigueAttenuation = 0f;
        LastContact = SupportSurfaceContact.None;
    }
}
