using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Audio;

/// <summary>A looped clip recorded at a steady <paramref name="Rpm"/>, on or off throttle.</summary>
public readonly record struct EngineSoundLayer(AudioClip Clip, float Rpm, bool OffThrottle = false);

/// <summary>
/// Blends looped recordings of one engine by rpm and load. Neighbouring rpm layers and the on- and off-throttle sets
/// crossfade at equal power, and each voice is pitched by <c>rpm / recorded rpm</c>, clamped to the mixer's range.
/// A voice starts when its layer becomes audible and stops only after it has stayed silent, so it is never restarted
/// while audible. Call <see cref="Update"/> once per frame; it does not allocate.
/// </summary>
/// <remarks>
/// Each sounding layer uses one voice, usually two, or four with off-throttle layers, plus voices fading out.
/// Give the engine a high <see cref="AudioPlayOptions.Priority"/> so other sounds do not steal it.
/// </remarks>
public sealed class EngineSound
{
    private const float MinPitch = 0.125f;
    private const float MaxPitch = 4f;
    private const float AudibleGain = 0.001f;
    private const float FadeSeconds = 0.05f;
    private const float ReleaseSeconds = 0.5f;
    private const float RestartDelaySeconds = 0.25f;

    private struct Voice
    {
        public AudioVoiceHandle Handle;
        public float Gain;
        public float SentVolume;
        public float SentPitch;
        public float SilentSeconds;
        public float RestartSeconds;
    }

    private readonly AudioPlayOptions _options;
    private readonly EngineSoundLayer[] _layers;
    private readonly Voice[] _voices;
    private readonly bool _hasOffLayers;

    /// <param name="layers">The recordings, in any order. At least one must be on throttle.</param>
    /// <param name="options">
    /// Bus, priority, reverb and spatial settings shared by every voice. <see cref="AudioPlayOptions.Volume"/> is the
    /// master volume; pitch, position, velocity and looping are set by this class.
    /// </param>
    /// <param name="offThrottleVolume">Volume at zero load when there are no off-throttle layers.</param>
    public EngineSound(ReadOnlySpan<EngineSoundLayer> layers, AudioPlayOptions options, float offThrottleVolume = 0.6f)
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(offThrottleVolume);
        _layers = layers.ToArray();
        var hasOnLayer = false;
        foreach (var layer in _layers)
        {
            ArgumentNullException.ThrowIfNull(layer.Clip, nameof(layers));
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(layer.Rpm, nameof(layers));
            _hasOffLayers |= layer.OffThrottle;
            hasOnLayer |= !layer.OffThrottle;
        }

        if (!hasOnLayer)
            throw new ArgumentException("At least one on-throttle layer is required.", nameof(layers));

        Array.Sort(_layers, static (a, b) => a.Rpm.CompareTo(b.Rpm));
        for (var i = 0; i < _layers.Length; i++)
        {
            for (var j = i + 1; j < _layers.Length; j++)
            {
                if (_layers[i].Rpm == _layers[j].Rpm && _layers[i].OffThrottle == _layers[j].OffThrottle)
                    throw new ArgumentException("Layers of the same throttle set need distinct rpm values.", nameof(layers));
            }
        }

