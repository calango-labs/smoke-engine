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

    [Fact]
    public void Stereo2DStreamMatchesClipGainAndResamplesContinuouslyAcrossSubBlocks()
    {
        const int sampleRate = 48000;
        const int frames = 4096;
        var stereo = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            stereo[i * 2] = MathF.Sin(MathF.Tau * 220f * i / sampleRate) * 0.5f;
            stereo[i * 2 + 1] = MathF.Cos(MathF.Tau * 440f * i / sampleRate) * 0.5f;
        }

        var clip = new AudioClip("stereo", sampleRate, 2, stereo);
        var encoded = ImaAdpcmCodec.EncodeStereo(stereo, sampleRate);

        using var clipEngine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
        using var streamEngine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
        using var stream = new ImaAdpcmStreamSource(encoded);

        clipEngine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Ambient, volume: 0.7f, loop: true));
        streamEngine.PlayStream(stream, AudioPlayOptions.Create2D(AudioBus.Ambient, volume: 0.7f, loop: true));

        var clipBuf = new float[512 * 2];
        var streamBuf = new float[512 * 2];
        clipEngine.RenderHeadless(clipBuf);
        streamEngine.RenderHeadless(streamBuf);

        var clipRms = ComputeRms(clipBuf);
        var streamRms = ComputeRms(streamBuf);
        Assert.InRange(streamRms / clipRms, 0.90f, 1.10f);

        // Verify pitch = 2.0 and pitch = 0.5 produce full non-silent sub-blocks without trailing gaps or allocations.
        foreach (var pitch in new[] { 2.0f, 0.5f })
        {
            using var engine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
            using var pitchedStream = new ImaAdpcmStreamSource(encoded);
            engine.PlayStream(pitchedStream, AudioPlayOptions.Create2D(AudioBus.Ambient, volume: 0.7f, pitch: pitch, loop: true));

            var block = new float[256 * 2];
            engine.RenderHeadless(block); // warmup

            var tailOk = true;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var b = 0; b < 8; b++)
            {
                engine.RenderHeadless(block);
                var tailRms = ComputeRms(block.AsSpan((256 - 32) * 2));
                if (tailRms <= 0.05f)
                    tailOk = false;
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(tailOk, $"Expected non-silent tail across all sub-blocks for pitch={pitch}.");
            Assert.Equal(0L, allocated);
        }
    }

    [Fact]
    public async Task ReverbIsAllocatedLazilyAndConcurrentControlWithRenderIsSafe()
    {
        var beforeNoReverb = GC.GetAllocatedBytesForCurrentThread();
        using var noReverbEngine = AudioEngine.CreateHeadless();
        var noReverbBytes = GC.GetAllocatedBytesForCurrentThread() - beforeNoReverb;

        var beforeWithReverb = GC.GetAllocatedBytesForCurrentThread();
        using var withReverbEngine = AudioEngine.CreateHeadless();
        withReverbEngine.Reverb = AudioReverbSettings.InteriorRoom;
        var withReverbBytes = GC.GetAllocatedBytesForCurrentThread() - beforeWithReverb;

        Assert.True(withReverbBytes > noReverbBytes + 32_000,
            $"Expected lazy reverb allocation to add >32 KB (without={noReverbBytes}, with={withReverbBytes}).");

        var zeroBuf = new float[256 * 2];
        noReverbEngine.RenderHeadless(zeroBuf);
        var beforeRender = GC.GetAllocatedBytesForCurrentThread();
        noReverbEngine.RenderHeadless(zeroBuf);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeRender);

        // Concurrent render vs control stress test (lock-free Render path).
        var clip = AudioCases.CreateConstantClip("stress", 48000, 1, 2048, 0.2f);
        using var stress = AudioEngine.CreateHeadless(maxVoices: 16);
        var token = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        Exception? renderError = null;
        var renderTask = Task.Run(() =>
        {
            try
            {
                var buf = new float[256 * 2];
                while (!cts.IsCancellationRequested)
                    stress.RenderHeadless(buf);
            }
            catch (Exception ex)
            {
                renderError = ex;
            }
        }, token);

        for (var i = 0; i < 400; i++)
        {
            var handle = stress.Play(clip, AudioPlayOptions.Create3D(new System.Numerics.Vector3(i % 5, 0f, -2f), loop: (i & 1) == 0));
            stress.SetSpatialVoiceParameters(handle, new System.Numerics.Vector3(-1f, 0f, -3f), 0.5f, 1.1f);
            stress.SetBusVolume(AudioBus.Sfx, (i % 10) * 0.1f);
            if (i % 16 == 0)
                stress.Listener = AudioListener.Create(new System.Numerics.Vector3(0f, 1f, i % 3), -System.Numerics.Vector3.UnitZ, System.Numerics.Vector3.UnitY);
            if (i == 100)
                stress.Reverb = AudioReverbSettings.InteriorRoom;
            if (i % 3 == 0)
                stress.Stop(handle);
            if (i % 64 == 0)
                stress.StopAll();
        }
        cts.Cancel();
        await renderTask;
        Assert.Null(renderError);
    }

    [Fact]
    public void WasapiRecoverableErrorClassificationMatchesDeviceInvalidationCodes()
    {
        Assert.True(Smoke.Audio.Backends.WasapiAudioOutput.IsRecoverableDeviceError(unchecked((int)0x88890004)));
        Assert.True(Smoke.Audio.Backends.WasapiAudioOutput.IsRecoverableDeviceError(unchecked((int)0x8889000F)));
        Assert.True(Smoke.Audio.Backends.WasapiAudioOutput.IsRecoverableDeviceError(unchecked((int)0x88890010)));
        Assert.False(Smoke.Audio.Backends.WasapiAudioOutput.IsRecoverableDeviceError(unchecked((int)0x88890008)));
        Assert.False(Smoke.Audio.Backends.WasapiAudioOutput.IsRecoverableDeviceError(unchecked((int)0x80070057)));
    }

    private static float ComputeRms(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        for (var i = 0; i < samples.Length; i++)
            sum += samples[i] * samples[i];
        return MathF.Sqrt((float)(sum / Math.Max(1, samples.Length)));
    }
}
