using System.Numerics;

namespace Smoke.Audio;

/// <summary>Pure functions for distance attenuation, constant-power stereo panning, and Doppler pitch shift.</summary>
public static class AudioSpatializer
{
    public const float SpeedOfSound = 343f;
    private const float EdgeFadeFraction = 0.15f;
    private const float RearAttenuation = 0.12f;

    public static float ComputeDistanceAttenuation(
        float distance,
        float minDistance,
        float maxDistance,
        float rolloff,
        AudioDistanceModel model)
    {
        if (distance <= minDistance)
            return 1f;
        if (maxDistance > minDistance && distance >= maxDistance)
            return 0f;
        if (maxDistance <= minDistance && model == AudioDistanceModel.LinearClamped)
            return 1f;

        if (model == AudioDistanceModel.LinearClamped)
            return 1f - Math.Clamp((distance - minDistance) / (maxDistance - minDistance), 0f, 1f);

        var safeRolloff = MathF.Max(rolloff, 0f);
        var baseGain = model == AudioDistanceModel.ExponentialClamped
            ? MathF.Pow(distance / minDistance, -safeRolloff)
            : minDistance / (minDistance + safeRolloff * (distance - minDistance));

        if (maxDistance <= minDistance)
            return baseGain;

        // Fade smoothly to zero over the outer 15% of [minDistance, maxDistance] so crossing maxDistance never clicks.
        var span = maxDistance - minDistance;
        var fadeStart = minDistance + span * (1f - EdgeFadeFraction);
        if (distance <= fadeStart)
            return baseGain;

        var t = Math.Clamp(1f - (distance - fadeStart) / (maxDistance - fadeStart), 0f, 1f);
        var smooth = t * t * (3f - 2f * t);
        return baseGain * smooth;
    }

    public static void ComputeStereoPanGains(float pan, out float leftGain, out float rightGain)
    {
        var clamped = Math.Clamp(pan, -1f, 1f);
        var angle = (clamped + 1f) * (MathF.PI * 0.25f);
        (rightGain, leftGain) = MathF.SinCos(angle);
    }

    public static void ComputeSpatialGains(
        in AudioListener listener,
        Vector3 sourcePosition,
        float minDistance,
        float maxDistance,
        float rolloff,
        AudioDistanceModel model,
        out float leftGain,
        out float rightGain)
    {
        var offset = sourcePosition - listener.Position;
        var distance = offset.Length();
        var attenuation = ComputeDistanceAttenuation(distance, minDistance, maxDistance, rolloff, model);
        if (attenuation <= 0f)
        {
            leftGain = 0f;
            rightGain = 0f;
            return;
        }

        float pan;
        float rearFactor;
        if (distance <= 1e-5f)
        {
            pan = 0f;
            rearFactor = 1f;
        }
        else
        {
            var direction = offset / distance;
            pan = Math.Clamp(Vector3.Dot(direction, listener.Right), -1f, 1f);
            if (distance < minDistance && minDistance > 1e-5f)
                pan *= distance / minDistance;
            var rearAlignment = Math.Clamp(-Vector3.Dot(direction, listener.Forward), 0f, 1f);
            rearFactor = 1f - RearAttenuation * rearAlignment;
        }

        ComputeStereoPanGains(pan, out var panLeft, out var panRight);
        var scaled = attenuation * rearFactor;
        leftGain = scaled * panLeft;
        rightGain = scaled * panRight;
    }

    public static float ComputeDopplerPitch(
        in AudioListener listener,
        Vector3 sourcePosition,
        Vector3 sourceVelocity,
        float dopplerFactor)
    {
        if (dopplerFactor <= 0f)
            return 1f;

        var offset = sourcePosition - listener.Position;
        var distSq = offset.LengthSquared();
        if (distSq <= 1e-10f)
            return 1f;

        var direction = offset / MathF.Sqrt(distSq);
        var maxSpeed = SpeedOfSound * 0.5f;
        var listenerRadial = Math.Clamp(Vector3.Dot(listener.Velocity, direction), -maxSpeed, maxSpeed);
        var sourceRadial = Math.Clamp(Vector3.Dot(sourceVelocity, direction), -maxSpeed, maxSpeed);
        var ratio = (SpeedOfSound + dopplerFactor * listenerRadial) / (SpeedOfSound + dopplerFactor * sourceRadial);
        return Math.Clamp(ratio, 0.25f, 4f);
    }
}
