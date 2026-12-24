namespace Smoke.Audio;

/// <summary>Mixer submix bus routed into <see cref="Master"/>.</summary>
public enum AudioBus : byte
{
    Master = 0,
    Sfx = 1,
    Ambient = 2,
    UI = 3
}

internal static class AudioBusConstants
{
    public const int Count = 4;

    public static void Validate(AudioBus bus)
    {
        if ((uint)bus >= Count)
            throw new ArgumentOutOfRangeException(nameof(bus), $"Unknown audio bus {bus}.");
    }
}
