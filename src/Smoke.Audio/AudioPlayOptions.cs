using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Audio;

/// <summary>Distance attenuation curves for 3D spatial voices.</summary>
public enum AudioDistanceModel : byte
{
    InverseClamped = 0,
    LinearClamped = 1,
    ExponentialClamped = 2
}

/// <summary>Playback parameters for starting a 2D or 3D voice.</summary>
public readonly record struct AudioPlayOptions
{
    public AudioPlayOptions() { }

    public AudioBus Bus { get; init; } = AudioBus.Sfx;
    public float Volume { get; init; } = 1f;
    public float Pitch { get; init; } = 1f;
    public float Pan { get; init; }
    public bool Loop { get; init; }
    public bool Spatial { get; init; }
    public Vector3 Position { get; init; }
    public Vector3 Velocity { get; init; }
    public float MinDistance { get; init; } = 1.5f;
    public float MaxDistance { get; init; } = 40f;
    public float Rolloff { get; init; } = 1f;
    public AudioDistanceModel DistanceModel { get; init; } = AudioDistanceModel.InverseClamped;
    public float DopplerFactor { get; init; }
    public byte Priority { get; init; } = 128;
    /// <summary>Acoustic occlusion factor in <c>[0, 1]</c>; higher values muffle high frequencies via a one-pole low-pass filter.</summary>
    public float Occlusion { get; init; }
    /// <summary>Reverb send amount in <c>[0, 1]</c> routed to the active <see cref="AudioReverbSettings"/> zone.</summary>
    public float ReverbSend { get; init; }

    public static AudioPlayOptions Create2D(
        AudioBus bus = AudioBus.Sfx,
        float volume = 1f,
        float pitch = 1f,
        float pan = 0f,
        bool loop = false,
        byte priority = 128,
        float reverbSend = 0f) =>
        new()
        {
            Bus = bus,
            Volume = volume,
            Pitch = pitch,
            Pan = pan,
            Loop = loop,
            Spatial = false,
            Priority = priority,
            ReverbSend = reverbSend
        };

    public static AudioPlayOptions Create3D(
        Vector3 position,
        AudioBus bus = AudioBus.Sfx,
        float volume = 1f,
        float pitch = 1f,
        bool loop = false,
        float minDistance = 1.5f,
        float maxDistance = 40f,
        float rolloff = 1f,
        AudioDistanceModel distanceModel = AudioDistanceModel.InverseClamped,
        Vector3 velocity = default,
        float dopplerFactor = 0f,
        byte priority = 128,
        float occlusion = 0f,
        float reverbSend = 0.35f) =>
        new()
        {
            Bus = bus,
            Volume = volume,
            Pitch = pitch,
            Loop = loop,
            Spatial = true,
            Position = position,
            Velocity = velocity,
            MinDistance = minDistance,
            MaxDistance = maxDistance,
            Rolloff = rolloff,
            DistanceModel = distanceModel,
            DopplerFactor = dopplerFactor,
            Priority = priority,
            Occlusion = occlusion,
            ReverbSend = reverbSend
        };

    internal void Validate()
    {
        AudioBusConstants.Validate(Bus);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(Volume);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(Pitch);
        ArgumentOutOfRangeException.ThrowIfNotInRange(Pan, -1f, 1f);
        ArgumentOutOfRangeException.ThrowIfNotFinite(Position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(Velocity);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(MinDistance);
        ArgumentOutOfRangeException.ThrowIfNotFinite(MaxDistance);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxDistance, MinDistance);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(Rolloff);
        if ((uint)DistanceModel > (uint)AudioDistanceModel.ExponentialClamped)
            throw new ArgumentOutOfRangeException(nameof(DistanceModel), "Unknown distance attenuation model.");
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(DopplerFactor);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Occlusion);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(ReverbSend);
    }
}
