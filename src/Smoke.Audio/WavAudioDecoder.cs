using System.Buffers;
using System.Buffers.Binary;

namespace Smoke.Audio;

/// <summary>BCL-only Native AOT RIFF/WAVE decoder and PCM-16 encoder.</summary>
public static class WavAudioDecoder
{
    public const int MaxDecodedSamples = 64 * 1024 * 1024;

    // 16 KiB matches an exact ArrayPool<byte>.Shared bucket, fits comfortably in L1 data cache,
    // amortizes FileStream reads, and is trimmed per decode to a multiple of the frame blockAlign.
    private const int WorkBufferSize = 16 * 1024;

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

    private readonly record struct WavFormat(ushort EffectiveFormat, ushort Channels, int SampleRate, ushort BitsPerSample)
    {
        public int BytesPerSample => BitsPerSample / 8;
        public int BlockAlign => Channels * BytesPerSample;
    }

    /// <summary>Loads and decodes a WAV file incrementally using a bounded work buffer.</summary>
    public static AudioClip LoadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, FileOptions.SequentialScan);
        return Decode(stream, Path.GetFileNameWithoutExtension(path));
    }

    /// <summary>
    /// Decodes a single RIFF/WAVE container starting at the current position of <paramref name="stream"/>.
    /// Leaves the stream open and positioned immediately after the declared RIFF container on success.
    /// </summary>
    public static AudioClip Decode(Stream stream, string name = "wav")
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!stream.CanRead)
            throw new ArgumentException("Stream must be readable.", nameof(stream));

        var canSeek = stream.CanSeek;
        long startPosition = 0;
        long streamLength = 0;
        long availableBytes = 0;
        if (canSeek)
        {
            startPosition = stream.Position;
            streamLength = stream.Length;
            availableBytes = streamLength - startPosition;
            if (availableBytes < 12)
                throw new InvalidDataException("Input is not a valid RIFF/WAVE header.");
        }

        Span<byte> riffHeader = stackalloc byte[12];
        if (!TryReadExact(stream, riffHeader))
            throw new InvalidDataException("Input is not a valid RIFF/WAVE header.");

        var containerBytes = ParseRiffHeader(riffHeader);
        long containerEndPosition = 0;
        if (canSeek)
        {
            if (containerBytes > availableBytes)
                throw new InvalidDataException("RIFF/WAVE container is truncated.");
            containerEndPosition = startPosition + containerBytes;
        }

        byte[]? rentedBuffer = null;
        try
        {
            var hasFmt = false;
            WavFormat format = default;
            var hasData = false;
            float[]? samples = null;
            long deferredDataPosition = -1;
            uint deferredDataSize = 0;

            Span<byte> chunkHeader = stackalloc byte[8];
            Span<byte> fmtBuffer = stackalloc byte[40];

            long consumed = 12;
            while (consumed < containerBytes)
            {
                var remaining = containerBytes - consumed;
                if (remaining < 8)
                    throw new InvalidDataException("WAV chunk header is truncated.");

                if (!TryReadExact(stream, chunkHeader))
                    throw new InvalidDataException("WAV chunk header is truncated.");

                consumed += 8;
                remaining -= 8;

                var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.Slice(4, 4));
                if ((long)chunkSize > remaining)
                    throw new InvalidDataException("WAV chunk extends past end of RIFF payload.");

                var padBytes = ((chunkSize & 1u) != 0 && (long)chunkSize < remaining) ? 1L : 0L;

                if (IsChunkId(chunkHeader, (byte)'f', (byte)'m', (byte)'t', (byte)' '))
                {
                    if (hasFmt)
                        throw new InvalidDataException("WAV stream contains multiple 'fmt ' chunks.");
                    if (chunkSize < 16)
                        throw new InvalidDataException("WAV 'fmt ' chunk is truncated.");

                    var toRead = (int)Math.Min(chunkSize, (uint)fmtBuffer.Length);
                    var fmtSlice = fmtBuffer.Slice(0, toRead);
                    if (!TryReadExact(stream, fmtSlice))
                        throw new InvalidDataException("WAV 'fmt ' chunk is truncated.");

                    format = ParseFormatChunk(fmtSlice);
                    hasFmt = true;

                    var extraAndPad = ((long)chunkSize - toRead) + padBytes;
                    SkipBytes(stream, extraAndPad, canSeek, ref rentedBuffer);
                    consumed += (long)chunkSize + padBytes;
                }
                else if (IsChunkId(chunkHeader, (byte)'d', (byte)'a', (byte)'t', (byte)'a'))
                {
                    if (hasData)
                        throw new InvalidDataException("WAV stream contains multiple 'data' chunks.");
                    hasData = true;

                    if (hasFmt)
                    {
                        samples = DecodeDataFromStream(stream, format, chunkSize, ref rentedBuffer);
                        SkipBytes(stream, padBytes, canSeek, ref rentedBuffer);
                    }
                    else
                    {
                        if (!canSeek)
                            throw new InvalidDataException("WAV 'data' chunk appeared before 'fmt ' chunk on a non-seekable stream.");

                        deferredDataPosition = stream.Position;
                        deferredDataSize = chunkSize;
                        SkipBytes(stream, (long)chunkSize + padBytes, canSeek, ref rentedBuffer);
                    }

                    consumed += (long)chunkSize + padBytes;
                }
                else
                {
                    SkipBytes(stream, (long)chunkSize + padBytes, canSeek, ref rentedBuffer);
                    consumed += (long)chunkSize + padBytes;
                }
            }

            if (!hasFmt || !hasData)
                throw new InvalidDataException("WAV stream is missing required 'fmt ' or 'data' chunk.");

            if (samples is null)
            {
                if (stream.Seek(deferredDataPosition, SeekOrigin.Begin) != deferredDataPosition)
                    throw new InvalidDataException("WAV stream seek did not reach expected data position.");

                samples = DecodeDataFromStream(stream, format, deferredDataSize, ref rentedBuffer);

                if (stream.Seek(containerEndPosition, SeekOrigin.Begin) != containerEndPosition)
                    throw new InvalidDataException("WAV stream seek did not reach end of RIFF container.");
            }

            return AudioClip.CreateFromOwned(name, format.SampleRate, format.Channels, samples);
        }
        finally
        {
            if (rentedBuffer is not null)
                ArrayPool<byte>.Shared.Return(rentedBuffer);
        }
    }

    /// <summary>Decodes a single RIFF/WAVE container directly from a memory span without copying the input.</summary>
    public static AudioClip Decode(ReadOnlySpan<byte> data, string name = "wav")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (data.Length < 12)
            throw new InvalidDataException("Input is not a valid RIFF/WAVE header.");

        var containerBytes = ParseRiffHeader(data.Slice(0, 12));
        if (containerBytes > data.Length)
            throw new InvalidDataException("RIFF/WAVE container is truncated.");

        var endLimit = (int)containerBytes;

        var hasFmt = false;
        WavFormat format = default;
        var hasData = false;
        var dataOffset = 0;
        uint dataSize = 0;

        var offset = 12;
        while (offset < endLimit)
        {
            var remaining = endLimit - offset;
            if (remaining < 8)
                throw new InvalidDataException("WAV chunk header is truncated.");

            var chunkHeader = data.Slice(offset, 8);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.Slice(4, 4));
            var payloadOffset = offset + 8;
            var remainingAfterHeader = remaining - 8;
            if ((long)chunkSize > remainingAfterHeader)
                throw new InvalidDataException("WAV chunk extends past end of RIFF payload.");

            var payload = data.Slice(payloadOffset, (int)chunkSize);
            if (IsChunkId(chunkHeader, (byte)'f', (byte)'m', (byte)'t', (byte)' '))
            {
                if (hasFmt)
                    throw new InvalidDataException("WAV stream contains multiple 'fmt ' chunks.");
                format = ParseFormatChunk(payload);
                hasFmt = true;
            }
            else if (IsChunkId(chunkHeader, (byte)'d', (byte)'a', (byte)'t', (byte)'a'))
            {
                if (hasData)
                    throw new InvalidDataException("WAV stream contains multiple 'data' chunks.");
                dataOffset = payloadOffset;
                dataSize = chunkSize;
                hasData = true;
            }

            var padBytes = ((chunkSize & 1u) != 0 && (long)chunkSize < remainingAfterHeader) ? 1 : 0;
            offset = payloadOffset + (int)chunkSize + padBytes;
        }

        if (!hasFmt || !hasData)
            throw new InvalidDataException("WAV stream is missing required 'fmt ' or 'data' chunk.");

        var totalSamples = ValidateAndComputeSampleCount(format, dataSize);
        var samples = new float[totalSamples];
        var raw = data.Slice(dataOffset, (int)dataSize);
        DecodeSamples(raw, format.EffectiveFormat, format.BitsPerSample, samples);
        return AudioClip.CreateFromOwned(name, format.SampleRate, format.Channels, samples);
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

    private static long ParseRiffHeader(ReadOnlySpan<byte> header)
    {
        if (header[0] != (byte)'R' || header[1] != (byte)'I' || header[2] != (byte)'F' || header[3] != (byte)'F' ||
            header[8] != (byte)'W' || header[9] != (byte)'A' || header[10] != (byte)'V' || header[11] != (byte)'E')
        {
            throw new InvalidDataException("Input is not a valid RIFF/WAVE header.");
        }

        var riffDeclaredSize = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
        if (riffDeclaredSize < 4)
            throw new InvalidDataException("RIFF/WAVE container size is truncated.");

        return 8L + riffDeclaredSize;
    }

    private static bool IsChunkId(ReadOnlySpan<byte> header, byte b0, byte b1, byte b2, byte b3) =>
        header[0] == b0 && header[1] == b1 && header[2] == b2 && header[3] == b3;

    private static WavFormat ParseFormatChunk(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 16)
            throw new InvalidDataException("WAV 'fmt ' chunk is truncated.");

        var formatTag = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(0, 2));
        var channels = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2));
        var rawRate = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
        var bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(14, 2));

        if (channels is not (1 or 2))
            throw new InvalidDataException($"Unsupported WAV channel count {channels}; only mono and stereo are supported.");
        if (rawRate is 0 or > int.MaxValue)
            throw new InvalidDataException($"Invalid WAV sample rate {rawRate}.");

        ushort effectiveFormat;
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

        return new WavFormat(effectiveFormat, channels, (int)rawRate, bitsPerSample);
    }

    private static int ValidateAndComputeSampleCount(WavFormat format, uint dataSize)
    {
        var bytesPerSample = format.BytesPerSample;
        var blockAlign = format.BlockAlign;
        if (dataSize == 0 || dataSize % (uint)blockAlign != 0)
            throw new InvalidDataException("WAV 'data' chunk length does not align cleanly with sample frames.");

        var totalSamples = (long)dataSize / bytesPerSample;
        if (totalSamples > MaxDecodedSamples)
            throw new InvalidDataException($"WAV sample count {totalSamples} exceeds limit {MaxDecodedSamples}.");

        return (int)totalSamples;
    }

    private static float[] DecodeDataFromStream(Stream stream, WavFormat format, uint dataSize, ref byte[]? rentedBuffer)
    {
        var totalSamples = ValidateAndComputeSampleCount(format, dataSize);
        var samples = new float[totalSamples];

        var bytesPerSample = format.BytesPerSample;
        var blockAlign = format.BlockAlign;
        var maxChunkBytes = (WorkBufferSize / blockAlign) * blockAlign;

        rentedBuffer ??= ArrayPool<byte>.Shared.Rent(WorkBufferSize);
        var rawBuffer = rentedBuffer.AsSpan(0, maxChunkBytes);

        var remainingBytes = (long)dataSize;
        var sampleOffset = 0;
        while (remainingBytes > 0)
        {
            var chunkBytes = (int)Math.Min(remainingBytes, maxChunkBytes);
            var rawSlice = rawBuffer.Slice(0, chunkBytes);
            if (!TryReadExact(stream, rawSlice))
                throw new InvalidDataException("WAV 'data' chunk is truncated.");

            var chunkSamples = chunkBytes / bytesPerSample;
            DecodeSamples(rawSlice, format.EffectiveFormat, format.BitsPerSample, samples.AsSpan(sampleOffset, chunkSamples));

            sampleOffset += chunkSamples;
            remainingBytes -= chunkBytes;
        }

        return samples;
    }

    private static bool TryReadExact(Stream stream, Span<byte> destination)
    {
        var totalRead = 0;
        while (totalRead < destination.Length)
        {
            var read = stream.Read(destination.Slice(totalRead));
            if (read == 0)
                return false;
            totalRead += read;
        }

        return true;
    }

    private static void SkipBytes(Stream stream, long byteCount, bool canSeek, ref byte[]? rentedBuffer)
    {
        if (byteCount == 0)
            return;

        if (canSeek)
        {
            var currentPosition = stream.Position;
            if (byteCount > stream.Length - currentPosition)
                throw new InvalidDataException("WAV stream ended unexpectedly while skipping chunk data.");

            var target = currentPosition + byteCount;
            var landed = stream.Seek(byteCount, SeekOrigin.Current);
            if (landed != target)
                throw new InvalidDataException("WAV stream seek did not reach expected position.");
            return;
        }

        rentedBuffer ??= ArrayPool<byte>.Shared.Rent(WorkBufferSize);
        var scratch = rentedBuffer.AsSpan(0, WorkBufferSize);
        var remaining = byteCount;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(remaining, scratch.Length);
            var read = stream.Read(scratch.Slice(0, toRead));
            if (read == 0)
                throw new InvalidDataException("WAV stream ended unexpectedly while skipping chunk data.");
            remaining -= read;
        }
    }

    private static void DecodeSamples(ReadOnlySpan<byte> raw, ushort format, ushort bitsPerSample, Span<float> destination)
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
