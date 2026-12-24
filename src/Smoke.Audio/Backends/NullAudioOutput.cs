namespace Smoke.Audio.Backends;

/// <summary>
/// Output sink for hosts without an audio device. It owns no thread; callers drive it through <see cref="Advance"/>,
/// which renders the mixer at the configured sample rate and discards the samples so voice state keeps moving.
/// </summary>
internal sealed class NullAudioOutput(AudioMixer mixer) : IAudioOutput
{
    private const int ScratchFrames = 1024;

    private readonly float[] _scratch = new float[ScratchFrames * 2];
    private double _pendingFrames;

    public string BackendName => "Null";
    public int SampleRate => mixer.SampleRate;
    public bool IsActive => false;
    public long UnderrunCount => 0;

    /// <summary>Renders and discards <paramref name="elapsedSeconds"/> of audio, carrying fractional frames to the next call.</summary>
    public void Advance(double elapsedSeconds)
    {
        _pendingFrames += elapsedSeconds * mixer.SampleRate;
        var frames = (long)_pendingFrames;
        _pendingFrames -= frames;
        while (frames > 0)
        {
            var chunk = (int)Math.Min(frames, ScratchFrames);
            mixer.Render(_scratch.AsSpan(0, chunk * 2));
            frames -= chunk;
        }
    }

    public void Dispose() { }
}
