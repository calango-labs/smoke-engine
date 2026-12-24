using System.Numerics;

namespace Smoke.Perception;

/// <summary>Sensory perception channel used by systemic AI stimuli.</summary>
public enum SensoryChannel : byte
{
    Vision = 0,
    Hearing = 1,
    Olfaction = 2
}

/// <summary>Immutable world-space sensory stimulus broadcast to nearby receivers.</summary>
public readonly record struct SensoryStimulusEvent(
    SensoryChannel Channel,
    Vector3 Origin,
    float Intensity,
    float RadiusMeters,
    int SourceId = 0);

/// <summary>Value-type or class receiver notified by <see cref="SensoryBroadcast"/>.</summary>
public interface ISensoryReceiver
{
    Vector3 WorldPosition { get; }
    bool IsActive { get; }
    bool AcceptsChannel(SensoryChannel channel);
    void OnStimulus(in SensoryStimulusEvent stimulus, float perceivedStrength);
}

/// <summary>Zero-allocation spatial broadcast helper for vision, hearing, and olfaction stimuli.</summary>
public static class SensoryBroadcast
{
    public delegate bool EvaluateReceiver<TReceiver, TStimulus>(ref TReceiver receiver, in TStimulus stimulus);

    /// <summary>Dispatches a caller's sensory evaluation over a mutable receiver batch.</summary>
    public static int DispatchEvaluated<TReceiver, TStimulus>(
        Span<TReceiver> receivers, in TStimulus stimulus, EvaluateReceiver<TReceiver, TStimulus> evaluate)
    {
        var notified = 0;
        foreach (ref var receiver in receivers)
            if (evaluate(ref receiver, in stimulus))
                notified++;
        return notified;
    }

    /// <summary>
    /// Delivers <paramref name="stimulus"/> to all active receivers within <see cref="SensoryStimulusEvent.RadiusMeters"/>
    /// with linear distance attenuation. Returns the number of notified receivers.
    /// </summary>
    public static int Dispatch<TReceiver>(in SensoryStimulusEvent stimulus, Span<TReceiver> receivers)
        where TReceiver : ISensoryReceiver
    {
        if (stimulus.RadiusMeters <= 0f || stimulus.Intensity <= 0f)
            return 0;

        var radiusSq = stimulus.RadiusMeters * stimulus.RadiusMeters;
        var invRadius = 1f / stimulus.RadiusMeters;
        var notified = 0;

        for (var i = 0; i < receivers.Length; i++)
        {
            ref var receiver = ref receivers[i];
            if (!receiver.IsActive || !receiver.AcceptsChannel(stimulus.Channel))
                continue;

            var distSq = Vector3.DistanceSquared(receiver.WorldPosition, stimulus.Origin);
            if (distSq > radiusSq)
                continue;

            var falloff = 1f - MathF.Sqrt(distSq) * invRadius;
            var strength = stimulus.Intensity * falloff;
            if (strength <= 1e-4f)
                continue;

            receiver.OnStimulus(in stimulus, strength);
            notified++;
        }

        return notified;
    }
}
