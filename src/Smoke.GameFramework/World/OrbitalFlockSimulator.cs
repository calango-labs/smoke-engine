using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.World;

/// <summary>Lifecycle phase of an orbital flock volume circling a world anchor.</summary>
public enum OrbitalFlockPhase : byte
{
    Inactive = 0,
    Ascending = 1,
    Circling = 2,
    Dispersing = 3
}

/// <summary>Tuning parameters for <see cref="OrbitalFlockSimulator"/>.</summary>
public readonly record struct OrbitalFlockConfig
{
    public static OrbitalFlockConfig Default => new();

    public OrbitalFlockConfig() { }

    public float TargetAltitudeMeters { get; init; } = 80f;
    public float OrbitRadiusMeters { get; init; } = 22f;
    public float AngularSpeedRadiansPerSecond { get; init; } = 0.38f;
    public float AscendDurationSeconds { get; init; } = 8f;
    public float DisperseDurationSeconds { get; init; } = 7f;
    public float DisperseClimbMeters { get; init; } = 38f;
    public float CallIntervalMinSeconds { get; init; } = 6.5f;
    public float CallIntervalMaxSeconds { get; init; } = 13.5f;
    public int DefaultBirdsPerFlock { get; init; } = 6;

    /// <summary>Validates all configuration parameters.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(TargetAltitudeMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(OrbitRadiusMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(AngularSpeedRadiansPerSecond);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(AscendDurationSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(DisperseDurationSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(DisperseClimbMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(CallIntervalMinSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(CallIntervalMaxSeconds);
        if (CallIntervalMaxSeconds < CallIntervalMinSeconds)
            throw new ArgumentOutOfRangeException(nameof(CallIntervalMaxSeconds));
        ArgumentOutOfRangeException.ThrowIfLessThan(DefaultBirdsPerFlock, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(DefaultBirdsPerFlock, OrbitalFlockSimulator.MaxBirdsPerFlock);
    }
}

/// <summary>Desired world anchor feeding <see cref="OrbitalFlockSimulator.Step"/>.</summary>
public readonly record struct OrbitalFlockAnchor(
    uint AnchorKey,
    Vector3 Position,
    float Intensity01,
    byte SourceKind,
    int DesiredBirdCount = 0);

/// <summary>Persistent state of one active orbital flock volume.</summary>
public struct OrbitalFlockVolume
{
    public uint AnchorKey;
    public Vector3 AnchorPosition;
    public Vector3 CurrentCenter;
    public float CurrentAltitudeMeters;
    public float CurrentRadiusMeters;
    public float PhaseProgress01;
    public float OrbitAngleRadians;
    public float Intensity01;
    public float VisibilityAlpha01;
    public float NextCallCountdownSeconds;
    public byte BirdCount;
    public byte SourceKind;
    public OrbitalFlockPhase Phase;
    public bool Active;
    public uint Seed;
}

/// <summary>Evaluated soaring pose of one member bird emitted by <see cref="OrbitalFlockSimulator.CopyBirdPoses"/>.</summary>
public readonly record struct OrbitalBirdPose(
    Vector3 OffsetFromAnchorGround,
    Vector3 WorldPosition,
    Quaternion Orientation,
    float Scale,
    float WingPhaseRadians,
    float BankRadians,
    float VisibilityAlpha01,
    byte SourceKind);

/// <summary>
/// Allocation-free, fixed-capacity simulator for high-altitude orbital bird flocks that gather over
/// active world anchors, circle steadily with smooth altitude/bank motion, and disperse gradually
/// when anchors clear.
/// </summary>
public sealed class OrbitalFlockSimulator
{
    public const int MaxFlocks = 12;
    public const int MaxBirdsPerFlock = 8;
    public const int MaxTotalBirds = MaxFlocks * MaxBirdsPerFlock;

    // Precomputed sin/cos of (b * 1.37f) for b = 0..MaxBirdsPerFlock-1 so CopyBirdPoses derives
    // bobPhase = 2*theta + b*1.37f via the double-angle identity instead of a second MathF.SinCos call.
    private static ReadOnlySpan<float> BobOffsetSin =>
    [
        0f,
        0.97990805f,
        0.39088476f,
        -0.82398444f,
        -0.71957165f,
        0.53694755f,
        0.9337597f,
        -0.1644715f
    ];

    private static ReadOnlySpan<float> BobOffsetCos =>
    [
        1f,
        0.19944972f,
        -0.9204396f,
        -0.5666125f,
        0.6944182f,
        0.84361565f,
        -0.35790065f,
        -0.9863818f
    ];

