using System.Numerics;
using Xunit;

namespace Smoke.Audio.Tests;

public sealed class AudioFoundationTests
{
    private static float[] CreateSine(float freqHz, int sampleRate, int frames, float amplitude = 0.6f)
    {
        var samples = new float[frames];
        for (var i = 0; i < frames; i++)
            samples[i] = MathF.Sin(MathF.Tau * freqHz * i / sampleRate) * amplitude;
        return samples;
    }

    private static float ComputeRms(ReadOnlySpan<float> interleaved)
    {
        double sum = 0;
        for (var i = 0; i < interleaved.Length; i++)
            sum += interleaved[i] * interleaved[i];
        return MathF.Sqrt((float)(sum / Math.Max(1, interleaved.Length)));
    }

    [Fact]
    public void ImaAdpcmCompressesFourToOneAndStreamsLoopedAndOneShot()
    {
        const int sampleRate = 48000;
        var sourceSamples = CreateSine(440f, sampleRate, 2048, 0.7f);
        var encoded = ImaAdpcmCodec.EncodeMono(sourceSamples, sampleRate);

        // ~4:1 compression vs 16-bit PCM (2048 * 2 = 4096 bytes -> ~1043 bytes).
        Assert.True(encoded.Length < sourceSamples.Length * sizeof(short) / 3);

        using var engine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
        using var stream = new ImaAdpcmStreamSource(encoded);

        var handle = engine.PlayStream(stream, AudioPlayOptions.Create2D(AudioBus.Ambient, volume: 1f, loop: false));
        Assert.True(engine.IsPlaying(handle));

        var buffer = new float[1024 * 2];
        engine.RenderHeadless(buffer);
        Assert.True(ComputeRms(buffer) > 0.25f);

        // Finish remaining samples and verify one-shot retires cleanly.
        engine.RenderHeadless(buffer);
        engine.RenderHeadless(buffer);
        Assert.False(engine.IsPlaying(handle));

        // Reset and play looped: stays active well past stream length.
        stream.Reset();
        var loopHandle = engine.PlayStream(stream, AudioPlayOptions.Create2D(AudioBus.Ambient, volume: 0.8f, loop: true));
        for (var i = 0; i < 6; i++)
            engine.RenderHeadless(buffer);
        Assert.True(engine.IsPlaying(loopHandle));
        Assert.True(ComputeRms(buffer) > 0.2f);
    }

    [Fact]
    public void AcousticOcclusionAttenuatesHighFrequenciesMoreThanLowFrequencies()
    {
        const int sampleRate = 48000;
        var lowClip = new AudioClip("low", sampleRate, 1, CreateSine(150f, sampleRate, 4096, 0.6f));
        var highClip = new AudioClip("high", sampleRate, 1, CreateSine(6000f, sampleRate, 4096, 0.6f));

        var buf = new float[2048 * 2];

        float MeasureRms(AudioClip clip, float occlusion)
        {
            using var engine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
            engine.Play(clip, AudioPlayOptions.Create3D(new Vector3(0f, 0f, -2f), occlusion: occlusion, reverbSend: 0f));
            engine.RenderHeadless(buf);
            return ComputeRms(buf);
        }

        var lowOpen = MeasureRms(lowClip, 0f);
        var lowOccluded = MeasureRms(lowClip, 0.9f);
        var highOpen = MeasureRms(highClip, 0f);
        var highOccluded = MeasureRms(highClip, 0.9f);

        var lowRatio = lowOccluded / lowOpen;
        var highRatio = highOccluded / highOpen;

        Assert.True(highRatio < lowRatio * 0.45f,
            $"Expected high-frequency occlusion ratio ({highRatio:F3}) to be much lower than low-frequency ratio ({lowRatio:F3}).");
    }

