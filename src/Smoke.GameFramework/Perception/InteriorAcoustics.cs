using Smoke.Extensions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Perception;

/// <summary>Macro acoustic environment classification derived from enclosure geometry.</summary>
public enum AcousticEnvironmentZone : byte
{
    OutdoorOpen = 0,
    InteriorRoom = 1,
    ConcreteHall = 2
}

/// <summary>Indoor acoustic pressure, external propagation scaling, and early-reflection send derived from enclosure geometry.</summary>
public readonly record struct IndoorAcousticPropagation(
    float PerceivedPressureMultiplier,
    float EffectivePropagationRadiusMeters,
    float EffectiveIntensity,
    float EarlyReflectionSend01);

/// <summary>
/// Tracks enclosed vs. open acoustic environment transitions with doorway hysteresis and classifies
/// small rooms versus large halls without heap allocations.
/// </summary>
public struct InteriorAcousticsTracker
{
    public const float DefaultEnclosureSettleSeconds = 0.6f;

    private float _enclosedSeconds;
    private bool _initialized;

    public AcousticEnvironmentZone Zone { get; private set; }
    public bool IsEnclosed { get; private set; }
    public InteriorAcousticProbe LastProbe { get; private set; }

    public AcousticEnvironmentZone Update(
        float dtSeconds,
        IRaycastSource? physicsWorld,
        Vector3 probeOrigin,
        bool forceEnclosed = false,
        float ceilingProbeMeters = 8f,
        float wallProbeMeters = 14f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(dtSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinite(probeOrigin);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(ceilingProbeMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(wallProbeMeters);

        LastProbe = SpatialAudioOcclusion.SampleInteriorConfinement(physicsWorld, probeOrigin, ceilingProbeMeters, wallProbeMeters);
        var covered = forceEnclosed || LastProbe.IsCovered;

        if (!_initialized)
        {
            _initialized = true;
            IsEnclosed = covered;
            _enclosedSeconds = covered ? DefaultEnclosureSettleSeconds : 0f;
        }
        else
        {
            _enclosedSeconds = Math.Clamp(
                _enclosedSeconds + (covered ? dtSeconds : -dtSeconds),
                0f,
                DefaultEnclosureSettleSeconds);

            IsEnclosed = IsEnclosed
                ? _enclosedSeconds > 0f
                : _enclosedSeconds >= DefaultEnclosureSettleSeconds;
        }

        Zone = !IsEnclosed
            ? AcousticEnvironmentZone.OutdoorOpen
            : LastProbe.IsLargeConcreteHall
                ? AcousticEnvironmentZone.ConcreteHall
                : AcousticEnvironmentZone.InteriorRoom;

        return Zone;
    }

    public void Reset()
    {
        _enclosedSeconds = 0f;
        _initialized = false;
        IsEnclosed = false;
        Zone = AcousticEnvironmentZone.OutdoorOpen;
        LastProbe = default;
    }

    public static IndoorAcousticPropagation ComputeIndoorGunshotPropagation(
        in InteriorAcousticProbe probe,
        float baseRadiusMeters,
        float baseIntensity)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(baseRadiusMeters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(baseIntensity);

        if (!probe.IsCovered && probe.Confinement01 < 0.35f)
            return new IndoorAcousticPropagation(1f, baseRadiusMeters, baseIntensity, 0.35f);

        var pressure = probe.ReflectionPressureGain;
        var radius = baseRadiusMeters * (0.62f + 0.50f * probe.OpeningLeakFactor01);
        var intensity = baseIntensity * (1f + 0.25f * probe.Confinement01 * probe.OpeningLeakFactor01);
        var reverbSend = Math.Clamp(0.65f + 0.35f * probe.Confinement01, 0f, 1f);
        return new IndoorAcousticPropagation(pressure, radius, intensity, reverbSend);
    }
}

/// <summary>
/// Accumulates acoustic trauma from repeated heavy-caliber shots in enclosed spaces without hearing protection
/// and smoothly decays transient muffling, ringing, and ambient attenuation over time.
/// </summary>
public struct AuditoryDesensitizationTracker
{
    public const float OnsetExposureThreshold = 0.42f;
    public const float MinConfinementForTrauma = 0.35f;
    public const float MinCaliberWeightForTrauma = 0.45f;

    public float Exposure01 { get; private set; }
    public float HoldRemainingSeconds { get; private set; }
    public float Intensity01 { get; private set; }
    public float RingingGain01 { get; private set; }
    public float AmbientAttenuation01 { get; private set; }
    public readonly bool IsActive => Intensity01 > 1e-4f || RingingGain01 > 1e-4f || AmbientAttenuation01 > 1e-4f;

    public void RegisterGunshot(float caliberWeight01, float confinement01, float hearingProtection01)
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(caliberWeight01);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(confinement01);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(hearingProtection01);

        if (confinement01 < MinConfinementForTrauma || caliberWeight01 < MinCaliberWeightForTrauma)
            return;

        var protectionScale = Math.Clamp(1f - 1.15f * hearingProtection01, 0.05f, 1f);
        var impulse = caliberWeight01 * confinement01 * protectionScale;
        Exposure01 = Math.Clamp(Exposure01 + impulse * 0.36f, 0f, 1f);

        if (Exposure01 > OnsetExposureThreshold)
        {
            var severity = Math.Clamp((Exposure01 - OnsetExposureThreshold) / (1f - OnsetExposureThreshold), 0f, 1f);
            Intensity01 = Math.Clamp(MathF.Max(Intensity01, 0.35f + 0.65f * severity), 0f, 1f);
            RingingGain01 = Math.Clamp(MathF.Max(RingingGain01, 0.30f + 0.70f * severity), 0f, 1f);
            AmbientAttenuation01 = Math.Clamp(MathF.Max(AmbientAttenuation01, 0.40f + 0.60f * severity), 0f, 1f);
            HoldRemainingSeconds = MathF.Max(HoldRemainingSeconds, 1.5f + 2.5f * severity);
        }
    }

    public void Step(float dtSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(dtSeconds);
        if (dtSeconds <= 0f)
            return;

        var fadeDt = dtSeconds;
        if (HoldRemainingSeconds > 0f)
        {
            if (dtSeconds <= HoldRemainingSeconds)
            {
                HoldRemainingSeconds -= dtSeconds;
                Exposure01 = MathF.Max(0f, Exposure01 - dtSeconds * 0.08f);
                return;
            }

            fadeDt = dtSeconds - HoldRemainingSeconds;
            Exposure01 = MathF.Max(0f, Exposure01 - HoldRemainingSeconds * 0.08f);
            HoldRemainingSeconds = 0f;
        }

        Exposure01 = MathF.Max(0f, Exposure01 - fadeDt * 0.28f);
        Intensity01 = MathF.Max(0f, Intensity01 - fadeDt * 0.35f);
        RingingGain01 = MathF.Max(0f, RingingGain01 - fadeDt * 0.38f);
        AmbientAttenuation01 = MathF.Max(0f, AmbientAttenuation01 - fadeDt * 0.35f);
    }

    public void Reset()
    {
        Exposure01 = 0f;
        HoldRemainingSeconds = 0f;
        Intensity01 = 0f;
        RingingGain01 = 0f;
        AmbientAttenuation01 = 0f;
    }
}
