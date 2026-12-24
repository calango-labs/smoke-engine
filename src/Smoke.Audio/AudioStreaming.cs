using System.Buffers.Binary;

namespace Smoke.Audio;

/// <summary>
/// Streaming PCM source consumed block-by-block by <see cref="AudioMixer"/> without per-block allocations.
/// </summary>
public interface IAudioStreamSource : IDisposable
{
    int SampleRate { get; }
    int Channels { get; }

    /// <summary>
    /// Decodes up to <c>interleavedOutput.Length / Channels</c> frames into <paramref name="interleavedOutput"/>.
    /// Returns the number of frames written; <c>0</c> indicates end-of-stream when <paramref name="loop"/> is false.
    /// </summary>
    int ReadFrames(Span<float> interleavedOutput, bool loop);

    /// <summary>Resets playback to the beginning of the stream.</summary>
    void Reset();
}

/// <summary>
/// Pure-C#, BCL-only, Native AOT-safe 4-bit IMA-ADPCM codec (~4:1 compression vs 16-bit PCM)
/// for compact ambient loops, music, and dialogue streaming.
/// </summary>
public static class ImaAdpcmCodec
{
    private static readonly int[] IndexTable =
    [
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8
    ];

    private static readonly int[] StepTable =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
        19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
        50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
        130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
        337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
        876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
        2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
        5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    ];

    /// <summary>Magic header for Smoke compressed streaming audio (<c>SMKA</c>).</summary>
    public const uint Magic = 0x414B4D53u; // "SMKA" little-endian
    public const int HeaderSizeBytes = 16;

    /// <summary>
    /// Encodes mono float32 PCM samples in <c>[-1, 1]</c> into a compact <c>SMKA</c> IMA-ADPCM byte payload.
    /// </summary>
    public static byte[] EncodeMono(ReadOnlySpan<float> samples, int sampleRate)
    {
        if (samples.IsEmpty)
            throw new ArgumentException("Audio samples must not be empty.", nameof(samples));
        if (sampleRate is < 8000 or > 192000)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        var sampleCount = samples.Length;
        var nibbleSamples = Math.Max(0, sampleCount - 1);
        var nibbleBytes = (nibbleSamples + 1) / 2;
        // Header (16 bytes) + initial predictor (2 bytes) + initial step index (1 byte) + nibbles.
        var output = new byte[HeaderSizeBytes + 3 + nibbleBytes];

        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), Magic);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(8, 4), 1); // channels
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(12, 4), sampleCount);

        var predictor = FloatToInt16(samples[0]);
        var stepIndex = 0;
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(HeaderSizeBytes, 2), (short)predictor);
        output[HeaderSizeBytes + 2] = (byte)stepIndex;

        var dataOffset = HeaderSizeBytes + 3;
        for (var i = 1; i < sampleCount; i++)
        {
            var target = FloatToInt16(samples[i]);
            var nibble = EncodeNibble(target, ref predictor, ref stepIndex);
            var nibbleIdx = i - 1;
            var byteIdx = dataOffset + (nibbleIdx >> 1);
            if ((nibbleIdx & 1) == 0)
                output[byteIdx] = (byte)(nibble & 0x0F);
            else
                output[byteIdx] |= (byte)((nibble & 0x0F) << 4);
        }

        return output;
    }

    /// <summary>
    /// Encodes interleaved stereo float32 PCM samples in <c>[-1, 1]</c> into a compact <c>SMKA</c> IMA-ADPCM payload.
    /// </summary>
    public static byte[] EncodeStereo(ReadOnlySpan<float> interleavedSamples, int sampleRate)
    {
        if (interleavedSamples.IsEmpty || (interleavedSamples.Length & 1) != 0)
            throw new ArgumentException("Stereo audio samples must be non-empty and have an even count.", nameof(interleavedSamples));
        if (sampleRate is < 8000 or > 192000)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        var frameCount = interleavedSamples.Length / 2;
        var nibbleFrames = Math.Max(0, frameCount - 1);
        // Header (16 bytes) + initial state L(3) + R(3) + 1 packed byte (L low nibble, R high nibble) per frame after frame 0.
        var output = new byte[HeaderSizeBytes + 6 + nibbleFrames];

        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), Magic);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(8, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(12, 4), frameCount);

        var predL = FloatToInt16(interleavedSamples[0]);
        var stepL = 0;
        var predR = FloatToInt16(interleavedSamples[1]);
        var stepR = 0;

        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(HeaderSizeBytes, 2), (short)predL);
        output[HeaderSizeBytes + 2] = (byte)stepL;
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(HeaderSizeBytes + 3, 2), (short)predR);
        output[HeaderSizeBytes + 5] = (byte)stepR;

        var dataOffset = HeaderSizeBytes + 6;
        for (var frame = 1; frame < frameCount; frame++)
        {
            var nibL = EncodeNibble(FloatToInt16(interleavedSamples[frame * 2]), ref predL, ref stepL);
            var nibR = EncodeNibble(FloatToInt16(interleavedSamples[frame * 2 + 1]), ref predR, ref stepR);
            output[dataOffset + frame - 1] = (byte)((nibL & 0x0F) | ((nibR & 0x0F) << 4));
        }

        return output;
    }

    internal static int DecodeNibble(int nibble, ref int predictor, ref int stepIndex)
    {
        var step = StepTable[stepIndex];
        var diff = step >> 3;
        if ((nibble & 1) != 0) diff += step >> 2;
        if ((nibble & 2) != 0) diff += step >> 1;
        if ((nibble & 4) != 0) diff += step;
        if ((nibble & 8) != 0)
            predictor -= diff;
        else
            predictor += diff;

        predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);
        stepIndex = Math.Clamp(stepIndex + IndexTable[nibble & 0x0F], 0, StepTable.Length - 1);
        return predictor;
    }

    private static int EncodeNibble(int sample, ref int predictor, ref int stepIndex)
    {
        var step = StepTable[stepIndex];
        var diff = sample - predictor;
        var nibble = 0;
        if (diff < 0)
        {
            nibble = 8;
            diff = -diff;
        }

        var delta = step >> 3;
        if (diff >= step)
        {
            nibble |= 4;
            diff -= step;
            delta += step;
        }
        step >>= 1;
        if (diff >= step)
        {
            nibble |= 2;
            diff -= step;
            delta += step;
        }
        step >>= 1;
        if (diff >= step)
        {
            nibble |= 1;
            delta += step;
        }

        if ((nibble & 8) != 0)
            predictor -= delta;
        else
            predictor += delta;

        predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);
        stepIndex = Math.Clamp(stepIndex + IndexTable[nibble & 0x0F], 0, StepTable.Length - 1);
        return nibble;
    }

    private static int FloatToInt16(float sample)
    {
        var clamped = Math.Clamp(sample, -1f, 1f);
        return (int)MathF.Round(clamped * 32767f);
    }
}

