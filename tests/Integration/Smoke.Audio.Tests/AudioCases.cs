using Smoke.Mathematics;
using System.Buffers.Binary;
using System.Numerics;

namespace Smoke.Audio.Tests;

internal static class AudioCases
{
    public static void ValidateListenerBasisMatchesCamera3D()
    {
        var camera = Camera3D.CreateOrbit(new Vector3(1f, 2f, 3f), yaw: 0.45f, pitch: 0.35f, distance: 8f);
        camera.ComputeBasis(out var camRight, out var camUp, out var camForward);

        var listener = AudioListener.FromCamera(in camera, new Vector3(1f, 0f, -2f));
        Require(Vector3.Distance(listener.Position, camera.Eye) < 1e-5f, "FromCamera position matches camera.Eye");
        Require(Vector3.Distance(listener.Forward, camForward) < 1e-5f, "FromCamera forward matches Camera3D basis");
        Require(Vector3.Distance(listener.Up, camUp) < 1e-5f, "FromCamera up matches Camera3D basis");
        Require(Vector3.Distance(listener.Right, camRight) < 1e-5f, "FromCamera right matches Camera3D basis");
        Require(listener.Velocity == new Vector3(1f, 0f, -2f), "FromCamera preserves velocity");

        var headPos = new Vector3(5f, 6f, 7f);
        var headListener = AudioListener.FromCameraOrientation(headPos, in camera);
        Require(Vector3.Distance(headListener.Position, headPos) < 1e-5f &&
                Vector3.Distance(headListener.Right, camRight) < 1e-5f,
            "FromCameraOrientation uses explicit position and camera basis");

        var vertical = AudioListener.Create(Vector3.Zero, Vector3.UnitY, Vector3.UnitY);
        Require(MathF.Abs(Vector3.Dot(vertical.Forward, vertical.Right)) < 1e-5f &&
                MathF.Abs(Vector3.Dot(vertical.Forward, vertical.Up)) < 1e-5f &&
                MathF.Abs(Vector3.Dot(vertical.Right, vertical.Up)) < 1e-5f,
            "collinear up fallback still yields an orthonormal listener frame");
    }

    public static void ValidateStereoPanningLeftCenterRightAndRear()
    {
        var mono = CreateConstantClip("mono", 48000, 1, 480, 1f);
        using var engine = AudioEngine.CreateHeadless();
        Span<float> stereo = stackalloc float[128];

        // Listener looks along -Z, so +X is right and -X is left.
        engine.Listener = AudioListener.Default;

        engine.Play(mono, AudioPlayOptions.Create3D(new Vector3(5f, 0f, 0f), minDistance: 5f, maxDistance: 50f));
        engine.RenderHeadless(stereo);
        Require(MathF.Abs(stereo[0]) < 1e-4f && stereo[1] > 0.97f,
            $"source to listener right at minDistance pans into right channel (L={stereo[0]}, R={stereo[1]})");
        engine.StopAll();

        engine.Play(mono, AudioPlayOptions.Create3D(new Vector3(2.5f, 0f, 0f), minDistance: 5f, maxDistance: 50f));
        engine.RenderHeadless(stereo);
        Require(stereo[0] > 0.35f && stereo[1] > stereo[0],
            $"near-field source inside minDistance blends smoothly toward center (L={stereo[0]}, R={stereo[1]})");
        engine.StopAll();

        engine.Play(mono, AudioPlayOptions.Create3D(new Vector3(-5f, 0f, 0f), minDistance: 5f, maxDistance: 50f));
        engine.RenderHeadless(stereo);
        Require(stereo[0] > 0.97f && MathF.Abs(stereo[1]) < 1e-4f,
            $"source to listener left at minDistance pans into left channel (L={stereo[0]}, R={stereo[1]})");
        engine.StopAll();

        engine.Play(mono, AudioPlayOptions.Create3D(new Vector3(0f, 0f, -5f), minDistance: 5f, maxDistance: 50f));
        engine.RenderHeadless(stereo);
        var expectedCenter = MathF.Sqrt(0.5f);
        Require(MathF.Abs(stereo[0] - stereo[1]) < 1e-4f && MathF.Abs(stereo[0] - expectedCenter) < 1e-3f,
            $"source directly ahead yields constant-power center pan (L={stereo[0]}, R={stereo[1]})");
        engine.StopAll();

        engine.Play(mono, AudioPlayOptions.Create3D(new Vector3(0f, 0f, 5f), minDistance: 5f, maxDistance: 50f));
        engine.RenderHeadless(stereo);
        Require(MathF.Abs(stereo[0] - stereo[1]) < 1e-4f && MathF.Abs(stereo[0] - expectedCenter * 0.88f) < 1e-3f,
            $"source behind listener applies rear attenuation (L={stereo[0]}, R={stereo[1]})");
        engine.StopAll();

        var stereoSamples = new float[256];
        for (var i = 0; i < 128; i++)
        {
            stereoSamples[i * 2] = 0.4f;
            stereoSamples[i * 2 + 1] = -0.6f;
        }
        var stereoClip = AudioClip.CreateFromOwned("stereo2d", 48000, 2, stereoSamples);
        engine.Play(stereoClip, AudioPlayOptions.Create2D(AudioBus.Sfx, volume: 1f, pan: 0f));
        engine.RenderHeadless(stereo);
        Require(MathF.Abs(stereo[0] - 0.4f) < 1e-5f && MathF.Abs(stereo[1] - (-0.6f)) < 1e-5f,
            "2D stereo clip at pan=0 preserves left/right channels at unity gain");
    }