    [Fact]
    public void ReverbZoneProducesStereoTailAfterImpulseFinishes()
    {
        const int sampleRate = 48000;
        var impulse = new float[256];
        for (var i = 0; i < 64; i++)
            impulse[i] = 0.85f * (1f - i / 64f);
        var clip = new AudioClip("clap", sampleRate, 1, impulse);

        using var engine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
        engine.Reverb = AudioReverbSettings.InteriorRoom;

        var handle = engine.Play(clip, AudioPlayOptions.Create3D(new Vector3(0f, 0f, -2f), reverbSend: 0.9f));
        var block = new float[512 * 2];
        engine.RenderHeadless(block);
        Assert.False(engine.IsPlaying(handle));

        // Render subsequent blocks after the dry voice ended: reverb tail must still ring.
        var tailEnergy = 0f;
        for (var i = 0; i < 6; i++)
        {
            engine.RenderHeadless(block);
            tailEnergy += ComputeRms(block);
        }
        Assert.True(tailEnergy > 0.01f, $"Expected audible reverb tail energy, got {tailEnergy}.");
    }

    [Fact]
    public void StreamingOcclusionAndReverbAllocateZeroBytesOnRenderHotPath()
    {
        const int sampleRate = 48000;
        var encoded = ImaAdpcmCodec.EncodeMono(CreateSine(220f, sampleRate, 2048, 0.4f), sampleRate);
        var clip = new AudioClip("tone", sampleRate, 1, CreateSine(880f, sampleRate, 2048, 0.4f));

        using var engine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
        engine.Reverb = AudioReverbSettings.InteriorRoom;
        using var stream = new ImaAdpcmStreamSource(encoded);

        engine.PlayStream(stream, AudioPlayOptions.Create2D(AudioBus.Ambient, volume: 0.6f, loop: true, reverbSend: 0.4f));
        var occluded = engine.Play(clip, AudioPlayOptions.Create3D(new Vector3(2f, 0f, -3f), loop: true, occlusion: 0.7f, reverbSend: 0.5f));

        var buffer = new float[256 * 2];
        // Warmup.
        engine.RenderHeadless(buffer);
        engine.SetVoiceOcclusion(occluded, 0.65f);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
            engine.RenderHeadless(buffer);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void OcclusionAndReverbZoneTransitionsAreClickFree()
    {
        const int sampleRate = 48000;
        var tone = new AudioClip("tone", sampleRate, 1, CreateSine(220f, sampleRate, sampleRate * 2, 0.45f));

        using var engine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
        engine.Reverb = AudioReverbSettings.OutdoorOpen;
        var voice = engine.Play(tone, AudioPlayOptions.Create3D(new Vector3(1.5f, 0f, -2f), loop: true, occlusion: 0f, reverbSend: 0.8f));

        var block = new float[256 * 2];
        engine.RenderHeadless(block);
        var prevL = block[^2];
        var prevR = block[^1];
        var maxDelta = 0f;

        for (var step = 0; step < 12; step++)
        {
            if (step == 2)
            {
                engine.SetVoiceOcclusion(voice, 0.85f);
                engine.Reverb = AudioReverbSettings.InteriorRoom;
            }
            else if (step == 5)
            {
                engine.Reverb = AudioReverbSettings.ConcreteHall;
            }
            else if (step == 8)
            {
                engine.SetVoiceOcclusion(voice, 0f);
                engine.Reverb = AudioReverbSettings.OutdoorOpen;
            }

            engine.RenderHeadless(block);
            for (var f = 0; f < 256; f++)
            {
                var l = block[f * 2];
                var r = block[f * 2 + 1];
                maxDelta = MathF.Max(maxDelta, MathF.Abs(l - prevL));
                maxDelta = MathF.Max(maxDelta, MathF.Abs(r - prevR));
                prevL = l;
                prevR = r;
            }
        }

        Assert.True(maxDelta < 0.12f, $"Expected smooth click-free transitions across occlusion and reverb switches, got max delta {maxDelta:F4}.");
    }

    [Fact]
    public void InteriorReverbZonesProduceStrongerEarlyReflectionsThanOutdoor()
    {
        const int sampleRate = 48000;
        var impulse = new float[128];
        for (var i = 0; i < 64; i++)
            impulse[i] = 0.8f * (1f - i / 64f);
        var clip = new AudioClip("shot", sampleRate, 1, impulse);

        float MeasureEarlyEnergy(AudioReverbSettings reverb)
        {
            using var engine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
            engine.Reverb = reverb;
            engine.Play(clip, AudioPlayOptions.Create3D(new Vector3(0f, 0f, -2f), reverbSend: 0.9f));

            var dryBlock = new float[256 * 2];
            engine.RenderHeadless(dryBlock);

            var earlyBlocks = new float[1024 * 2];
            engine.RenderHeadless(earlyBlocks);
            return ComputeRms(earlyBlocks);
        }

        var outdoorRms = MeasureEarlyEnergy(AudioReverbSettings.OutdoorOpen);
        var roomRms = MeasureEarlyEnergy(AudioReverbSettings.InteriorRoom);
        var hallRms = MeasureEarlyEnergy(AudioReverbSettings.ConcreteHall);

        Assert.True(roomRms > outdoorRms * 2f, $"Expected InteriorRoom ({roomRms:F4}) >> OutdoorOpen ({outdoorRms:F4}).");
        Assert.True(hallRms > roomRms * 1.2f, $"Expected ConcreteHall ({hallRms:F4}) > InteriorRoom ({roomRms:F4}).");
    }

    [Fact]
    public void AuditoryDesensitizationAttenuatesAmbientProducesRingingAndKeepsUIClearAtZeroAlloc()
    {
        const int sampleRate = 48000;
        var ambientClip = new AudioClip("ambient", sampleRate, 1, CreateSine(1000f, sampleRate, 4096, 0.5f));
        var uiClip = new AudioClip("ui", sampleRate, 1, CreateSine(2000f, sampleRate, 4096, 0.5f));
        var block = new float[512 * 2];

        float MeasureBusRms(AudioClip clip, AudioBus bus, AudioDesensitizationState state)
        {
            using var engine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
            engine.AuditoryDesensitization = state;
            engine.Play(clip, AudioPlayOptions.Create2D(bus, volume: 0.8f, loop: true));
            engine.RenderHeadless(block);
            return ComputeRms(block);
        }

        var normalAmbient = MeasureBusRms(ambientClip, AudioBus.Ambient, AudioDesensitizationState.None);
        var desensitizedAmbient = MeasureBusRms(ambientClip, AudioBus.Ambient, new AudioDesensitizationState(0.8f, 0f, 0.85f));
        Assert.True(desensitizedAmbient < normalAmbient * 0.55f,
            $"Expected ambient attenuation under desensitization: normal={normalAmbient:F4}, desensitized={desensitizedAmbient:F4}.");

        var normalUI = MeasureBusRms(uiClip, AudioBus.UI, AudioDesensitizationState.None);
        var desensitizedUI = MeasureBusRms(uiClip, AudioBus.UI, new AudioDesensitizationState(0.95f, 0f, 0.95f));
        Assert.Equal(normalUI, desensitizedUI, 2);

        using var engine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
        engine.Reverb = AudioReverbSettings.ConcreteHall;
        engine.AuditoryDesensitization = new AudioDesensitizationState(0.85f, 0.80f, 0.75f);
        engine.Play(ambientClip, AudioPlayOptions.Create3D(new Vector3(2f, 0f, -3f), loop: true, occlusion: 0.6f, reverbSend: 0.8f));

        // Silence-only ringing check on a dedicated engine.
        using var ringEngine = AudioEngine.CreateHeadless(sampleRate: sampleRate);
        ringEngine.AuditoryDesensitization = new AudioDesensitizationState(0.5f, 0.8f, 0f);
        ringEngine.RenderHeadless(block);
        var ringRms = ComputeRms(block);
        Assert.True(ringRms > 0.01f && ringRms < 0.10f, $"Expected subtle tinnitus hum, got RMS={ringRms:F4}.");

        var renderBuf = new float[256 * 2];
        engine.RenderHeadless(renderBuf);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
            engine.RenderHeadless(renderBuf);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }
}
