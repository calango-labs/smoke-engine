namespace Smoke.Audio;

/// <summary>Maintains a looped non-spatial voice across updates.</summary>
public struct AudioLoop
{
    private AudioVoiceHandle _voice;
    private float _volume;

    public void Update(IAudioEngine engine, AudioClip clip, AudioBus bus, float volume, byte priority, float occlusion)
    {
        if (!engine.IsPlaying(_voice))
            _voice = engine.Play(clip, AudioPlayOptions.Create2D(bus, volume: volume, loop: true, priority: priority));
        else if (volume != _volume)
            engine.SetVoiceVolume(_voice, volume);

        engine.SetVoiceOcclusion(_voice, occlusion);
        _volume = volume;
    }

    public void Stop(IAudioEngine engine)
    {
        if (!engine.IsPlaying(_voice))
            return;
        engine.Stop(_voice);
        _voice = AudioVoiceHandle.Invalid;
    }
}
