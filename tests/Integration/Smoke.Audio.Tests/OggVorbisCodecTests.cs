using Xunit;

namespace Smoke.Audio.Tests;

public sealed class OggVorbisCodecTests
{
    [Fact]
    public void MonoOggVorbisDecodesWithHighFidelityAndExactMetadata()
    {
        var oggBytes = OggVorbisFixtures.Mono440Hz;
        var clip = OggVorbisDecoder.Decode(oggBytes, "mono440");

        Assert.Equal("mono440", clip.Name);
        Assert.Equal(48000, clip.SampleRate);
        Assert.Equal(1, clip.Channels);
        // 0.15s at 48 kHz = 7200 frames (ffmpeg sine filter outputs 7072 frames at 0.15s).
        Assert.InRange(clip.FrameCount, 7000, 7250);

        // Verify correlation against ideal 440 Hz sine wave (skipping initial/final fade/window edge).
        var samples = clip.Samples.Span;
        double dot = 0, normDecoded = 0, normRef = 0;
        const int start = 512;
        var end = clip.FrameCount - 512;
        for (var i = start; i < end; i++)
        {
            var decoded = samples[i];
            Assert.True(float.IsFinite(decoded));
            var reference = Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0);
            dot += decoded * reference;
            normDecoded += decoded * decoded;
            normRef += reference * reference;
        }

        var correlation = dot / Math.Sqrt(normDecoded * normRef);
        Assert.True(correlation > 0.999, $"Expected > 0.999 correlation with 440 Hz sine, got {correlation:F6}.");

