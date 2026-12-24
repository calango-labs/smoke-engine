using System.Buffers.Binary;

namespace Smoke.Audio;

/// <summary>BCL-only Native AOT RIFF/WAVE decoder and PCM-16 encoder.</summary>
public static class WavAudioDecoder
{
    public const int MaxDecodedSamples = 64 * 1024 * 1024;

    private const ushort FormatPcm = 1;
    private const ushort FormatIeeeFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;

    private static ReadOnlySpan<byte> SubFormatPcm =>
    [
        0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00,
        0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71
    ];

    private static ReadOnlySpan<byte> SubFormatIeeeFloat =>
    [
        0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00,
        0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71
    ];

    public static AudioClip LoadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = File.ReadAllBytes(path);
        return Decode(bytes, Path.GetFileNameWithoutExtension(path));
    }

    public static AudioClip Decode(Stream stream, string name = "wav")
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return Decode(copy.GetBuffer().AsSpan(0, (int)copy.Length), name);
    }

    public static AudioClip Decode(ReadOnlySpan<byte> data, string name = "wav")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (data.Length < 12 ||
            data[0] != (byte)'R' || data[1] != (byte)'I' || data[2] != (byte)'F' || data[3] != (byte)'F' ||
            data[8] != (byte)'W' || data[9] != (byte)'A' || data[10] != (byte)'V' || data[11] != (byte)'E')
        {
            throw new InvalidDataException("Input is not a valid RIFF/WAVE header.");
        }

        var riffDeclaredSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        var endLimit = (int)Math.Min((long)data.Length, 8L + riffDeclaredSize);
        if (endLimit < 12)
            throw new InvalidDataException("RIFF/WAVE container size is truncated.");

        var hasFmt = false;
        ushort effectiveFormat = 0;
        ushort channels = 0;
        int sampleRate = 0;
        ushort bitsPerSample = 0;
        var hasData = false;
        var dataOffset = 0;
        var dataLength = 0;

        var offset = 12;
        while (offset + 8 <= endLimit)
        {
            var chunkId = data.Slice(offset, 4);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
            var payloadOffset = offset + 8;
            if ((long)payloadOffset + chunkSize > endLimit)
                throw new InvalidDataException("WAV chunk extends past end of RIFF payload.");

            var payload = data.Slice(payloadOffset, (int)chunkSize);
            if (chunkId[0] == (byte)'f' && chunkId[1] == (byte)'m' && chunkId[2] == (byte)'t' && chunkId[3] == (byte)' ')
            {
                if (payload.Length < 16)
                    throw new InvalidDataException("WAV 'fmt ' chunk is truncated.");

                var formatTag = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(0, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2));
                var rawRate = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(14, 2));

                if (channels is not (1 or 2))
                    throw new InvalidDataException($"Unsupported WAV channel count {channels}; only mono and stereo are supported.");
                if (rawRate is 0 or > int.MaxValue)
                    throw new InvalidDataException($"Invalid WAV sample rate {rawRate}.");
                sampleRate = (int)rawRate;

                if (formatTag == FormatExtensible)
                {
                    if (payload.Length < 40)
                        throw new InvalidDataException("WAVE_FORMAT_EXTENSIBLE 'fmt ' chunk is truncated.");
                    var subFormat = payload.Slice(24, 16);
                    if (subFormat.SequenceEqual(SubFormatPcm))
                        effectiveFormat = FormatPcm;
                    else if (subFormat.SequenceEqual(SubFormatIeeeFloat))
                        effectiveFormat = FormatIeeeFloat;
                    else
                        throw new InvalidDataException("Unsupported WAVE_FORMAT_EXTENSIBLE SubFormat.");
                }
                else if (formatTag is FormatPcm or FormatIeeeFloat)
                {
                    effectiveFormat = formatTag;
                }
                else
                {
                    throw new InvalidDataException($"Unsupported WAV format tag 0x{formatTag:X4}.");
                }

                if (effectiveFormat == FormatPcm && bitsPerSample is not (8 or 16 or 24 or 32))
                    throw new InvalidDataException($"Unsupported PCM bit depth {bitsPerSample}.");
                if (effectiveFormat == FormatIeeeFloat && bitsPerSample != 32)
                    throw new InvalidDataException($"Unsupported IEEE float bit depth {bitsPerSample}.");

                hasFmt = true;
            }
            else if (chunkId[0] == (byte)'d' && chunkId[1] == (byte)'a' && chunkId[2] == (byte)'t' && chunkId[3] == (byte)'a')
            {
                dataOffset = payloadOffset;
                dataLength = (int)chunkSize;
                hasData = true;
            }

            var paddedSize = (long)chunkSize + (chunkSize & 1u);
            var nextOffset = payloadOffset + paddedSize;
            if (nextOffset > endLimit)
                break;
            offset = (int)nextOffset;
        }

        if (!hasFmt || !hasData)
            throw new InvalidDataException("WAV stream is missing required 'fmt ' or 'data' chunk.");

        var bytesPerSample = bitsPerSample / 8;
        var blockAlign = channels * bytesPerSample;
        if (dataLength == 0 || dataLength % blockAlign != 0)
            throw new InvalidDataException("WAV 'data' chunk length does not align cleanly with sample frames.");

        var totalSamples = dataLength / bytesPerSample;
        if (totalSamples > MaxDecodedSamples)
            throw new InvalidDataException($"WAV sample count {totalSamples} exceeds limit {MaxDecodedSamples}.");

        var samples = new float[totalSamples];
        var raw = data.Slice(dataOffset, dataLength);
        DecodeSamples(raw, effectiveFormat, bitsPerSample, samples);
        return AudioClip.CreateFromOwned(name, sampleRate, channels, samples);
    }

    /// <summary>Encodes an <see cref="AudioClip"/> as a standard 16-bit PCM WAV byte array.</summary>
    public static byte[] EncodePcm16(AudioClip clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        var source = clip.SampleSpan;
        var dataBytes = source.Length * 2;
        var output = new byte[44 + dataBytes];
        var span = output.AsSpan();

        output[0] = (byte)'R'; output[1] = (byte)'I'; output[2] = (byte)'F'; output[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), (uint)(36 + dataBytes));
        output[8] = (byte)'W'; output[9] = (byte)'A'; output[10] = (byte)'V'; output[11] = (byte)'E';

        output[12] = (byte)'f'; output[13] = (byte)'m'; output[14] = (byte)'t'; output[15] = (byte)' ';
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), FormatPcm);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(22, 2), (ushort)clip.Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), (uint)clip.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), (uint)(clip.SampleRate * clip.Channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), (ushort)(clip.Channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), 16);

        output[36] = (byte)'d'; output[37] = (byte)'a'; output[38] = (byte)'t'; output[39] = (byte)'a';
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), (uint)dataBytes);

        for (var i = 0; i < source.Length; i++)
        {
            var clamped = Math.Clamp(source[i], -1f, 1f);
            var scaled = clamped < 0f
                ? (short)MathF.Round(clamped * 32768f)
                : (short)MathF.Round(clamped * 32767f);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(44 + i * 2, 2), scaled);
        }

        return output;
    }

    private static void DecodeSamples(ReadOnlySpan<byte> raw, ushort format, ushort bitsPerSample, float[] destination)
    {
        if (format == FormatIeeeFloat)
        {
            for (var i = 0; i < destination.Length; i++)
            {
                var value = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(i * 4, 4));
                destination[i] = float.IsFinite(value) ? value : 0f;
            }
            return;
        }

        switch (bitsPerSample)
        {
            case 8:
                for (var i = 0; i < destination.Length; i++)
                    destination[i] = (raw[i] - 128) * (1f / 128f);
                break;
            case 16:
                for (var i = 0; i < destination.Length; i++)
                    destination[i] = BinaryPrimitives.ReadInt16LittleEndian(raw.Slice(i * 2, 2)) * (1f / 32768f);
                break;
            case 24:
                for (var i = 0; i < destination.Length; i++)
                {
                    var o = i * 3;
                    var sample = raw[o] | (raw[o + 1] << 8) | ((sbyte)raw[o + 2] << 16);
                    destination[i] = sample * (1f / 8388608f);
                }
                break;
            case 32:
                for (var i = 0; i < destination.Length; i++)
                    destination[i] = (float)(BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(i * 4, 4)) * (1.0 / 2147483648.0));
                break;
        }
    }
}