    public static void ValidateDistanceAttenuationModels()
    {
        Require(AudioSpatializer.ComputeDistanceAttenuation(0.5f, 2f, 20f, 1f, AudioDistanceModel.InverseClamped) == 1f,
            "within minDistance attenuation is 1");
        Require(AudioSpatializer.ComputeDistanceAttenuation(25f, 2f, 20f, 1f, AudioDistanceModel.InverseClamped) == 0f,
            "beyond maxDistance attenuation is 0");

        var linearMid = AudioSpatializer.ComputeDistanceAttenuation(11f, 2f, 20f, 1f, AudioDistanceModel.LinearClamped);
        Require(MathF.Abs(linearMid - 0.5f) < 1e-5f, "LinearClamped midpoint is 0.5");

        var invDouble = AudioSpatializer.ComputeDistanceAttenuation(4f, 2f, 100f, 1f, AudioDistanceModel.InverseClamped);
        Require(MathF.Abs(invDouble - 0.5f) < 1e-5f, "InverseClamped at 2x minDistance with rolloff 1 is 0.5");

        var expDouble = AudioSpatializer.ComputeDistanceAttenuation(4f, 2f, 100f, 2f, AudioDistanceModel.ExponentialClamped);
        Require(MathF.Abs(expDouble - 0.25f) < 1e-5f, "ExponentialClamped at 2x minDistance with rolloff 2 is 0.25");

        foreach (var model in Enum.GetValues<AudioDistanceModel>())
        {
            var prev = 1.0001f;
            for (var d = 2f; d <= 20f; d += 0.5f)
            {
                var g = AudioSpatializer.ComputeDistanceAttenuation(d, 2f, 20f, 1f, model);
                Require(g <= prev + 1e-6f && g >= 0f, $"{model} attenuation is monotonically non-increasing (d={d}, g={g})");
                prev = g;
            }
            Require(AudioSpatializer.ComputeDistanceAttenuation(20f, 2f, 20f, 1f, model) == 0f,
                $"{model} reaches zero cleanly at maxDistance");
        }
    }

