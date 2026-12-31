namespace Smoke.Audio;

/// <summary>Maintains a looped non-spatial voice across updates.</summary>
public struct AudioLoop
{
    private AudioVoiceHandle _voice;
    private float _volume;
    private float _pitch;

    public void Update(IAudioEngine engine, AudioClip clip, AudioBus bus, float volume, byte priority, float occlusion,
        float pitch = 1f)
    {
        if (!engine.IsPlaying(_voice))
        {
            _voice = engine.Play(clip, AudioPlayOptions.Create2D(bus, volume: volume, pitch: pitch, loop: true,
                priority: priority));
        }
        else
        {
            if (volume != _volume)
                engine.SetVoiceVolume(_voice, volume);
            if (pitch != _pitch)
                engine.SetVoicePitch(_voice, pitch);
        }

        engine.SetVoiceOcclusion(_voice, occlusion);
        _volume = volume;
        _pitch = pitch;
    }

    public void Stop(IAudioEngine engine)
    {
        if (!engine.IsPlaying(_voice))
            return;
        engine.Stop(_voice);
        _voice = AudioVoiceHandle.Invalid;
    }
}
