namespace Smoke.Audio;

/// <summary>Generational handle identifying a playing voice inside an <see cref="IAudioEngine"/>.</summary>
public readonly record struct AudioVoiceHandle(uint Index, uint Generation)
{
    public static AudioVoiceHandle Invalid => default;
    public bool IsValid => Generation != 0;
}