/// <summary>
/// Zero-allocation streaming decoder for <c>SMKA</c> IMA-ADPCM payloads produced by <see cref="ImaAdpcmCodec"/>.
/// </summary>
public sealed class ImaAdpcmStreamSource : IAudioStreamSource
{
    private readonly ReadOnlyMemory<byte> _data;
    private readonly int _totalFrames;
    private int _frameCursor;
    private int _predictorL;
    private int _stepIndexL;
    private int _predictorR;
    private int _stepIndexR;

    public ImaAdpcmStreamSource(ReadOnlyMemory<byte> encodedData)
    {
        var span = encodedData.Span;
        if (span.Length < ImaAdpcmCodec.HeaderSizeBytes + 3)
            throw new InvalidDataException("Encoded SMKA stream is too short.");
        if (BinaryPrimitives.ReadUInt32LittleEndian(span[..4]) != ImaAdpcmCodec.Magic)
            throw new InvalidDataException("Invalid SMKA stream magic header.");

        SampleRate = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(4, 4));
        Channels = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(8, 4));
        _totalFrames = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(12, 4));

        if (SampleRate is < 8000 or > 192000)
            throw new InvalidDataException($"Unsupported SMKA sample rate: {SampleRate}.");
        if (Channels is not (1 or 2))
            throw new InvalidDataException($"Unsupported SMKA channel count: {Channels}.");
        if (_totalFrames <= 0)
            throw new InvalidDataException("SMKA stream contains no samples.");

        var requiredBytes = Channels == 1
            ? ImaAdpcmCodec.HeaderSizeBytes + 3 + ((Math.Max(0, _totalFrames - 1) + 1) / 2)
            : ImaAdpcmCodec.HeaderSizeBytes + 6 + Math.Max(0, _totalFrames - 1);
        if (span.Length < requiredBytes)
            throw new InvalidDataException("Encoded SMKA stream payload is truncated.");

        _data = encodedData;
        Reset();
    }

    public int SampleRate { get; }
    public int Channels { get; }
    public int TotalFrames => _totalFrames;

    public void Reset()
    {
        var span = _data.Span;
        _predictorL = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(ImaAdpcmCodec.HeaderSizeBytes, 2));
        _stepIndexL = Math.Clamp((int)span[ImaAdpcmCodec.HeaderSizeBytes + 2], 0, 88);
        if (Channels == 2)
        {
            _predictorR = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(ImaAdpcmCodec.HeaderSizeBytes + 3, 2));
            _stepIndexR = Math.Clamp((int)span[ImaAdpcmCodec.HeaderSizeBytes + 5], 0, 88);
        }
        else
        {
            _predictorR = 0;
            _stepIndexR = 0;
        }
        _frameCursor = 0;
    }

    public int ReadFrames(Span<float> interleavedOutput, bool loop)
    {
        const float InvInt16 = 1f / 32768f;
        var span = _data.Span;
        var framesWritten = 0;
        var frameCapacity = interleavedOutput.Length / Channels;

        if (Channels == 1)
        {
            var dataOffset = ImaAdpcmCodec.HeaderSizeBytes + 3;
            while (framesWritten < frameCapacity)
            {
                if (_frameCursor >= _totalFrames)
                {
                    if (!loop)
                        break;
                    Reset();
                }

                if (_frameCursor == 0)
                {
                    interleavedOutput[framesWritten++] = _predictorL * InvInt16;
                    _frameCursor = 1;
                    continue;
                }

                var nibbleIdx = _frameCursor - 1;
                var packed = span[dataOffset + (nibbleIdx >> 1)];
                var nibble = (nibbleIdx & 1) == 0 ? (packed & 0x0F) : ((packed >> 4) & 0x0F);
                var pcm = ImaAdpcmCodec.DecodeNibble(nibble, ref _predictorL, ref _stepIndexL);
                interleavedOutput[framesWritten++] = pcm * InvInt16;
                _frameCursor++;
            }

            return framesWritten;
        }

        var stereoOffset = ImaAdpcmCodec.HeaderSizeBytes + 6;
        while (framesWritten < frameCapacity)
        {
            if (_frameCursor >= _totalFrames)
            {
                if (!loop)
                    break;
                Reset();
            }

            var outIndex = framesWritten * 2;
            if (_frameCursor == 0)
            {
                interleavedOutput[outIndex] = _predictorL * InvInt16;
                interleavedOutput[outIndex + 1] = _predictorR * InvInt16;
                framesWritten++;
                _frameCursor = 1;
                continue;
            }

            var packed = span[stereoOffset + _frameCursor - 1];
            var pcmL = ImaAdpcmCodec.DecodeNibble(packed & 0x0F, ref _predictorL, ref _stepIndexL);
            var pcmR = ImaAdpcmCodec.DecodeNibble((packed >> 4) & 0x0F, ref _predictorR, ref _stepIndexR);
            interleavedOutput[outIndex] = pcmL * InvInt16;
            interleavedOutput[outIndex + 1] = pcmR * InvInt16;
            framesWritten++;
            _frameCursor++;
        }

        return framesWritten;
    }

    public void Dispose() { }
}
