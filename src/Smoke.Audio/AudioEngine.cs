using Smoke.Audio.Backends;
using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Audio;

/// <summary>Real-time software 3D audio engine backed by WASAPI (Windows), CoreAudio (macOS), or a headless sink.</summary>
public sealed class AudioEngine : IAudioEngine
{
    private readonly AudioMixer _mixer;
    private readonly IAudioOutput _output;
    private bool _disposed;

    private AudioEngine(AudioMixer mixer, IAudioOutput output)
    {
        _mixer = mixer;
        _output = output;
    }

    public int SampleRate => _mixer.SampleRate;
    public string BackendName => _output.BackendName;
    public bool IsHardwareActive => _output.IsActive;

    public AudioListener Listener
    {
        get => _mixer.Listener;
        set => _mixer.Listener = value;
    }

    public AudioReverbSettings Reverb
    {
        get => _mixer.Reverb;
        set => _mixer.Reverb = value;
    }

    public AudioDesensitizationState AuditoryDesensitization
    {
        get => _mixer.AuditoryDesensitization;
        set => _mixer.AuditoryDesensitization = value;
    }

    /// <summary>
    /// Creates an audio engine using the host OS audio backend, falling back cleanly to a silent null output when
    /// no hardware endpoint is available.
    /// </summary>
    public static AudioEngine CreateDefault(
        int maxVoices = AudioMixer.DefaultMaxVoices,
        int sampleRate = AudioMixer.DefaultSampleRate,
        Action<string>? diagnosticHandler = null)
    {
        var mixer = new AudioMixer(maxVoices, sampleRate);
        IAudioOutput output;
        if (OperatingSystem.IsWindows())
        {
            output = WasapiAudioOutput.TryCreate(mixer, diagnosticHandler, out var wasapi) && wasapi is not null
                ? wasapi
                : new NullAudioOutput(mixer);
        }
        else if (OperatingSystem.IsMacOS())
        {
            output = CoreAudioOutput.TryCreate(mixer, diagnosticHandler, out var coreAudio) && coreAudio is not null
                ? coreAudio
                : new NullAudioOutput(mixer);
        }
        else
        {
            diagnosticHandler?.Invoke("Audio hardware output is unavailable on this platform; using NullAudioOutput.");
            output = new NullAudioOutput(mixer);
        }

        return new AudioEngine(mixer, output);
    }

    /// <summary>Creates a deterministic headless audio engine suitable for unit tests and profiling without an audio device.</summary>
    public static AudioEngine CreateHeadless(
        int maxVoices = AudioMixer.DefaultMaxVoices,
        int sampleRate = AudioMixer.DefaultSampleRate)
    {
        var mixer = new AudioMixer(maxVoices, sampleRate);
        return new AudioEngine(mixer, new NullAudioOutput(mixer));
    }

    public float GetBusVolume(AudioBus bus) => _mixer.GetBusVolume(bus);
    public void SetBusVolume(AudioBus bus, float volume) => _mixer.SetBusVolume(bus, volume);
    public bool IsBusMuted(AudioBus bus) => _mixer.IsBusMuted(bus);
    public void SetBusMuted(AudioBus bus, bool muted) => _mixer.SetBusMuted(bus, muted);
    public void SetBusPaused(AudioBus bus, bool paused) => _mixer.SetBusPaused(bus, paused);

    public AudioVoiceHandle Play(AudioClip clip, in AudioPlayOptions options)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _mixer.Play(clip, in options);
    }

    public AudioVoiceHandle PlayStream(IAudioStreamSource source, in AudioPlayOptions options)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _mixer.PlayStream(source, in options);
    }

    public bool IsPlaying(AudioVoiceHandle handle) => !_disposed && _mixer.IsPlaying(handle);
    public void Stop(AudioVoiceHandle handle) => _mixer.Stop(handle);
    public void StopBus(AudioBus bus) => _mixer.StopBus(bus);
    public void StopAll() => _mixer.StopAll();
    public void SetPaused(AudioVoiceHandle handle, bool paused) => _mixer.SetPaused(handle, paused);
    public void SetVoicePosition(AudioVoiceHandle handle, Vector3 position, Vector3 velocity = default) =>
        _mixer.SetVoicePosition(handle, position, velocity);
    public void SetVoiceVolume(AudioVoiceHandle handle, float volume) => _mixer.SetVoiceVolume(handle, volume);
    public void SetVoicePitch(AudioVoiceHandle handle, float pitch) => _mixer.SetVoicePitch(handle, pitch);
    public void SetVoiceOcclusion(AudioVoiceHandle handle, float occlusion) => _mixer.SetVoiceOcclusion(handle, occlusion);
    public void SetSpatialVoiceParameters(AudioVoiceHandle handle, Vector3 position, float volume, float pitch, Vector3 velocity = default) =>
        _mixer.SetSpatialVoiceParameters(handle, position, volume, pitch, velocity);

    public AudioMixerStats GetStats() => _mixer.GetStats(_output.BackendName, _output.IsActive, _output.UnderrunCount);

    /// <summary>Renders interleaved stereo float32 frames directly from the underlying mixer (headless testing and profiling).</summary>
    public void RenderHeadless(Span<float> interleavedStereo)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _mixer.Render(interleavedStereo);
    }

    /// <summary>
    /// Advances the mixer by <paramref name="elapsedSeconds"/> of audio time when no audio device is driving it, so voices
    /// progress and one-shots finish exactly as on a real device that discards its samples. Does nothing when a hardware
    /// backend is active, because the device clock pulls the mixer itself.
    /// </summary>
    public void Advance(double elapsedSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(elapsedSeconds);
        if (_output is NullAudioOutput nullOutput)
            nullOutput.Advance(elapsedSeconds);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _output.Dispose();
        _mixer.StopAll();
    }
}
