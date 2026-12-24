using Smoke.Extensions;

namespace Smoke.Audio;

/// <summary>
/// Transient auditory desensitization state applied to the non-UI mix (muffling, low-frequency ringing, and ambient attenuation).
/// </summary>
public readonly record struct AudioDesensitizationState(
    float Intensity01,
    float RingingGain01,
    float AmbientAttenuation01)
{
    public static AudioDesensitizationState None => new(0f, 0f, 0f);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Intensity01);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(RingingGain01);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(AmbientAttenuation01);
    }
}
