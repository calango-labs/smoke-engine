using Smoke.Audio.Vorbis;

namespace Smoke.Audio;

/// <summary>
/// Pure-C#, BCL-only, Native AOT-safe Ogg Vorbis I streaming decoder (<see cref="IAudioStreamSource"/>)
/// for high-fidelity compressed music, ambience, and dialogue with zero per-block heap allocations.
/// </summary>
public sealed class OggVorbisStreamSource : IAudioStreamSource
{
    private readonly VorbisDecoderCore _decoder;
    private bool _disposed;

    public OggVorbisStreamSource(ReadOnlyMemory<byte> oggData)
    {
        if (oggData.IsEmpty)
            throw new InvalidDataException("Ogg Vorbis stream is empty.");

        _decoder = new VorbisDecoderCore(oggData);
    }

    /// <summary>Loads an <c>.ogg</c> file into memory and opens a zero-allocation streaming decoder over it.</summary>
    public static OggVorbisStreamSource FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new OggVorbisStreamSource(File.ReadAllBytes(path));
    }

    public int SampleRate => _decoder.SampleRate;
    public int Channels => _decoder.Channels;

    public int ReadFrames(Span<float> interleavedOutput, bool loop)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _decoder.ReadFrames(interleavedOutput, loop);
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _decoder.Reset();
    }

    public void Dispose()
    {
        _disposed = true;
    }
}

/// <summary>
/// Pure-C#, BCL-only, Native AOT-safe Ogg Vorbis I decoder producing immutable <see cref="AudioClip"/> instances.
/// Optional and trim-friendly: games that only use WAV or IMA-ADPCM do not pay for Vorbis code in Native AOT builds.
/// </summary>
public static class OggVorbisDecoder
{
    public const int MaxDecodedSamples = WavAudioDecoder.MaxDecodedSamples;

    /// <summary>Loads and decodes an Ogg Vorbis (<c>.ogg</c>) file into an <see cref="AudioClip"/>.</summary>
    public static AudioClip LoadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = File.ReadAllBytes(path);
        return Decode(bytes, Path.GetFileNameWithoutExtension(path));
    }

    /// <summary>Decodes an Ogg Vorbis stream into an <see cref="AudioClip"/>.</summary>
    public static AudioClip Decode(Stream stream, string name = "ogg")
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!stream.CanRead)
            throw new ArgumentException("Stream must be readable.", nameof(stream));

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Decode(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), name);
    }

    /// <summary>Decodes an in-memory Ogg Vorbis payload into an <see cref="AudioClip"/>.</summary>
    public static AudioClip Decode(ReadOnlyMemory<byte> data, string name = "ogg")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var source = new OggVorbisStreamSource(data);

        const int ChunkFrames = 4096;
        var channels = source.Channels;
        var chunkSamples = ChunkFrames * channels;
        var output = new float[chunkSamples * 2];
        var totalSamples = 0;

        while (true)
        {
            if (totalSamples + chunkSamples > output.Length)
            {
                var nextLength = Math.Min(MaxDecodedSamples + channels, output.Length * 2);
                if (nextLength <= output.Length)
                    throw new InvalidDataException($"Ogg Vorbis decoded sample count exceeds limit {MaxDecodedSamples}.");
                Array.Resize(ref output, nextLength);
            }

            var framesRead = source.ReadFrames(output.AsSpan(totalSamples, chunkSamples), loop: false);
            if (framesRead == 0)
                break;

            totalSamples += framesRead * channels;
            if (totalSamples > MaxDecodedSamples)
                throw new InvalidDataException($"Ogg Vorbis decoded sample count {totalSamples} exceeds limit {MaxDecodedSamples}.");
        }

        if (totalSamples == 0)
            throw new InvalidDataException("Ogg Vorbis stream decoded zero audio frames.");

        if (output.Length != totalSamples)
            Array.Resize(ref output, totalSamples);

        return AudioClip.CreateFromOwned(name, source.SampleRate, channels, output);
    }
}
