using System.Buffers.Binary;
using Xunit;

namespace Smoke.Audio.Tests;

public sealed class WavAudioDecoderTests
{
    [Fact]
    public void ParityAcrossSpanSeekableNonSeekableAndFileMatchesForAllFormats()
    {
        var pcm8 = BuildWav(1, 1, 22_050, 8, [128, 255, 0, 64]);
        var pcm16 = WavAudioDecoder.EncodePcm16(CreateRampClip("pcm16", 44_100, 2, 128));
        var pcm24 = BuildStereoPcm24Wav(48_000, 320);

        var pcm32Payload = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(pcm32Payload.AsSpan(0, 4), int.MaxValue);
        BinaryPrimitives.WriteInt32LittleEndian(pcm32Payload.AsSpan(4, 4), int.MinValue);
        BinaryPrimitives.WriteInt32LittleEndian(pcm32Payload.AsSpan(8, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(pcm32Payload.AsSpan(12, 4), int.MaxValue / 2);
        var pcm32 = BuildWav(1, 2, 48_000, 32, pcm32Payload);

        var floatPayload = new byte[20];
        BinaryPrimitives.WriteSingleLittleEndian(floatPayload.AsSpan(0, 4), 0.35f);
        BinaryPrimitives.WriteSingleLittleEndian(floatPayload.AsSpan(4, 4), -0.65f);
        BinaryPrimitives.WriteSingleLittleEndian(floatPayload.AsSpan(8, 4), float.NaN);
        BinaryPrimitives.WriteSingleLittleEndian(floatPayload.AsSpan(12, 4), float.PositiveInfinity);
        BinaryPrimitives.WriteSingleLittleEndian(floatPayload.AsSpan(16, 4), float.NegativeInfinity);
        var ieeeFloat = BuildWav(3, 1, 48_000, 32, floatPayload);

        var extFloat = BuildExtensibleWav(48_000, 2, 32, isFloat: true, floatPayload.AsSpan(0, 16));
        var extPcm24 = BuildExtensibleWav(48_000, 2, 24, isFloat: false, pcm24.AsSpan(44, 24));

        byte[][] cases = [pcm8, pcm16, pcm24, pcm32, ieeeFloat, extFloat, extPcm24];
        foreach (var wav in cases)
        {
            var fromSpan = WavAudioDecoder.Decode(wav, "clip");

            using var seekStream = new MemoryStream(wav, writable: false);
            var fromSeek = WavAudioDecoder.Decode(seekStream, "clip");
            Assert.Equal(wav.Length, seekStream.Position);

            using var nonSeek = new ChunkedNonSeekableStream(wav, maxReadSize: 7);
            var fromNonSeek = WavAudioDecoder.Decode(nonSeek, "clip");
            Assert.False(nonSeek.Disposed);

            var tempPath = Path.Combine(Path.GetTempPath(), $"smoke-wav-{Guid.NewGuid():N}.wav");
            try
            {
                File.WriteAllBytes(tempPath, wav);
                var fromFile = WavAudioDecoder.LoadFile(tempPath);
                Assert.Equal(Path.GetFileNameWithoutExtension(tempPath), fromFile.Name);
                AssertClipsEqual(fromSpan, fromFile, checkName: false);

                // File handle must be released immediately after LoadFile succeeds.
                using (var exclusive = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.Equal(wav.Length, exclusive.Length);
                }
            }
            finally
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }

            AssertClipsEqual(fromSpan, fromSeek, checkName: true);
            AssertClipsEqual(fromSpan, fromNonSeek, checkName: true);
        }

        // Verify non-finite IEEE float values still map to 0f.
        var decodedFloat = WavAudioDecoder.Decode(ieeeFloat, "float");
        Assert.Equal(0f, decodedFloat.Samples.Span[2]);
        Assert.Equal(0f, decodedFloat.Samples.Span[3]);
        Assert.Equal(0f, decodedFloat.Samples.Span[4]);
    }

    [Fact]
    public void LoadFileReleasesHandleWhenDecodingFails()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"smoke-wav-bad-{Guid.NewGuid():N}.wav");
        try
        {
            File.WriteAllBytes(tempPath, "NOT_A_WAV_FILE"u8.ToArray());
            Assert.Throws<InvalidDataException>(() => WavAudioDecoder.LoadFile(tempPath));

            // File handle must be released even on decode failure.
            using var exclusive = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.True(exclusive.Length > 0);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    public void PartialNonSeekableReadsAcrossMultipleBlocksMatchSpan(int maxReadSize)
    {
        // 4,000 stereo PCM24 frames = 24,000 bytes > 16 KiB internal work buffer (crosses multiple blocks).
        var wav = BuildStereoPcm24Wav(48_000, frameCount: 4_000, leadingJunkBytes: 17, trailingJunkBytes: 13);
        var expected = WavAudioDecoder.Decode(wav, "pcm24-multi");

        using var stream = new ChunkedNonSeekableStream(wav, maxReadSize);
        var actual = WavAudioDecoder.Decode(stream, "pcm24-multi");

        Assert.False(stream.Disposed);
        AssertClipsEqual(expected, actual, checkName: true);
        Assert.Equal(wav.Length, stream.TotalBytesRead);
    }

    [Fact]
    public void PrefixConcatenatedWavsAndTrailingBytesLeaveCursorAtExactContainerBoundary()
    {
        var firstWav = WavAudioDecoder.EncodePcm16(CreateRampClip("first", 44_100, 1, 32));
        var secondWav = BuildWav(1, 2, 48_000, 16, [0x00, 0x40, 0x00, 0xC0, 0xFF, 0x7F, 0x00, 0x80],
            leadingJunkBytes: 5, trailingJunkBytes: 9);

        byte[] prefix = [0xDE, 0xAD, 0xBE, 0xEF, 0x42];
        byte[] suffix = [0x11, 0x22, 0x33, 0x44];
        var combined = new byte[prefix.Length + firstWav.Length + secondWav.Length + suffix.Length];
        var pos = 0;
        prefix.CopyTo(combined, pos); pos += prefix.Length;
        firstWav.CopyTo(combined, pos); pos += firstWav.Length;
        secondWav.CopyTo(combined, pos); pos += secondWav.Length;
        suffix.CopyTo(combined, pos);

        var expectedFirst = WavAudioDecoder.Decode(firstWav, "first");
        var expectedSecond = WavAudioDecoder.Decode(secondWav, "second");

        // Seekable stream starting after prefix.
        using (var ms = new MemoryStream(combined, writable: false))
        {
            ms.Position = prefix.Length;
            var actualFirst = WavAudioDecoder.Decode(ms, "first");
            Assert.Equal(prefix.Length + firstWav.Length, ms.Position);

            var actualSecond = WavAudioDecoder.Decode(ms, "second");
            Assert.Equal(prefix.Length + firstWav.Length + secondWav.Length, ms.Position);

            var tail = new byte[suffix.Length];
            Assert.Equal(suffix.Length, ms.Read(tail, 0, tail.Length));
            Assert.Equal(suffix, tail);

            AssertClipsEqual(expectedFirst, actualFirst, checkName: true);
            AssertClipsEqual(expectedSecond, actualSecond, checkName: true);
        }

        // Non-seekable stream with partial reads starting after prefix.
        using (var ns = new ChunkedNonSeekableStream(combined, maxReadSize: 3))
        {
            var skippedPrefix = new byte[prefix.Length];
            ns.ReadExactly(skippedPrefix);

            var actualFirst = WavAudioDecoder.Decode(ns, "first");
            var actualSecond = WavAudioDecoder.Decode(ns, "second");

            var tail = new byte[suffix.Length];
            ns.ReadExactly(tail);
            Assert.Equal(suffix, tail);
            Assert.Equal(0, ns.Read(tail, 0, 1));
            Assert.False(ns.Disposed);

            AssertClipsEqual(expectedFirst, actualFirst, checkName: true);
            AssertClipsEqual(expectedSecond, actualSecond, checkName: true);
        }
    }

    [Fact]
    public void TrailingOddPcm8DataWithoutFinalPadByteDecodesAcrossAllInputs()
    {
        // Mirrors BuildCustomWav in AudioCases: odd JUNK with pad byte + odd PCM8 data ending right at RIFF boundary.
        var wav = BuildWav(1, 1, 22_050, 8, [128, 255, 0], leadingJunkBytes: 3, includeFinalOddDataPad: false);
        var fromSpan = WavAudioDecoder.Decode(wav, "pcm8-odd");

        using var ms = new MemoryStream(wav, writable: false);
        var fromSeek = WavAudioDecoder.Decode(ms, "pcm8-odd");
        Assert.Equal(wav.Length, ms.Position);

        using var ns = new ChunkedNonSeekableStream(wav, maxReadSize: 1);
        var fromNonSeek = WavAudioDecoder.Decode(ns, "pcm8-odd");

        Assert.Equal(3, fromSpan.FrameCount);
        AssertClipsEqual(fromSpan, fromSeek, checkName: true);
        AssertClipsEqual(fromSpan, fromNonSeek, checkName: true);
    }

    [Fact]
    public void DataBeforeFmtSucceedsOnSpanAndSeekableAndRejectsNonSeekable()
    {
        var wav = BuildDataBeforeFmtWav(48_000, 1, 16, [0x00, 0x40, 0x00, 0xC0], trailingJunkBytes: 5);
        byte[] suffix = [0xAA, 0xBB];
        var withSuffix = new byte[wav.Length + suffix.Length];
        wav.CopyTo(withSuffix, 0);
        suffix.CopyTo(withSuffix, wav.Length);

        var fromSpan = WavAudioDecoder.Decode(withSuffix, "reordered");
        Assert.Equal(2, fromSpan.FrameCount);

        using var ms = new MemoryStream(withSuffix, writable: false);
        var fromSeek = WavAudioDecoder.Decode(ms, "reordered");
        Assert.Equal(wav.Length, ms.Position);
        AssertClipsEqual(fromSpan, fromSeek, checkName: true);

        using var ns = new ChunkedNonSeekableStream(withSuffix, maxReadSize: 7);
        Assert.Throws<InvalidDataException>(() => WavAudioDecoder.Decode(ns, "reordered"));
        Assert.False(ns.Disposed);
    }

    [Fact]
    public void DuplicateFmtOrDataChunksAreRejectedAcrossAllInputs()
    {
        var duplicateFmt = BuildDuplicateChunkWav(duplicateFmt: true, duplicateData: false);
        var duplicateData = BuildDuplicateChunkWav(duplicateFmt: false, duplicateData: true);

        foreach (var wav in new[] { duplicateFmt, duplicateData })
        {
            Assert.Throws<InvalidDataException>(() => WavAudioDecoder.Decode(wav));
            using var ms = new MemoryStream(wav, writable: false);
            Assert.Throws<InvalidDataException>(() => WavAudioDecoder.Decode(ms));
            using var ns = new ChunkedNonSeekableStream(wav, maxReadSize: 7);
            Assert.Throws<InvalidDataException>(() => WavAudioDecoder.Decode(ns));
        }
    }

    [Fact]
    public void TruncatedContainersChunksAndInvalidSizesFailAcrossAllInputs()
    {
        var valid = BuildWav(1, 2, 48_000, 16, [0x00, 0x10, 0x00, 0x20, 0x00, 0x30, 0x00, 0x40], leadingJunkBytes: 5);

        // Truncated RIFF header (8 bytes), truncated chunk header, truncated JUNK, truncated fmt, truncated data.
        int[] cutPoints = [0, 8, 15, 22, 35, valid.Length - 2];
        foreach (var cut in cutPoints)
        {
            var truncated = valid[..cut];
            AssertInvalidOnAllInputs(truncated);
        }

        // RIFF declared size larger than physical buffer (physically truncated RIFF).
        var overDeclaredRiff = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(overDeclaredRiff.AsSpan(4, 4), (uint)(overDeclaredRiff.Length + 100));
        AssertInvalidOnAllInputs(overDeclaredRiff);

        // Chunk declared size extends past RIFF container.
        var overDeclaredChunk = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(overDeclaredChunk.AsSpan(16, 4), 10_000u);
        AssertInvalidOnAllInputs(overDeclaredChunk);

        // Empty data chunk.
        AssertInvalidOnAllInputs(BuildWav(1, 1, 48_000, 16, []));

        // Incomplete frame (stereo PCM16 needs 4 bytes/frame, given 2; mono PCM24 needs 3 bytes/frame, given 4).
        AssertInvalidOnAllInputs(BuildWav(1, 2, 48_000, 16, [0x00, 0x10]));
        AssertInvalidOnAllInputs(BuildWav(1, 1, 48_000, 24, [0x01, 0x02, 0x03, 0x04]));

        // Truncated trailing chunk header (2 stray bytes inside RIFF container).
        var strayTail = new byte[valid.Length + 2];
        valid.CopyTo(strayTail, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(strayTail.AsSpan(4, 4), (uint)(strayTail.Length - 8));
        AssertInvalidOnAllInputs(strayTail);

        // Samples exceeding MaxDecodedSamples via synthetic stream without allocating hundreds of MiB.
        const uint oversizedDataBytes = ((uint)WavAudioDecoder.MaxDecodedSamples + 1u) * 2u;
        var oversizedHeader = BuildHeaderOnlyWav(1, 1, 48_000, 16, oversizedDataBytes);
        using (var seekSynthetic = new SyntheticHeaderStream(oversizedHeader, totalLength: 44L + oversizedDataBytes, canSeek: true))
        {
            Assert.Throws<InvalidDataException>(() => WavAudioDecoder.Decode(seekSynthetic));
            Assert.True(seekSynthetic.TotalBytesRead <= oversizedHeader.Length);
        }

        using (var nonSeekSynthetic = new SyntheticHeaderStream(oversizedHeader, totalLength: 44L + oversizedDataBytes, canSeek: false))
        {
            Assert.Throws<InvalidDataException>(() => WavAudioDecoder.Decode(nonSeekSynthetic));
            Assert.True(nonSeekSynthetic.TotalBytesRead <= oversizedHeader.Length);
        }
    }

    [Fact]
    public void InvalidArgumentsThrowArgumentExceptionsWithoutReadingStream()
    {
        Assert.Throws<ArgumentNullException>(() => WavAudioDecoder.Decode((Stream)null!));
        Assert.Throws<ArgumentException>(() => WavAudioDecoder.Decode(ReadOnlySpan<byte>.Empty, " "));
        Assert.Throws<ArgumentException>(() => WavAudioDecoder.LoadFile(" "));

        using var writeOnly = new NonReadableStream();
        Assert.Throws<ArgumentException>(() => WavAudioDecoder.Decode(writeOnly, "clip"));

        using var guard = new ReadLimitStream(BuildWav(1, 1, 48_000, 16, [0, 0]), maxAllowedBytes: 0, canSeek: false);
        Assert.Throws<ArgumentException>(() => WavAudioDecoder.Decode(guard, ""));
        Assert.Equal(0, guard.TotalBytesRead);
    }

    [Fact]
    public void InvalidHeaderFormatOrOversizedDataFailsEarlyWithoutReadingRemainderAndKeepsStreamOpen()
    {
        // Bad RIFF magic followed by large trailing data: must fail after reading <= 12 bytes.
        var badMagic = new byte[64 * 1024];
        "XXXX"u8.CopyTo(badMagic);
        using (var stream = new ReadLimitStream(badMagic, maxAllowedBytes: 12, canSeek: false))
        {
            Assert.Throws<InvalidDataException>(() => WavAudioDecoder.Decode(stream));
            Assert.False(stream.Disposed);
            Assert.True(stream.TotalBytesRead <= 12);
        }

        // Unsupported format tag (ADPCM = 2) with 64 KiB data: must fail right after fmt chunk.
        var badFmt = BuildWav(2, 1, 48_000, 16, new byte[64 * 1024]);
        using (var stream = new ReadLimitStream(badFmt, maxAllowedBytes: 44, canSeek: false))
        {
            Assert.Throws<InvalidDataException>(() => WavAudioDecoder.Decode(stream));
            Assert.False(stream.Disposed);
            Assert.True(stream.TotalBytesRead <= 44);
        }

        // Real IOException must propagate directly without being wrapped or closing the stream.
        var valid = WavAudioDecoder.EncodePcm16(CreateRampClip("io", 48_000, 1, 128));
        using (var failing = new FaultingReadStream(valid, failAfterBytes: 50))
        {
            var ex = Assert.Throws<IOException>(() => WavAudioDecoder.Decode(failing));
            Assert.Equal("Simulated read failure.", ex.Message);
            Assert.False(failing.Disposed);
        }
    }

    [Fact]
    public void DecodedClipRemainsIndependentAfterStreamReuseCloseAndSubsequentDecodes()
    {
        var firstWav = WavAudioDecoder.EncodePcm16(CreateRampClip("first", 48_000, 2, 256));
        var secondWav = BuildStereoPcm24Wav(48_000, frameCount: 4_000);
        var expectedFirst = WavAudioDecoder.Decode(firstWav, "first").Samples.ToArray();

        var mutableBuffer = (byte[])firstWav.Clone();
        AudioClip clip;
        using (var ms = new MemoryStream(mutableBuffer, writable: true))
        {
            clip = WavAudioDecoder.Decode(ms, "first");
            Array.Fill(mutableBuffer, (byte)0x55);
        }

        // Decode another large clip that exercises the shared ArrayPool work buffer.
        using (var secondStream = new ChunkedNonSeekableStream(secondWav, maxReadSize: 13))
        {
            var secondClip = WavAudioDecoder.Decode(secondStream, "second");
            Assert.Equal(4_000, secondClip.FrameCount);
        }

        Assert.Equal(expectedFirst, clip.Samples.ToArray());
    }

    [Fact]
    public void DecodingWithLargeJunkMetadataDoesNotAllocateProportionalToMetadataSize()
    {
        const int junkSize = 4 * 1024 * 1024; // 4 MiB
        const int iterations = 16;

        var source = CreateRampClip("short", 48_000, 1, 64);
        var plainWav = WavAudioDecoder.EncodePcm16(source);
        var junkWav = BuildWav(1, 1, 48_000, 16, plainWav.AsSpan(44), leadingJunkBytes: junkSize);
        var expectedSampleBytes = source.Samples.Length * sizeof(float);

        // Seekable stream comparison + verification that JUNK was skipped without reading it.
        using (var plainSeek = new CountingStream(plainWav, canSeek: true))
        using (var junkSeek = new CountingStream(junkWav, canSeek: true))
        {
            var plainAlloc = MeasureAllocationsPerCall(() =>
            {
                plainSeek.Reset();
                return WavAudioDecoder.Decode(plainSeek, "plain");
            }, iterations);

            var junkAlloc = MeasureAllocationsPerCall(() =>
            {
                junkSeek.Reset();
                return WavAudioDecoder.Decode(junkSeek, "junk");
            }, iterations);

            // Seekable path skips JUNK via Seek instead of reading 4 MiB.
            Assert.True(junkSeek.LastCallBytesRead < 512,
                $"Expected seekable decode to skip 4 MiB JUNK, but read {junkSeek.LastCallBytesRead} bytes.");
            Assert.True(junkAlloc - plainAlloc <= 4_096,
                $"Seekable 4 MiB JUNK allocation delta ({junkAlloc - plainAlloc} B) exceeded 4 KiB budget (plain={plainAlloc} B, junk={junkAlloc} B).");
            Assert.True(junkAlloc <= expectedSampleBytes + 32_768,
                $"Seekable 4 MiB JUNK allocation ({junkAlloc} B) exceeded bounded working budget.");
        }

        // Non-seekable stream comparison: reads through 4 MiB JUNK using only the bounded work buffer.
        using (var plainNonSeek = new CountingStream(plainWav, canSeek: false))
        using (var junkNonSeek = new CountingStream(junkWav, canSeek: false))
        {
            var plainAlloc = MeasureAllocationsPerCall(() =>
            {
                plainNonSeek.Reset();
                return WavAudioDecoder.Decode(plainNonSeek, "plain-ns");
            }, iterations);

            var junkAlloc = MeasureAllocationsPerCall(() =>
            {
                junkNonSeek.Reset();
                return WavAudioDecoder.Decode(junkNonSeek, "junk-ns");
            }, iterations);

            Assert.Equal(junkWav.Length, junkNonSeek.LastCallBytesRead);
            Assert.True(junkNonSeek.MaxSingleReadSize <= 16 * 1024,
                $"Expected bounded read size <= 16 KiB, got {junkNonSeek.MaxSingleReadSize} B.");
            Assert.True(junkAlloc - plainAlloc <= 4_096,
                $"Non-seekable 4 MiB JUNK allocation delta ({junkAlloc - plainAlloc} B) exceeded 4 KiB budget (plain={plainAlloc} B, junk={junkAlloc} B).");
            Assert.True(junkAlloc <= expectedSampleBytes + 32_768,
                $"Non-seekable 4 MiB JUNK allocation ({junkAlloc} B) exceeded bounded working budget.");
        }
    }

    private static long MeasureAllocationsPerCall(Func<AudioClip> action, int iterations)
    {
        // Warm up JIT and ArrayPool<byte>.Shared before measuring.
        _ = action();
        _ = action();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
            _ = action();
        var total = GC.GetAllocatedBytesForCurrentThread() - before;
        return total / iterations;
    }

    private static void AssertInvalidOnAllInputs(byte[] wav)
    {
        Assert.Throws<InvalidDataException>(() => WavAudioDecoder.Decode(wav));

        using var ms = new MemoryStream(wav, writable: false);
        Assert.Throws<InvalidDataException>(() => WavAudioDecoder.Decode(ms));

        using var ns = new ChunkedNonSeekableStream(wav, maxReadSize: 7);
        Assert.Throws<InvalidDataException>(() => WavAudioDecoder.Decode(ns));
        Assert.False(ns.Disposed);
    }

    private static void AssertClipsEqual(AudioClip expected, AudioClip actual, bool checkName)
    {
        if (checkName)
            Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.SampleRate, actual.SampleRate);
        Assert.Equal(expected.Channels, actual.Channels);
        Assert.Equal(expected.FrameCount, actual.FrameCount);
        Assert.Equal(expected.Samples.ToArray(), actual.Samples.ToArray());
    }

    private static AudioClip CreateRampClip(string name, int sampleRate, int channels, int frames)
    {
        var samples = new float[frames * channels];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = ((i % 37) - 18) / 20f;
        return AudioClip.CreateFromOwned(name, sampleRate, channels, samples);
    }

    private static byte[] BuildStereoPcm24Wav(uint sampleRate, int frameCount, int leadingJunkBytes = 0, int trailingJunkBytes = 0)
    {
        var payload = new byte[frameCount * 2 * 3];
        for (var i = 0; i < frameCount * 2; i++)
        {
            var value = ((i * 65537) % 16_777_216) - 8_388_608;
            payload[i * 3] = (byte)(value & 0xFF);
            payload[i * 3 + 1] = (byte)((value >> 8) & 0xFF);
            payload[i * 3 + 2] = (byte)((value >> 16) & 0xFF);
        }

        return BuildWav(1, 2, sampleRate, 24, payload, leadingJunkBytes, trailingJunkBytes);
    }

    private static byte[] BuildWav(
        ushort formatTag,
        ushort channels,
        uint sampleRate,
        ushort bitsPerSample,
        ReadOnlySpan<byte> payload,
        int leadingJunkBytes = 0,
        int trailingJunkBytes = 0,
        bool includeFinalOddDataPad = true)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(0u);
        bw.Write("WAVE"u8);

        if (leadingJunkBytes > 0)
            WriteJunkChunk(bw, leadingJunkBytes);

        var blockAlign = (ushort)(channels * (bitsPerSample / 8));
        bw.Write("fmt "u8);
        bw.Write(16u);
        bw.Write(formatTag);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * blockAlign);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);

        bw.Write("data"u8);
        bw.Write((uint)payload.Length);
        bw.Write(payload);
        if ((payload.Length & 1) != 0 && (includeFinalOddDataPad || trailingJunkBytes > 0))
            bw.Write((byte)0);

        if (trailingJunkBytes > 0)
            WriteJunkChunk(bw, trailingJunkBytes);

        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(bytes.Length - 8));
        return bytes;
    }

    private static byte[] BuildExtensibleWav(uint sampleRate, ushort channels, ushort bitsPerSample, bool isFloat, ReadOnlySpan<byte> payload)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(0u);
        bw.Write("WAVE"u8);

        var blockAlign = (ushort)(channels * (bitsPerSample / 8));
        bw.Write("fmt "u8);
        bw.Write(40u);
        bw.Write((ushort)0xFFFE);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * blockAlign);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write((ushort)22);
        bw.Write(bitsPerSample);
        bw.Write(3u);
        bw.Write(isFloat
            ? new byte[] { 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 }
            : new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 });

        bw.Write("data"u8);
        bw.Write((uint)payload.Length);
        bw.Write(payload);

        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(bytes.Length - 8));
        return bytes;
    }

    private static byte[] BuildDataBeforeFmtWav(uint sampleRate, ushort channels, ushort bitsPerSample, ReadOnlySpan<byte> payload, int trailingJunkBytes)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(0u);
        bw.Write("WAVE"u8);

        bw.Write("data"u8);
        bw.Write((uint)payload.Length);
        bw.Write(payload);
        if ((payload.Length & 1) != 0)
            bw.Write((byte)0);

        var blockAlign = (ushort)(channels * (bitsPerSample / 8));
        bw.Write("fmt "u8);
        bw.Write(16u);
        bw.Write((ushort)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * blockAlign);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);

        if (trailingJunkBytes > 0)
            WriteJunkChunk(bw, trailingJunkBytes);

        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(bytes.Length - 8));
        return bytes;
    }

    private static byte[] BuildDuplicateChunkWav(bool duplicateFmt, bool duplicateData)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(0u);
        bw.Write("WAVE"u8);

        WritePcm16Fmt(bw, 48_000, 1);
        if (duplicateFmt)
            WritePcm16Fmt(bw, 44_100, 1);

        bw.Write("data"u8);
        bw.Write(2u);
        bw.Write((short)100);
        if (duplicateData)
        {
            bw.Write("data"u8);
            bw.Write(2u);
            bw.Write((short)200);
        }

        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(bytes.Length - 8));
        return bytes;
    }

    private static byte[] BuildHeaderOnlyWav(ushort formatTag, ushort channels, uint sampleRate, ushort bitsPerSample, uint declaredDataBytes)
    {
        var header = new byte[44];
        var span = header.AsSpan();
        "RIFF"u8.CopyTo(span.Slice(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), 36u + declaredDataBytes);
        "WAVE"u8.CopyTo(span.Slice(8, 4));
        "fmt "u8.CopyTo(span.Slice(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), formatTag);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(22, 2), channels);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), sampleRate);
        var blockAlign = (ushort)(channels * (bitsPerSample / 8));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), sampleRate * blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), bitsPerSample);
        "data"u8.CopyTo(span.Slice(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), declaredDataBytes);
        return header;
    }

    private static void WritePcm16Fmt(BinaryWriter bw, uint sampleRate, ushort channels)
    {
        var blockAlign = (ushort)(channels * 2);
        bw.Write("fmt "u8);
        bw.Write(16u);
        bw.Write((ushort)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * blockAlign);
        bw.Write(blockAlign);
        bw.Write((ushort)16);
    }

    private static void WriteJunkChunk(BinaryWriter bw, int junkBytes)
    {
        bw.Write("JUNK"u8);
        bw.Write((uint)junkBytes);
        var remaining = junkBytes;
        Span<byte> zeros = stackalloc byte[4096];
        while (remaining > 0)
        {
            var step = Math.Min(remaining, zeros.Length);
            bw.Write(zeros.Slice(0, step));
            remaining -= step;
        }
        if ((junkBytes & 1) != 0)
            bw.Write((byte)0);
    }

    private sealed class ChunkedNonSeekableStream(byte[] data, int maxReadSize) : Stream
    {
        private int _position;

        public bool Disposed { get; private set; }
        public long TotalBytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = data.Length - _position;
            if (remaining <= 0 || buffer.IsEmpty)
                return 0;

            var toRead = Math.Min(Math.Min(remaining, buffer.Length), maxReadSize);
            data.AsSpan(_position, toRead).CopyTo(buffer);
            _position += toRead;
            TotalBytesRead += toRead;
            return toRead;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class CountingStream(byte[] data, bool canSeek) : Stream
    {
        private int _position;

        public long LastCallBytesRead { get; private set; }
        public int MaxSingleReadSize { get; private set; }

        public void Reset()
        {
            _position = 0;
            LastCallBytesRead = 0;
            MaxSingleReadSize = 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => canSeek;
        public override bool CanWrite => false;
        public override long Length => canSeek ? data.Length : throw new NotSupportedException();

        public override long Position
        {
            get => canSeek ? _position : throw new NotSupportedException();
            set => _position = canSeek ? checked((int)value) : throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length > MaxSingleReadSize)
                MaxSingleReadSize = buffer.Length;

            var remaining = data.Length - _position;
            if (remaining <= 0 || buffer.IsEmpty)
                return 0;

            var toRead = Math.Min(remaining, buffer.Length);
            data.AsSpan(_position, toRead).CopyTo(buffer);
            _position += toRead;
            LastCallBytesRead += toRead;
            return toRead;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!canSeek)
                throw new NotSupportedException();

            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => data.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            _position = checked((int)target);
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SyntheticHeaderStream(byte[] header, long totalLength, bool canSeek) : Stream
    {
        private long _position;

        public long TotalBytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => canSeek;
        public override bool CanWrite => false;
        public override long Length => canSeek ? totalLength : throw new NotSupportedException();
        public override long Position
        {
            get => canSeek ? _position : throw new NotSupportedException();
            set => _position = canSeek ? value : throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = totalLength - _position;
            if (remaining <= 0 || buffer.IsEmpty)
                return 0;

            var toRead = (int)Math.Min(remaining, buffer.Length);
            for (var i = 0; i < toRead; i++)
            {
                var idx = _position + i;
                buffer[i] = idx < header.Length ? header[idx] : (byte)0;
            }
            _position += toRead;
            TotalBytesRead += toRead;
            return toRead;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!canSeek)
                throw new NotSupportedException();

            _position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => totalLength + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ReadLimitStream(byte[] data, int maxAllowedBytes, bool canSeek) : Stream
    {
        private int _position;

        public bool Disposed { get; private set; }
        public int TotalBytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => canSeek;
        public override bool CanWrite => false;
        public override long Length => canSeek ? data.Length : throw new NotSupportedException();
        public override long Position
        {
            get => canSeek ? _position : throw new NotSupportedException();
            set => _position = canSeek ? checked((int)value) : throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = data.Length - _position;
            if (remaining <= 0 || buffer.IsEmpty)
                return 0;

            var toRead = Math.Min(remaining, buffer.Length);
            if (TotalBytesRead + toRead > maxAllowedBytes)
                throw new InvalidOperationException($"Decoder read past allowed budget ({TotalBytesRead + toRead} > {maxAllowedBytes}).");

            data.AsSpan(_position, toRead).CopyTo(buffer);
            _position += toRead;
            TotalBytesRead += toRead;
            return toRead;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class FaultingReadStream(byte[] data, int failAfterBytes) : Stream
    {
        private int _position;

        public bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position >= failAfterBytes)
                throw new IOException("Simulated read failure.");

            var toRead = Math.Min(Math.Min(data.Length - _position, failAfterBytes - _position), buffer.Length);
            data.AsSpan(_position, toRead).CopyTo(buffer);
            _position += toRead;
            return toRead;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class NonReadableStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