    private readonly OrbitalFlockConfig _config;
    private readonly OrbitalFlockVolume[] _volumes = new OrbitalFlockVolume[MaxFlocks];
    private readonly bool[] _matched = new bool[MaxFlocks];

    public OrbitalFlockSimulator(in OrbitalFlockConfig? config = null)
    {
        var resolved = config ?? OrbitalFlockConfig.Default;
        resolved.Validate();
        _config = resolved;
    }

    public OrbitalFlockConfig Config => _config;
    public ReadOnlySpan<OrbitalFlockVolume> Volumes => _volumes;

    public int ActiveFlockCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _volumes.Length; i++)
            {
                if (_volumes[i].Active)
                    count++;
            }
            return count;
        }
    }

    public int ActiveBirdCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _volumes.Length; i++)
            {
                if (_volumes[i].Active)
                    count += _volumes[i].BirdCount;
            }
            return count;
        }
    }

    public void Clear()
    {
        Array.Clear(_volumes);
        Array.Clear(_matched);
    }

    /// <summary>
    /// Synchronizes active orbital flocks against <paramref name="activeAnchors"/> and advances flight
    /// phases and orbit angles with zero heap allocations. Returns the number of active flocks.
    /// </summary>
    public int Step(ReadOnlySpan<OrbitalFlockAnchor> activeAnchors, float deltaTimeSeconds, uint simTick)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaTimeSeconds);
        Array.Clear(_matched);

        for (var a = 0; a < activeAnchors.Length; a++)
        {
            ref readonly var anchor = ref activeAnchors[a];
            if (!anchor.Position.IsAllFinite || !float.IsFinite(anchor.Intensity01))
                continue;

            var existingIndex = FindVolumeByKey(anchor.AnchorKey);
            if (existingIndex >= 0)
            {
                _matched[existingIndex] = true;
                ref var existing = ref _volumes[existingIndex];
                existing.AnchorPosition = anchor.Position;
                existing.Intensity01 = Math.Clamp(anchor.Intensity01, 0f, 1f);
                existing.SourceKind = anchor.SourceKind;
                existing.BirdCount = (byte)ResolveBirdCount(anchor.DesiredBirdCount);

                if (existing.Phase == OrbitalFlockPhase.Dispersing)
                {
                    existing.Phase = OrbitalFlockPhase.Ascending;
                    existing.PhaseProgress01 = existing.VisibilityAlpha01;
                    existing.NextCallCountdownSeconds = MathF.Min(existing.NextCallCountdownSeconds, 2.5f);
                }
            }
            else
            {
                var freeIndex = FindFreeSlot();
                if (freeIndex < 0)
                    continue;

                var seed = MixHash(anchor.AnchorKey ^ (simTick * 0x9E3779B1u) ^ (uint)(freeIndex + 1));
                var intensity = Math.Clamp(anchor.Intensity01, 0f, 1f);
                _matched[freeIndex] = true;
                _volumes[freeIndex] = new OrbitalFlockVolume
                {
                    AnchorKey = anchor.AnchorKey,
                    AnchorPosition = anchor.Position,
                    CurrentCenter = anchor.Position,
                    CurrentAltitudeMeters = _config.TargetAltitudeMeters + _config.DisperseClimbMeters * 0.65f,
                    CurrentRadiusMeters = _config.OrbitRadiusMeters * 1.45f,
                    PhaseProgress01 = 0f,
                    OrbitAngleRadians = ((seed & 1023u) / 1024f) * MathF.Tau,
                    Intensity01 = intensity,
                    VisibilityAlpha01 = 0f,
                    NextCallCountdownSeconds = ComputeCallDelaySeconds(seed, intensity) * 0.40f,
                    BirdCount = (byte)ResolveBirdCount(anchor.DesiredBirdCount),
                    SourceKind = anchor.SourceKind,
                    Phase = OrbitalFlockPhase.Ascending,
                    Active = true,
                    Seed = seed
                };
            }
        }

        var activeCount = 0;
        var centerBlend = deltaTimeSeconds > 0f ? 1f - MathF.Exp(-deltaTimeSeconds * 1.5f) : 0f;
        var envelopeBlend = deltaTimeSeconds > 0f ? 1f - MathF.Exp(-deltaTimeSeconds * 2.5f) : 0f;

        for (var i = 0; i < _volumes.Length; i++)
        {
            ref var volume = ref _volumes[i];
            if (!volume.Active)
                continue;

            if (!_matched[i] && volume.Phase != OrbitalFlockPhase.Dispersing)
            {
                volume.Phase = OrbitalFlockPhase.Dispersing;
                volume.PhaseProgress01 = Math.Clamp(1f - volume.VisibilityAlpha01, 0f, 1f);
            }

            if (deltaTimeSeconds > 0f)
            {
                volume.CurrentCenter = Vector3.Lerp(volume.CurrentCenter, volume.AnchorPosition, centerBlend);
                var angularSpeed = _config.AngularSpeedRadiansPerSecond * (0.88f + 0.24f * volume.Intensity01);
                volume.OrbitAngleRadians = WrapRadians(volume.OrbitAngleRadians + angularSpeed * deltaTimeSeconds);
            }

            switch (volume.Phase)
            {
                case OrbitalFlockPhase.Ascending:
                    {
                        if (deltaTimeSeconds > 0f)
                            volume.PhaseProgress01 = MathF.Min(1f, volume.PhaseProgress01 + deltaTimeSeconds / _config.AscendDurationSeconds);

                        var smooth = ScalarMath.SmoothStep(0f, 1f, volume.PhaseProgress01);
                        volume.VisibilityAlpha01 = smooth;
                        var targetAltitude = float.Lerp(
                            _config.TargetAltitudeMeters + _config.DisperseClimbMeters * 0.65f,
                            _config.TargetAltitudeMeters,
                            smooth);
                        var targetRadius = float.Lerp(_config.OrbitRadiusMeters * 1.45f, _config.OrbitRadiusMeters * (1.05f - 0.15f * volume.Intensity01), smooth);
                        volume.CurrentAltitudeMeters = float.Lerp(volume.CurrentAltitudeMeters, targetAltitude, envelopeBlend);
                        volume.CurrentRadiusMeters = float.Lerp(volume.CurrentRadiusMeters, targetRadius, envelopeBlend);

                        if (deltaTimeSeconds > 0f && volume.NextCallCountdownSeconds > 0f)
                            volume.NextCallCountdownSeconds = MathF.Max(0f, volume.NextCallCountdownSeconds - deltaTimeSeconds);

                        if (volume.PhaseProgress01 >= 1f)
                        {
                            volume.Phase = OrbitalFlockPhase.Circling;
                            volume.VisibilityAlpha01 = 1f;
                        }
                        activeCount++;
                        break;
                    }

                case OrbitalFlockPhase.Circling:
                    {
                        volume.PhaseProgress01 = 1f;
                        volume.VisibilityAlpha01 = 1f;
                        var targetRadius = _config.OrbitRadiusMeters * (1.05f - 0.15f * volume.Intensity01);
                        volume.CurrentAltitudeMeters = float.Lerp(volume.CurrentAltitudeMeters, _config.TargetAltitudeMeters, envelopeBlend);
                        volume.CurrentRadiusMeters = float.Lerp(volume.CurrentRadiusMeters, targetRadius, envelopeBlend);
                        if (deltaTimeSeconds > 0f && volume.NextCallCountdownSeconds > 0f)
                            volume.NextCallCountdownSeconds = MathF.Max(0f, volume.NextCallCountdownSeconds - deltaTimeSeconds);
                        activeCount++;
                        break;
                    }

                case OrbitalFlockPhase.Dispersing:
                    {
                        if (deltaTimeSeconds > 0f)
                            volume.PhaseProgress01 = MathF.Min(1f, volume.PhaseProgress01 + deltaTimeSeconds / _config.DisperseDurationSeconds);

                        var smooth = ScalarMath.SmoothStep(0f, 1f, volume.PhaseProgress01);
                        volume.VisibilityAlpha01 = 1f - smooth;
                        var targetAltitude = _config.TargetAltitudeMeters + _config.DisperseClimbMeters * smooth;
                        var targetRadius = float.Lerp(_config.OrbitRadiusMeters, _config.OrbitRadiusMeters * 1.75f, smooth);
                        volume.CurrentAltitudeMeters = float.Lerp(volume.CurrentAltitudeMeters, targetAltitude, envelopeBlend);
                        volume.CurrentRadiusMeters = float.Lerp(volume.CurrentRadiusMeters, targetRadius, envelopeBlend);

                        if (volume.PhaseProgress01 >= 1f || volume.VisibilityAlpha01 <= 0.001f)
                        {
                            volume = default;
                        }
                        else
                        {
                            activeCount++;
                        }
                        break;
                    }
            }
        }

        return activeCount;
    }

    /// <summary>
    /// Evaluates soaring bird poses for all active flocks within <paramref name="maxHorizontalDistanceMeters"/>
    /// of <paramref name="viewerPosition"/> into <paramref name="destination"/> with zero heap allocations.
    /// </summary>
    public int CopyBirdPoses(
        Vector3 viewerPosition,
        float maxHorizontalDistanceMeters,
        Span<OrbitalBirdPose> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(viewerPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxHorizontalDistanceMeters);

        if (destination.IsEmpty)
            return 0;

        var maxDistSq = maxHorizontalDistanceMeters * maxHorizontalDistanceMeters;
        var written = 0;

        for (var f = 0; f < _volumes.Length; f++)
        {
            ref readonly var volume = ref _volumes[f];
            if (!volume.Active || volume.BirdCount == 0 || volume.VisibilityAlpha01 <= 0.001f)
                continue;

            var dx = volume.CurrentCenter.X - viewerPosition.X;
            var dz = volume.CurrentCenter.Z - viewerPosition.Z;
            if (dx * dx + dz * dz > maxDistSq)
                continue;

            var count = Math.Min((int)volume.BirdCount, MaxBirdsPerFlock);
            var invCount = MathF.Tau / count;
            var scale = 0.40f + 0.60f * volume.VisibilityAlpha01;
            var phasePitchOffset = volume.Phase switch
            {
                OrbitalFlockPhase.Ascending => -0.05f * (1f - volume.PhaseProgress01),
                OrbitalFlockPhase.Dispersing => 0.14f,
                _ => 0f
            };

            for (var b = 0; b < count; b++)
            {
                if (written >= destination.Length)
                    return written;

                var birdSeed = MixHash(volume.Seed ^ ((uint)(b + 1) * 0x85EBCA6Bu));
                var slotAngle = b * invCount;
                var angleJitter = (((birdSeed & 255u) / 255f) - 0.5f) * 0.42f;
                var theta = volume.OrbitAngleRadians + slotAngle + angleJitter;

                var radiusScale = 0.78f + (((birdSeed >> 8) & 255u) / 255f) * 0.46f;
                var eccentricity = 0.88f + (((birdSeed >> 16) & 255u) / 255f) * 0.24f;
                var rx = volume.CurrentRadiusMeters * radiusScale;
                var rz = rx * eccentricity;

                var altLayer = (((birdSeed >> 24) & 255u) / 255f - 0.45f) * 14f;
                var (sinTheta, cosTheta) = MathF.SinCos(theta);
                var sin2Theta = 2f * sinTheta * cosTheta;
                var cos2Theta = cosTheta * cosTheta - sinTheta * sinTheta;
                var bobOffSin = BobOffsetSin[b];
                var bobOffCos = BobOffsetCos[b];
                var sinBob = sin2Theta * bobOffCos + cos2Theta * bobOffSin;
                var cosBob = cos2Theta * bobOffCos - sin2Theta * bobOffSin;
                var thermalBob = sinBob * 1.6f;

                var localX = cosTheta * rx;
                var localZ = sinTheta * rz;
                var localY = volume.CurrentAltitudeMeters + altLayer + thermalBob;

                var tangentX = -sinTheta * rx;
                var tangentZ = cosTheta * rz;
                var tangentLen = MathF.Sqrt(tangentX * tangentX + tangentZ * tangentZ);
                var forwardX = tangentLen > 1e-4f ? tangentX / tangentLen : 0f;
                var forwardZ = tangentLen > 1e-4f ? tangentZ / tangentLen : -1f;

                // Engine local forward is -Z, up is +Y, right is +X.
                // Derive half-angle yaw directly from (forwardX, forwardZ) without Atan2.
                var cosYaw = -forwardZ;
                var sinYaw = -forwardX;
                float cy, sy;
                if (cosYaw > -0.9999f)
                {
                    cy = MathF.Sqrt(0.5f * (1f + cosYaw));
                    sy = sinYaw / (2f * cy);
                }
                else
                {
                    cy = 0f;
                    sy = sinYaw >= 0f ? 1f : -1f;
                }

                var pitch = cosBob * 0.06f + phasePitchOffset;

                // Right vector is forward x up = (-forwardZ, 0, forwardX); center is toward (-localX, 0, -localZ).
                var rightDotToCenter = (-forwardZ) * (-localX) + forwardX * (-localZ);
                var bankMagnitude = 0.26f + 0.14f * (1f / MathF.Max(0.75f, radiusScale));
                var bank = rightDotToCenter >= 0f ? -bankMagnitude : bankMagnitude;

                var p = pitch * 0.5f;
                var sp = p - p * p * p * (1f / 6f);
                var cp = 1f - 0.5f * p * p;
                var r = bank * 0.5f;
                var sr = r - r * r * r * (1f / 6f);
                var cr = 1f - 0.5f * r * r;

                var orientation = Quaternion.Normalize(new Quaternion(
                    cy * sp * cr + sy * cp * sr,
                    sy * cp * cr - cy * sp * sr,
                    cy * cp * sr - sy * sp * cr,
                    cy * cp * cr + sy * sp * sr));
                var offset = new Vector3(localX, localY, localZ);
                var wingPhase = theta * 1.5f + b * 2.11f;

                destination[written++] = new OrbitalBirdPose(
                    offset,
                    volume.CurrentCenter + offset,
                    orientation,
                    scale,
                    wingPhase,
                    bank,
                    volume.VisibilityAlpha01,
                    volume.SourceKind);
            }
        }

        return written;
    }

    /// <summary>
    /// Polls the nearest active circling/ascending flock within <paramref name="maxHorizontalDistanceMeters"/>
    /// of <paramref name="listenerPosition"/> whose call timer has elapsed, resetting its cooldown.
    /// </summary>
    public bool TryPollCall(
        Vector3 listenerPosition,
        float maxHorizontalDistanceMeters,
        out Vector3 callPosition,
        out float intensity01)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(listenerPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxHorizontalDistanceMeters);

        callPosition = default;
        intensity01 = 0f;

        var bestIndex = -1;
        var bestDistSq = maxHorizontalDistanceMeters * maxHorizontalDistanceMeters;

        for (var i = 0; i < _volumes.Length; i++)
        {
            ref readonly var volume = ref _volumes[i];
            if (!volume.Active ||
                volume.Phase == OrbitalFlockPhase.Dispersing ||
                volume.VisibilityAlpha01 < 0.25f ||
                volume.NextCallCountdownSeconds > 0f)
                continue;

            var dx = volume.CurrentCenter.X - listenerPosition.X;
            var dz = volume.CurrentCenter.Z - listenerPosition.Z;
            var distSq = dx * dx + dz * dz;
            if (distSq <= bestDistSq)
            {
                bestDistSq = distSq;
                bestIndex = i;
            }
        }

        if (bestIndex < 0)
            return false;

        ref var chosen = ref _volumes[bestIndex];
        chosen.Seed = MixHash(chosen.Seed + 0x27D4EB2Du);
        chosen.NextCallCountdownSeconds = ComputeCallDelaySeconds(chosen.Seed, chosen.Intensity01);
        callPosition = chosen.CurrentCenter + new Vector3(0f, chosen.CurrentAltitudeMeters, 0f);
        intensity01 = chosen.Intensity01 * chosen.VisibilityAlpha01;
        return true;
    }

    private int FindVolumeByKey(uint key)
    {
        for (var i = 0; i < _volumes.Length; i++)
        {
            if (_volumes[i].Active && _volumes[i].AnchorKey == key)
                return i;
        }
        return -1;
    }

    private int FindFreeSlot()
    {
        for (var i = 0; i < _volumes.Length; i++)
        {
            if (!_volumes[i].Active)
                return i;
        }
        return -1;
    }

    private int ResolveBirdCount(int desiredBirdCount) =>
        desiredBirdCount > 0
            ? Math.Clamp(desiredBirdCount, 1, MaxBirdsPerFlock)
            : _config.DefaultBirdsPerFlock;

    private float ComputeCallDelaySeconds(uint seed, float intensity01)
    {
        var t = (seed & 0xFFFFu) / 65535f;
        var raw = float.Lerp(_config.CallIntervalMinSeconds, _config.CallIntervalMaxSeconds, t);
        var urgency = 1f - 0.25f * Math.Clamp(intensity01, 0f, 1f);
        return MathF.Max(1.5f, raw * urgency);
    }

    private static float WrapRadians(float radians)
    {
        while (radians >= MathF.Tau)
            radians -= MathF.Tau;
        while (radians < 0f)
            radians += MathF.Tau;
        return radians;
    }

    private static uint MixHash(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }
}