        _voices = new Voice[_layers.Length];
        _options = options;
        OffThrottleVolume = offThrottleVolume;
    }

    public float OffThrottleVolume { get; }

    /// <summary>Follows the engine for one frame.</summary>
    /// <param name="engine">The same audio engine on every call.</param>
    /// <param name="rpm">Current engine speed; non-finite or negative values count as zero.</param>
    /// <param name="load">Throttle load in [0, 1].</param>
    /// <param name="deltaSeconds">Frame time, which paces the voice fades.</param>
    /// <param name="position">World position, used by spatial options.</param>
    /// <param name="velocity">World velocity for Doppler.</param>
    /// <param name="volume">Extra gain on top of the options' volume, for example to fade the engine out.</param>
    public void Update(IAudioEngine engine, float rpm, float load, float deltaSeconds, Vector3 position = default,
        Vector3 velocity = default, float volume = 1f)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        rpm = float.IsFinite(rpm) ? MathF.Max(rpm, 0f) : 0f;
        load = float.IsFinite(load) ? Math.Clamp(load, 0f, 1f) : 0f;
        var master = _options.Volume * (float.IsFinite(volume) ? MathF.Max(volume, 0f) : 0f);

        float onGain, offGain = 0f;
        if (_hasOffLayers)
            (onGain, offGain) = MathF.SinCos(load * (MathF.PI * 0.5f));
        else
            onGain = OffThrottleVolume + (1f - OffThrottleVolume) * load;

        var maxStep = deltaSeconds / FadeSeconds;
        for (var i = 0; i < _layers.Length; i++)
        {
            ref readonly var layer = ref _layers[i];
            ref var voice = ref _voices[i];
            var target = (layer.OffThrottle ? offGain : onGain) * RpmWeight(i, rpm);
            if (target < AudibleGain)
                target = 0f;

            voice.RestartSeconds = MathF.Max(0f, voice.RestartSeconds - deltaSeconds);
            if (voice.Handle.IsValid && !engine.IsPlaying(voice.Handle))
            {
                // Stolen or stopped by someone else: wait before asking again so two sounds do not steal in turns.
                voice = default;
                voice.RestartSeconds = RestartDelaySeconds;
            }

            var pitch = Math.Clamp(rpm / layer.Rpm, MinPitch, MaxPitch);
            if (!voice.Handle.IsValid)
            {
                if (target == 0f || master == 0f || voice.RestartSeconds > 0f)
                    continue;
                // Starts silent and fades in, so a recording that does not begin at zero cannot click.
                voice.Handle = engine.Play(layer.Clip, _options with
                {
                    Volume = 0f,
                    Pitch = pitch,
                    Loop = true,
                    Position = position,
                    Velocity = velocity
                });
                voice.Gain = 0f;
                voice.SentVolume = 0f;
                voice.SentPitch = pitch;
                voice.SilentSeconds = 0f;
                if (!voice.Handle.IsValid)
                    voice.RestartSeconds = RestartDelaySeconds;
                continue;
            }

            voice.Gain += Math.Clamp(target - voice.Gain, -maxStep, maxStep);
            voice.SilentSeconds = target == 0f && voice.Gain <= 0f ? voice.SilentSeconds + deltaSeconds : 0f;
            if (voice.SilentSeconds >= ReleaseSeconds)
            {
                engine.Stop(voice.Handle);
                voice = default;
                continue;
            }

            var sent = voice.Gain * master;
            if (sent != voice.SentVolume)
                engine.SetVoiceVolume(voice.Handle, voice.SentVolume = sent);
            if (pitch != voice.SentPitch)
                engine.SetVoicePitch(voice.Handle, voice.SentPitch = pitch);
            if (_options.Spatial)
                engine.SetVoicePosition(voice.Handle, position, velocity);
        }
    }

    /// <summary>Stops every voice at once. To fade out instead, keep updating with a falling volume.</summary>
    public void Stop(IAudioEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        for (var i = 0; i < _voices.Length; i++)
        {
            if (_voices[i].Handle.IsValid)
                engine.Stop(_voices[i].Handle);
            _voices[i] = default;
        }
    }

    // Equal-power weight of a layer between its neighbours in the same throttle set; the outermost layers hold.
    private float RpmWeight(int index, float rpm)
    {
        var layer = _layers[index];
        var lower = 0f;
        var upper = float.PositiveInfinity;
        foreach (var other in _layers)
        {
            if (other.OffThrottle != layer.OffThrottle)
                continue;
            if (other.Rpm < layer.Rpm)
                lower = MathF.Max(lower, other.Rpm);
            else if (other.Rpm > layer.Rpm)
                upper = MathF.Min(upper, other.Rpm);
        }

        if (rpm < layer.Rpm)
            return lower == 0f ? 1f : rpm <= lower ? 0f : MathF.Sin((rpm - lower) / (layer.Rpm - lower) * (MathF.PI * 0.5f));
        if (rpm > layer.Rpm)
            return float.IsPositiveInfinity(upper) ? 1f
                : rpm >= upper ? 0f : MathF.Cos((rpm - layer.Rpm) / (upper - layer.Rpm) * (MathF.PI * 0.5f));
        return 1f;
    }
}