    public static void ValidatePitchResamplingAndDoppler()
    {
        // 24 kHz clip (240 frames = 10 ms) played on 48 kHz engine -> 480 frames at pitch 1, 240 frames at pitch 2.
        var clip = CreateConstantClip("24k", 24000, 1, 240, 0.5f);
        using var engine = AudioEngine.CreateHeadless(sampleRate: 48000);
        Span<float> buf = stackalloc float[240 * 2];

        var normal = engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Sfx, pitch: 1f));
        engine.RenderHeadless(buf);
        Require(engine.IsPlaying(normal), "24 kHz 10ms clip is still playing after 5ms at pitch 1");
        engine.RenderHeadless(buf);
        Require(!engine.IsPlaying(normal), "24 kHz 10ms clip finishes after 10ms at pitch 1");

        var fast = engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Sfx, pitch: 2f));
        engine.RenderHeadless(buf);
        Require(!engine.IsPlaying(fast), "24 kHz 10ms clip finishes in 5ms at pitch 2");

        var listener = AudioListener.Default;
        var approaching = AudioSpatializer.ComputeDopplerPitch(in listener, new Vector3(0f, 0f, -10f),
            new Vector3(0f, 0f, 34.3f), dopplerFactor: 1f);
        var receding = AudioSpatializer.ComputeDopplerPitch(in listener, new Vector3(0f, 0f, -10f),
            new Vector3(0f, 0f, -34.3f), dopplerFactor: 1f);
        Require(MathF.Abs(approaching - 1.1111112f) < 1e-4f, $"approaching source increases Doppler pitch ({approaching})");
        Require(MathF.Abs(receding - 0.9090909f) < 1e-4f, $"receding source lowers Doppler pitch ({receding})");
    }

    public static void ValidateBusMixingMuteAndPause()
    {
        var clip = CreateConstantClip("bus", 48000, 1, 4800, 0.5f);
        using var engine = AudioEngine.CreateHeadless();
        Span<float> stereo = stackalloc float[256];

        var sfx = engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Sfx, loop: true));
        engine.RenderHeadless(stereo);
        var fullLeft = stereo[0];

        engine.SetBusVolume(AudioBus.Sfx, 0.5f);
        engine.RenderHeadless(stereo); // Ramps smoothly across this block.
        engine.RenderHeadless(stereo); // Settled at target gain.
        Require(MathF.Abs(stereo[0] - fullLeft * 0.5f) < 1e-3f, "bus volume scales output linearly");

        engine.SetBusMuted(AudioBus.Sfx, true);
        var ui = engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.UI, loop: true));
        engine.RenderHeadless(stereo); // Ramps Sfx down to zero.
        engine.RenderHeadless(stereo); // Only UI remains.
        Require(MathF.Abs(stereo[0] - fullLeft) < 1e-3f, "muting Sfx silences Sfx while UI remains audible");

        engine.SetBusMuted(AudioBus.Master, true);
        engine.RenderHeadless(stereo); // Ramps Master down to zero.
        engine.RenderHeadless(stereo);
        Require(stereo[0] == 0f && stereo[1] == 0f, "muting Master silences all buses");

        engine.SetBusMuted(AudioBus.Master, false);
        engine.SetBusMuted(AudioBus.Sfx, false);
        engine.Stop(ui);
        engine.SetBusPaused(AudioBus.Sfx, true);
        engine.RenderHeadless(stereo);
        Require(stereo[0] == 0f && engine.IsPlaying(sfx), "pausing Sfx silences output without retiring the voice");

        engine.SetBusPaused(AudioBus.Sfx, false);
        engine.RenderHeadless(stereo);
        engine.RenderHeadless(stereo);
        Require(stereo[0] > 0.1f, "unpausing Sfx resumes voice playback");

        engine.Stop(sfx);
        engine.SetBusVolume(AudioBus.Master, 0.5f);
        var masterVoice = engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Master, loop: true));
        engine.RenderHeadless(stereo);
        Require(MathF.Abs(stereo[0] - fullLeft * 0.5f) < 1e-3f && engine.IsPlaying(masterVoice),
            $"Master bus voice applies Master volume once without squaring ({stereo[0]})");
    }

    public static void ValidateLoopingLifecycleAndStaleHandles()
    {
        var ramp = new float[100];
        for (var i = 0; i < ramp.Length; i++)
            ramp[i] = 0.2f;
        var clip = AudioClip.CreateFromOwned("loop", 48000, 1, ramp);

        using var engine = AudioEngine.CreateHeadless(maxVoices: 2);
        Span<float> buf = stackalloc float[512];

        var looping = engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Ambient, loop: true));
        for (var i = 0; i < 10; i++)
        {
            engine.RenderHeadless(buf);
            Require(engine.IsPlaying(looping), "looping voice stays active across many loop boundaries");
        }

        engine.Stop(looping);
        Require(!engine.IsPlaying(looping), "Stop retires looping voice immediately");

        var replacement = engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Ambient, loop: true));
        Require(replacement != looping && replacement.Generation != looping.Generation,
            "reused slot increments generation so stale handles stay distinct");
        engine.Stop(looping); // Must NOT stop replacement.
        Require(engine.IsPlaying(replacement), "stopping stale handle does not affect replacement voice");
    }

    public static void ValidateVoiceStealingPriorityAndSoftLimiter()
    {
        var clip = CreateConstantClip("steal", 48000, 1, 4800, 0.8f);
        using var engine = AudioEngine.CreateHeadless(maxVoices: 4);
        Span<float> buf = stackalloc float[256];

        var lowHandles = new AudioVoiceHandle[4];
        for (var i = 0; i < 4; i++)
            lowHandles[i] = engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Sfx, volume: 0.2f, loop: true, priority: 40));

        var high = engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Sfx, volume: 1f, loop: true, priority: 200));
        Require(high.IsValid && engine.IsPlaying(high), "higher-priority voice steals a lower-priority slot");
        var stats = engine.GetStats();
        Require(stats.StolenVoices == 1 && stats.ActiveVoices == 4, $"expected 1 stolen and 4 active voices, got {stats}");

        engine.StopAll();
        for (var i = 0; i < 4; i++)
            engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Sfx, volume: 1f, loop: true, priority: 255));

        var dropped = engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Sfx, volume: 0.1f, priority: 10));
        Require(dropped == AudioVoiceHandle.Invalid && engine.GetStats().DroppedVoices == 1,
            "lower-priority voice is dropped when all slots hold higher-priority looping voices");

        engine.RenderHeadless(buf);
        for (var i = 0; i < buf.Length; i++)
            Require(buf[i] > 0.9f && buf[i] <= 1.0f, $"soft limiter smoothly bounds loud sum ({buf[i]})");

        engine.StopAll();
        engine.Play(clip, AudioPlayOptions.Create2D(AudioBus.Sfx, volume: 1.8f));
        engine.RenderHeadless(buf);
        Require(buf[0] > 0.9f && buf[0] < 1.0f, $"moderate overload stays strictly below 1.0 ({buf[0]})");
    }

    public static void ValidateWavDecodeEncodeRoundTripAndErrors()
    {
        var samples = new float[256];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = MathF.Sin(i * 0.1f) * 0.75f;

        var mono = AudioClip.CreateFromOwned("sine", 44100, 1, samples);
        var wavBytes = WavAudioDecoder.EncodePcm16(mono);
        var decodedSpan = WavAudioDecoder.Decode(wavBytes, "decoded");
        Require(decodedSpan.SampleRate == 44100 && decodedSpan.Channels == 1 && decodedSpan.FrameCount == 256,
            "PCM-16 WAV round-trip preserves metadata");
        for (var i = 0; i < samples.Length; i++)
            Require(MathF.Abs(decodedSpan.Samples.Span[i] - samples[i]) < 1e-4f, "PCM-16 round-trip matches source");

        using var ms = new MemoryStream(wavBytes);
        var decodedStream = WavAudioDecoder.Decode(ms, "stream");
        Require(decodedStream.FrameCount == 256, "stream WAV decode succeeds");

        // 8-bit PCM + odd-sized JUNK chunk padding test.
        var wav8 = BuildCustomWav(1, 1, 22050, 8, [128, 255, 0], includeOddJunkChunk: true);
        var clip8 = WavAudioDecoder.Decode(wav8, "pcm8");
        Require(clip8.FrameCount == 3 && MathF.Abs(clip8.Samples.Span[0]) < 1e-5f && clip8.Samples.Span[1] > 0.98f && clip8.Samples.Span[2] == -1f,
            "8-bit PCM WAV with odd-sized JUNK chunk decodes cleanly");

        // 24-bit PCM test (0x7FFFFF -> ~+1, 0x800000 -> -1).
        var wav24 = BuildCustomWav(1, 1, 48000, 24, [0xFF, 0xFF, 0x7F, 0x00, 0x00, 0x80]);
        var clip24 = WavAudioDecoder.Decode(wav24, "pcm24");
        Require(clip24.FrameCount == 2 && clip24.Samples.Span[0] > 0.999f && clip24.Samples.Span[1] == -1f,
            "24-bit signed PCM WAV decodes cleanly");

        // 32-bit PCM test.
        Span<byte> pcm32Data = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(pcm32Data.Slice(0, 4), int.MaxValue);
        BinaryPrimitives.WriteInt32LittleEndian(pcm32Data.Slice(4, 4), int.MinValue);
        var clip32 = WavAudioDecoder.Decode(BuildCustomWav(1, 2, 48000, 32, pcm32Data), "pcm32");
        Require(clip32.Channels == 2 && clip32.FrameCount == 1 && clip32.Samples.Span[0] > 0.999f && clip32.Samples.Span[1] == -1f,
            "32-bit signed stereo PCM WAV decodes cleanly");

        // 32-bit IEEE float test.
        Span<byte> floatData = stackalloc byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(floatData.Slice(0, 4), 0.35f);
        BinaryPrimitives.WriteSingleLittleEndian(floatData.Slice(4, 4), -0.65f);
        var clipFloat = WavAudioDecoder.Decode(BuildCustomWav(3, 1, 48000, 32, floatData), "float32");
        Require(clipFloat.FrameCount == 2 && MathF.Abs(clipFloat.Samples.Span[0] - 0.35f) < 1e-6f &&
                MathF.Abs(clipFloat.Samples.Span[1] - (-0.65f)) < 1e-6f,
            "IEEE float32 WAV decodes cleanly");

        // WAVE_FORMAT_EXTENSIBLE (IEEE float).
        var extWav = BuildExtensibleFloatWav(48000, 2, floatData);
        var clipExt = WavAudioDecoder.Decode(extWav, "extensible");
        Require(clipExt.Channels == 2 && clipExt.FrameCount == 1 && MathF.Abs(clipExt.Samples.Span[0] - 0.35f) < 1e-6f,
            "WAVE_FORMAT_EXTENSIBLE IEEE float WAV decodes cleanly");

        RequireThrows<InvalidDataException>(() => WavAudioDecoder.Decode([1, 2, 3]), "truncated header fails");
        RequireThrows<InvalidDataException>(() => WavAudioDecoder.Decode(BuildCustomWav(2, 1, 48000, 16, [0, 0])), "ADPCM format tag fails");
        RequireThrows<InvalidDataException>(() => WavAudioDecoder.Decode(BuildCustomWav(1, 3, 48000, 16, [0, 0, 0, 0, 0, 0])), "3 channels fails");
        RequireThrows<InvalidDataException>(() => WavAudioDecoder.Decode(BuildCustomWav(1, 1, 48000, 12, [0, 0])), "12-bit PCM fails");
    }

    public static void ValidateZeroAllocationHotPath()
    {
        var clip = CreateConstantClip("hot", 48000, 1, 4096, 0.25f);
        using var engine = AudioEngine.CreateHeadless(maxVoices: 64);
        for (var i = 0; i < 32; i++)
        {
            engine.Play(clip, AudioPlayOptions.Create3D(new Vector3((i - 16) * 1.2f, 0f, -5f), loop: true, dopplerFactor: 1f));
        }

        var buffer = new float[256 * 2];
        for (var i = 0; i < 10; i++)
            engine.RenderHeadless(buffer);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            engine.RenderHeadless(buffer);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Require(allocated == 0, $"audio mixing hot path must allocate 0 bytes (allocated {allocated} bytes)");
    }

    public static void ValidateDefaultEngineLifecycleAndFallback()
    {
        var diagnostics = new List<string>();
        using var engine = AudioEngine.CreateDefault(diagnosticHandler: diagnostics.Add);
        var clip = CreateConstantClip("silent", 48000, 1, 480, 0.1f);
        var voice = engine.Play(clip, AudioPlayOptions.Create3D(new Vector3(2f, 0f, -4f), volume: 0f));
        engine.Listener = AudioListener.Create(new Vector3(0f, 1f, 0f), -Vector3.UnitZ, Vector3.UnitY);
        engine.SetVoicePosition(voice, new Vector3(-2f, 0f, -4f));
        var stats = engine.GetStats();
        Require(stats.SampleRate == 48000 && !string.IsNullOrEmpty(stats.BackendName), "default engine exposes valid stats");
        engine.StopAll();
        engine.Dispose();
        engine.Dispose(); // Idempotent dispose.
    }

    public static void ValidateNullOutputAdvanceFinishesOneShots()
    {
        // 4800 frames at 48 kHz is exactly 100 ms of audio.
        var shot = CreateConstantClip("shot", 48000, 1, 4800, 0.5f);
        var loop = CreateConstantClip("loop", 48000, 1, 4800, 0.5f);
        using var engine = AudioEngine.CreateHeadless(maxVoices: 2);

        var oneShot = engine.Play(shot, AudioPlayOptions.Create2D());
        var looping = engine.Play(loop, AudioPlayOptions.Create2D(loop: true));
        Require(engine.IsPlaying(oneShot) && engine.IsPlaying(looping), "voices start playing");

        engine.Advance(0.05);
        Require(engine.IsPlaying(oneShot), "one-shot is still playing halfway through the clip");
        engine.Advance(0.0501);
        Require(!engine.IsPlaying(oneShot), "one-shot finishes once the null output has consumed its duration");
        Require(engine.IsPlaying(looping), "looping voice keeps playing");
        Require(engine.GetStats().ActiveVoices == 1, "finished one-shot releases its voice slot");

        // The freed slot is reused without stealing or dropping anything, round after round.
        for (var i = 0; i < 8; i++)
        {
            var next = engine.Play(shot, AudioPlayOptions.Create2D());
            Require(next.IsValid && engine.IsPlaying(next), $"one-shot {i} gets a free slot");
            engine.Advance(0.11);
            Require(!engine.IsPlaying(next), $"one-shot {i} finishes");
        }

        var stats = engine.GetStats();
        Require(stats.StolenVoices == 0 && stats.DroppedVoices == 0 && stats.ActiveVoices == 1,
            $"no voices stolen or dropped (stolen={stats.StolenVoices}, dropped={stats.DroppedVoices})");
        Require(stats.RenderedFrames == (long)(0.05 * 48000) + (long)(0.0501 * 48000) + 8 * (long)(0.11 * 48000),
            $"mixer consumed frames at the configured sample rate (rendered={stats.RenderedFrames})");

        // Sub-frame durations accumulate instead of being lost.
        var before = engine.GetStats().RenderedFrames;
        for (var i = 0; i < 48; i++)
            engine.Advance(0.5 / 48000.0);
        Require(engine.GetStats().RenderedFrames - before == 24, "fractional frames carry over between calls");

        RequireThrows<ArgumentOutOfRangeException>(() => engine.Advance(-1.0), "negative elapsed time is rejected");
        RequireThrows<ArgumentOutOfRangeException>(() => engine.Advance(double.NaN), "NaN elapsed time is rejected");

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            engine.Advance(1.0 / 60.0);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Require(allocated == 0, $"advancing the null output allocates 0 bytes (allocated {allocated} bytes)");
    }

    internal static AudioClip CreateConstantClip(string name, int sampleRate, int channels, int frames, float value)
    {
        var samples = new float[frames * channels];
        Array.Fill(samples, value);
        return AudioClip.CreateFromOwned(name, sampleRate, channels, samples);
    }

    private static byte[] BuildCustomWav(ushort formatTag, ushort channels, uint sampleRate, ushort bitsPerSample,
        ReadOnlySpan<byte> payload, bool includeOddJunkChunk = false)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(0u);
        bw.Write("WAVE"u8);

        if (includeOddJunkChunk)
        {
            bw.Write("JUNK"u8);
            bw.Write(3u);
            bw.Write((byte)1);
            bw.Write((byte)2);
            bw.Write((byte)3);
            bw.Write((byte)0); // Word-alignment pad byte.
        }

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

        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(bytes.Length - 8));
        return bytes;
    }

    private static byte[] BuildExtensibleFloatWav(uint sampleRate, ushort channels, ReadOnlySpan<byte> payload)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(0u);
        bw.Write("WAVE"u8);

        var blockAlign = (ushort)(channels * 4);
        bw.Write("fmt "u8);
        bw.Write(40u);
        bw.Write((ushort)0xFFFE);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * blockAlign);
        bw.Write(blockAlign);
        bw.Write((ushort)32);
        bw.Write((ushort)22);
        bw.Write((ushort)32);
        bw.Write(3u);
        bw.Write(new byte[] { 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 });

        bw.Write("data"u8);
        bw.Write((uint)payload.Length);
        bw.Write(payload);

        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(bytes.Length - 8));
        return bytes;
    }

    private static void RequireThrows<TException>(Action action, string message) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException($"{message} (expected {typeof(TException).Name})");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
