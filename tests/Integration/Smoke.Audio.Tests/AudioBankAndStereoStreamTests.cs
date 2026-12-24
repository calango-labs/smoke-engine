using Xunit;

namespace Smoke.Audio.Tests;

public sealed class AudioBankAndStereoStreamTests
{
    [Fact]
    public void StereoImaAdpcmPreservesChannelSeparationAndLoopsWithZeroSteadyStateAllocations()
    {
        const int sampleRate = 48000;
        const int frames = 1024;
        var stereo = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            stereo[i * 2] = MathF.Sin(2f * MathF.PI * 220f * i / sampleRate) * 0.7f;
            stereo[i * 2 + 1] = -MathF.Sin(2f * MathF.PI * 440f * i / sampleRate) * 0.4f;
        }

        var encoded = ImaAdpcmCodec.EncodeStereo(stereo, sampleRate);
        using var stream = new ImaAdpcmStreamSource(encoded);
        Assert.Equal(2, stream.Channels);
        Assert.Equal(sampleRate, stream.SampleRate);
        Assert.Equal(frames, stream.TotalFrames);

        var buffer = new float[256 * 2];
        var read = stream.ReadFrames(buffer, loop: false);
        Assert.Equal(256, read);

        // Verify left and right channels differ (not duplicated mono)
        var diffSum = 0f;
        for (var i = 0; i < 256; i++)
            diffSum += MathF.Abs(buffer[i * 2] - buffer[i * 2 + 1]);
        Assert.True(diffSum > 10f);

        // Zero-allocation streaming read check
        for (var i = 0; i < 10; i++)
            _ = stream.ReadFrames(buffer, loop: true);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
            _ = stream.ReadFrames(buffer, loop: true);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void AudioBankRoundTripsCompressedAndRawClipsAndDetectsTampering()
    {
        var monoSamples = new float[512];
        for (var i = 0; i < monoSamples.Length; i++)
            monoSamples[i] = MathF.Sin(2f * MathF.PI * 330f * i / 48000f) * 0.6f;
        var monoClip = new AudioClip("ui/click", 48000, 1, monoSamples);

        var stereoSamples = new float[512 * 2];
        for (var i = 0; i < 512; i++)
        {
            stereoSamples[i * 2] = MathF.Cos(2f * MathF.PI * 200f * i / 48000f) * 0.5f;
            stereoSamples[i * 2 + 1] = MathF.Sin(2f * MathF.PI * 600f * i / 48000f) * 0.5f;
        }
        var stereoClip = new AudioClip("ambient/wind", 48000, 2, stereoSamples);

        var writer = new AudioBankWriter();
        writer.AddClip("ui/click", monoClip, compressToImaAdpcm: false);
        writer.AddClip("ambient/wind", stereoClip, compressToImaAdpcm: true);

        using var ms = new MemoryStream();
        writer.WriteToStream(ms);
        var bankBytes = ms.ToArray();

        var reader = AudioBankReader.Load(bankBytes);
        Assert.Equal(2, reader.EntryCount);
        Assert.True(reader.Contains("ui/click"));
        Assert.True(reader.Contains("ambient/wind"));

        var decodedMono = reader.DecodeClip("ui/click");
        Assert.Equal(monoSamples.Length, decodedMono.Samples.Length);
        Assert.Equal(monoSamples[17], decodedMono.Samples.Span[17], 5);

        Assert.True(reader.TryCreateStream("ambient/wind", out var windStream));
        Assert.NotNull(windStream);
        using (windStream)
        {
            Assert.Equal(2, windStream.Channels);
            var outBuf = new float[128 * 2];
            Assert.Equal(128, windStream.ReadFrames(outBuf, loop: false));
        }

        // Tamper right after header and confirm checksum rejects it.
        bankBytes[AudioBankWriter.HeaderSize + 4] ^= 0xFF;
        var tamperedReader = AudioBankReader.Load(bankBytes);
        Assert.Throws<InvalidDataException>(() => tamperedReader.DecodeClip("ui/click"));
    }
}