        // Verify amplitude matches ffmpeg's reference decode (lavfi sine filter default amplitude is 0.125).
        var rmsDecoded = Math.Sqrt(normDecoded / (end - start));
        var rmsRef = Math.Sqrt(normRef / (end - start)) * 0.125;
        Assert.InRange(rmsDecoded / rmsRef, 0.98, 1.02);
    }

    [Fact]
    public void StereoOggVorbisPreservesChannelSeparationAndHighFidelity()
    {
        var oggBytes = OggVorbisFixtures.Stereo220And440Hz;
        var clip = OggVorbisDecoder.Decode(oggBytes, "stereo220_440");

        Assert.Equal(48000, clip.SampleRate);
        Assert.Equal(2, clip.Channels);
        Assert.InRange(clip.FrameCount, 7000, 7250);

        var samples = clip.Samples.Span;
        double dotL = 0, normL = 0, refL = 0;
        double dotR = 0, normR = 0, refR = 0;
        const int start = 512;
        var end = clip.FrameCount - 512;

        for (var i = start; i < end; i++)
        {
            var l = samples[i * 2];
            var r = samples[i * 2 + 1];
            Assert.True(float.IsFinite(l) && float.IsFinite(r));

            var expectedL = Math.Sin(2.0 * Math.PI * 220.0 * i / 48000.0);
            var expectedR = Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0);

            dotL += l * expectedL;
            normL += l * l;
            refL += expectedL * expectedL;

            dotR += r * expectedR;
            normR += r * r;
            refR += expectedR * expectedR;
        }

        var corrL = dotL / Math.Sqrt(normL * refL);
        var corrR = dotR / Math.Sqrt(normR * refR);
        Assert.True(corrL > 0.999, $"Expected left channel > 0.999 correlation with 220 Hz sine, got {corrL:F6}.");
        Assert.True(corrR > 0.999, $"Expected right channel > 0.999 correlation with 440 Hz sine, got {corrR:F6}.");
        Assert.InRange(Math.Sqrt(normL / refL) / 0.125, 0.98, 1.02);
        Assert.InRange(Math.Sqrt(normR / refR) / 0.125, 0.98, 1.02);
    }

    [Fact]
    public void StereoTransientWithShortAndLongBlockTransitionsDecodesCleanly()
    {
        var clip = OggVorbisDecoder.Decode(OggVorbisFixtures.StereoTransient, "transient");
        Assert.Equal(48000, clip.SampleRate);
        Assert.Equal(2, clip.Channels);
        Assert.InRange(clip.FrameCount, 6500, 6800);

        var samples = clip.Samples.Span;
        // Silence window [0.002s..0.015s] (frames 96..720) should be near-silent on both channels.
        double quietEnergy = 0;
        for (var i = 96; i < 720; i++)
        {
            var l = samples[i * 2];
            var r = samples[i * 2 + 1];
            Assert.True(float.IsFinite(l) && float.IsFinite(r));
            quietEnergy += l * l + r * r;
        }
        var quietRms = Math.Sqrt(quietEnergy / ((720 - 96) * 2));
        Assert.True(quietRms < 0.01, $"Expected near-silence in quiet window, got RMS {quietRms:F6}.");

        // Active window [0.095s..0.130s] (frames 4560..6240) should correlate strongly with 300 Hz L and 750 Hz R.
        double dotL = 0, normL = 0, refL = 0;
        double dotR = 0, normR = 0, refR = 0;
        for (var i = 4560; i < 6240; i++)
        {
            var l = samples[i * 2];
            var r = samples[i * 2 + 1];
            var expL = 0.6 * Math.Sin(2.0 * Math.PI * 300.0 * i / 48000.0);
            var expR = 0.5 * Math.Sin(2.0 * Math.PI * 750.0 * i / 48000.0);

            dotL += l * expL; normL += l * l; refL += expL * expL;
            dotR += r * expR; normR += r * r; refR += expR * expR;
        }

        Assert.True(dotL / Math.Sqrt(normL * refL) > 0.995);
        Assert.True(dotR / Math.Sqrt(normR * refR) > 0.995);
    }

    [Fact]
    public void StreamingBlockByBlockMatchesFullDecodeBitForBit()
    {
        var oggBytes = OggVorbisFixtures.Stereo220And440Hz;
        var clip = OggVorbisDecoder.Decode(oggBytes, "ref");
        var expected = clip.Samples.Span;

        using var stream = new OggVorbisStreamSource(oggBytes);
        var assembled = new float[expected.Length];
        // Use an odd block size (137 frames) to exercise arbitrary packet/page splits.
        var block = new float[137 * 2];
        var totalFrames = 0;

        while (true)
        {
            var read = stream.ReadFrames(block, loop: false);
            if (read == 0)
                break;

            block.AsSpan(0, read * 2).CopyTo(assembled.AsSpan(totalFrames * 2));
            totalFrames += read;
        }

        Assert.Equal(clip.FrameCount, totalFrames);
        for (var i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], assembled[i]);

        // Subsequent non-looping reads at EOF return 0.
        Assert.Equal(0, stream.ReadFrames(block, loop: false));
    }

    [Fact]
    public void LoopingAndResetReproduceIdenticalCycles()
    {
        var oggBytes = OggVorbisFixtures.Mono440Hz;
        var clip = OggVorbisDecoder.Decode(oggBytes, "mono");
        var expected = clip.Samples.Span;
        var frameCount = clip.FrameCount;

        using var stream = new OggVorbisStreamSource(oggBytes);
        // Read 2.5 full cycles continuously with loop = true.
        var totalToRead = frameCount * 2 + frameCount / 2;
        var looped = new float[totalToRead];
        var cursor = 0;
        while (cursor < totalToRead)
        {
            var chunk = Math.Min(257, totalToRead - cursor);
            var read = stream.ReadFrames(looped.AsSpan(cursor, chunk), loop: true);
            Assert.Equal(chunk, read);
            cursor += read;
        }

        for (var i = 0; i < totalToRead; i++)
            Assert.Equal(expected[i % frameCount], looped[i]);

        // Reset mid-stream and verify it replays from frame 0 identically.
        stream.Reset();
        var afterReset = new float[512];
        Assert.Equal(512, stream.ReadFrames(afterReset, loop: false));
        for (var i = 0; i < 512; i++)
            Assert.Equal(expected[i], afterReset[i]);
    }

    [Fact]
    public void SteadyStateStreamingAllocatesZeroBytes()
    {
        var oggBytes = OggVorbisFixtures.Stereo220And440Hz;
        using var stream = new OggVorbisStreamSource(oggBytes);
        var buffer = new float[256 * 2];

        // Warm up decoder state and loop once.
        for (var i = 0; i < 40; i++)
            _ = stream.ReadFrames(buffer, loop: true);

        var totalFramesRead = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 300; i++)
            totalFramesRead += stream.ReadFrames(buffer, loop: true);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(300 * 256, totalFramesRead);
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void PlaysThroughHeadlessAudioEngineWithZeroSteadyStateAllocations()
    {
        var oggBytes = OggVorbisFixtures.Stereo220And440Hz;
        using var stream = new OggVorbisStreamSource(oggBytes);
        using var engine = AudioEngine.CreateHeadless(maxVoices: 8, sampleRate: 48000);

        var handle = engine.PlayStream(stream, new AudioPlayOptions
        {
            Bus = AudioBus.Ambient,
            Volume = 0.8f,
            Loop = true
        });
        Assert.True(engine.IsPlaying(handle));

        var mixBuffer = new float[256 * 2];
        // Warm up mixer and stream.
        for (var i = 0; i < 8; i++)
            engine.RenderHeadless(mixBuffer);

        var energy = 0f;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            engine.RenderHeadless(mixBuffer);
            for (var s = 0; s < mixBuffer.Length; s++)
                energy += mixBuffer[s] * mixBuffer[s];
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
        Assert.True(energy > 10f, $"Expected audible energy from Ogg Vorbis stream, got {energy}.");
    }

    [Fact]
    public void StreamAndFileOverloadsDecodeIdentically()
    {
        var oggBytes = OggVorbisFixtures.Mono440Hz;
        var expected = OggVorbisDecoder.Decode(oggBytes, "mem");

        using (var ms = new MemoryStream(oggBytes, writable: false))
        {
            var fromStream = OggVorbisDecoder.Decode(ms, "from-stream");
            Assert.Equal(expected.FrameCount, fromStream.FrameCount);
            Assert.Equal(expected.Samples.Span[1024], fromStream.Samples.Span[1024]);
        }

        var tempFile = Path.Combine(Path.GetTempPath(), $"smoke-vorbis-test-{Guid.NewGuid():N}.ogg");
        try
        {
            File.WriteAllBytes(tempFile, oggBytes);
            var fromFile = OggVorbisDecoder.LoadFile(tempFile);
            Assert.Equal(expected.FrameCount, fromFile.FrameCount);
            Assert.Equal(expected.Samples.Span[1024], fromFile.Samples.Span[1024]);

            using var fileStream = OggVorbisStreamSource.FromFile(tempFile);
            Assert.Equal(expected.SampleRate, fileStream.SampleRate);
            Assert.Equal(expected.Channels, fileStream.Channels);
            var buf = new float[256];
            Assert.Equal(256, fileStream.ReadFrames(buf, loop: false));
            Assert.Equal(expected.Samples.Span[100], buf[100]);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void RejectsDamagedAudioPageBeforePlayback()
    {
        var data = OggVorbisFixtures.Mono440Hz;
        Assert.Throws<InvalidDataException>(() => new OggVorbisStreamSource(data.AsMemory(0, data.Length - 1)));
        data[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => new OggVorbisStreamSource(data));
    }

    [Fact]
    public void RejectsMalformedCorruptAndTruncatedStreams()
    {
        // Empty input.
        Assert.Throws<InvalidDataException>(() => new OggVorbisStreamSource(ReadOnlyMemory<byte>.Empty));

        // Non-Ogg magic (e.g., WAV header).
        var fakeWav = new byte[128];
        fakeWav[0] = (byte)'R'; fakeWav[1] = (byte)'I'; fakeWav[2] = (byte)'F'; fakeWav[3] = (byte)'F';
        Assert.Throws<InvalidDataException>(() => new OggVorbisStreamSource(fakeWav));

        // Truncated header.
        var valid = OggVorbisFixtures.Mono440Hz;
        Assert.Throws<InvalidDataException>(() => new OggVorbisStreamSource(valid.AsMemory(0, 64)));

        // Corrupted CRC32 in first Ogg page.
        var badCrc = (byte[])valid.Clone();
        badCrc[30] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => new OggVorbisStreamSource(badCrc));

        // Disposed stream throws ObjectDisposedException.
        var source = new OggVorbisStreamSource(valid);
        source.Dispose();
        Assert.Throws<ObjectDisposedException>(() => source.ReadFrames(new float[64], loop: false));
        Assert.Throws<ObjectDisposedException>(() => source.Reset());
    }
}
