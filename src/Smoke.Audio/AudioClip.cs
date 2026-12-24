namespace Smoke.Audio;

/// <summary>Immutable normalized float32 PCM audio clip (mono or interleaved stereo).</summary>
public sealed class AudioClip
{
    private readonly float[] _samples;

    public AudioClip(string name, int sampleRate, int channels, ReadOnlySpan<float> samples)
        : this(name, sampleRate, channels, samples.ToArray(), takeOwnership: true)
    {
    }

    private AudioClip(string name, int sampleRate, int channels, float[] samples, bool takeOwnership)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (channels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(channels), "Audio clips support 1 (mono) or 2 (stereo) channels.");
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Length == 0 || samples.Length % channels != 0)
            throw new ArgumentException("Audio clip sample count must be non-empty and divisible by channel count.", nameof(samples));

        Name = name;
        SampleRate = sampleRate;
        Channels = channels;
        _samples = takeOwnership ? samples : samples.ToArray();
        FrameCount = _samples.Length / channels;
        DurationSeconds = FrameCount / (float)sampleRate;
    }

    public string Name { get; }
    public int SampleRate { get; }
    public int Channels { get; }
    public int FrameCount { get; }
    public float DurationSeconds { get; }
    public ReadOnlyMemory<float> Samples => _samples;

    /// <summary>Creates a clip taking ownership of a pre-allocated sample buffer without copying.</summary>
    public static AudioClip CreateFromOwned(string name, int sampleRate, int channels, float[] samples) =>
        new(name, sampleRate, channels, samples, takeOwnership: true);

    internal ReadOnlySpan<float> SampleSpan => _samples;
}
