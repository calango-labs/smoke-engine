using System.Numerics;

namespace Smoke.Audio;

/// <summary>Portable 3D spatial audio playback and submix bus interface.</summary>
public interface IAudioEngine : IDisposable
{
    int SampleRate { get; }
    string BackendName { get; }
    bool IsHardwareActive { get; }

    AudioListener Listener { get; set; }
    AudioReverbSettings Reverb { get; set; }
    AudioDesensitizationState AuditoryDesensitization { get; set; }

    float GetBusVolume(AudioBus bus);
    void SetBusVolume(AudioBus bus, float volume);
    bool IsBusMuted(AudioBus bus);
    void SetBusMuted(AudioBus bus, bool muted);
    void SetBusPaused(AudioBus bus, bool paused);

    AudioVoiceHandle Play(AudioClip clip, in AudioPlayOptions options);
    AudioVoiceHandle PlayStream(IAudioStreamSource source, in AudioPlayOptions options);
    bool IsPlaying(AudioVoiceHandle handle);
    void Stop(AudioVoiceHandle handle);
    void StopBus(AudioBus bus);
    void StopAll();

    void SetPaused(AudioVoiceHandle handle, bool paused);
    void SetVoicePosition(AudioVoiceHandle handle, Vector3 position, Vector3 velocity = default);
    void SetVoiceVolume(AudioVoiceHandle handle, float volume);
    void SetVoicePitch(AudioVoiceHandle handle, float pitch);
    void SetVoiceOcclusion(AudioVoiceHandle handle, float occlusion);

    AudioMixerStats GetStats();
}
