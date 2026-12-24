using System.Numerics;

namespace Smoke.Audio;

/// <summary>Typed numeric identifier for a data-driven audio cue registered in an <see cref="AudioCueTable"/>.</summary>
public readonly record struct AudioCueId(int Value)
{
    public bool IsValid => Value >= 0;
}

/// <summary>Data-driven description of a 2D or 3D audio cue and its playback parameters.</summary>
public readonly record struct AudioCueDefinition(
    AudioClip Clip,
    AudioBus Bus = AudioBus.Sfx,
    float Volume = 1f,
    float Pitch = 1f,
    float MinDistance = 1.5f,
    float MaxDistance = 16f,
    float Rolloff = 1f,
    byte Priority = 160,
    bool Is2D = false,
    Vector3 PositionOffset = default)
{
    public AudioPlayOptions ToPlayOptions(Vector3 position, float volumeScale = 1f, float distanceScale = 1f)
    {
        var vScale = float.IsFinite(volumeScale) ? MathF.Max(0f, volumeScale) : 1f;
        var dScale = float.IsFinite(distanceScale) ? MathF.Max(0f, distanceScale) : 1f;
        var volume = Math.Clamp(Volume * vScale, 0f, 1f);

        if (Is2D)
            return AudioPlayOptions.Create2D(Bus, volume: volume, pitch: Pitch, priority: Priority);

        var maxDist = MathF.Max(MinDistance, MaxDistance * dScale);
        return AudioPlayOptions.Create3D(
            position + PositionOffset,
            Bus,
            volume: volume,
            pitch: Pitch,
            minDistance: MinDistance,
            maxDistance: maxDist,
            rolloff: Rolloff,
            priority: Priority);
    }
}

/// <summary>
/// Allocation-free O(1) lookup table mapping integer cue IDs to <see cref="AudioCueDefinition"/> records.
/// Allows independent gameplay/presentation modules to register cues without editing a central switch statement.
/// </summary>
public sealed class AudioCueTable(int initialCapacity = 32)
{
    private AudioCueDefinition?[] _entries = new AudioCueDefinition?[Math.Max(initialCapacity, 8)];

    public void Register(int cueId, in AudioCueDefinition definition)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cueId);
        ArgumentNullException.ThrowIfNull(definition.Clip);

        if (cueId >= _entries.Length)
        {
            var newSize = _entries.Length;
            while (newSize <= cueId)
                newSize *= 2;
            Array.Resize(ref _entries, newSize);
        }

        _entries[cueId] = definition;
    }

    public void Register(AudioCueId cueId, in AudioCueDefinition definition) =>
        Register(cueId.Value, in definition);

    public bool TryGet(int cueId, out AudioCueDefinition definition)
    {
        if ((uint)cueId < (uint)_entries.Length && _entries[cueId] is { } entry)
        {
            definition = entry;
            return true;
        }

        definition = default;
        return false;
    }

    public bool TryGet(AudioCueId cueId, out AudioCueDefinition definition) =>
        TryGet(cueId.Value, out definition);

    public void CopyTo(AudioCueTable target)
    {
        ArgumentNullException.ThrowIfNull(target);
        for (var i = 0; i < _entries.Length; i++)
        {
            if (_entries[i] is { } entry)
                target.Register(i, in entry);
        }
    }
}
