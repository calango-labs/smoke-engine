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

    public static IndoorAcousticPropagation ComputeIndoorPropagation(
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
