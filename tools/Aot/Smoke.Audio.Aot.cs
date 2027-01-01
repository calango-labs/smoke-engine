#!/usr/bin/env dotnet
#:property PublishAot=true
#:property IsAotCompatible=true
#:project ../../src/Smoke.Audio/Smoke.Audio.csproj
#:project ../../src/Smoke.Core/Smoke.Core.csproj
#:project ../../src/Smoke.Diagnostics/Smoke.Diagnostics.csproj
#:project ../../src/Smoke.Mathematics/Smoke.Mathematics.csproj
#:include ../../tests/Integration/Smoke.Audio.Tests/AudioCases.cs

using Smoke.Audio.Tests;
using Smoke.Audio;
using Smoke.Diagnostics;
using System.Diagnostics;
using System.Numerics;

if (args is ["--profile-audio"])
{
    AudioProfile.Run();
    return;
}

AudioCases.ValidateListenerBasisMatchesCamera3D();
AudioCases.ValidateStereoPanningLeftCenterRightAndRear();
AudioCases.ValidateDistanceAttenuationModels();
AudioCases.ValidatePitchResamplingAndDoppler();
AudioCases.ValidateBusMixingMuteAndPause();
AudioCases.ValidateLoopingLifecycleAndStaleHandles();
AudioCases.ValidateVoiceStealingPriorityAndSoftLimiter();
AudioCases.ValidateWavDecodeEncodeRoundTripAndErrors();
AudioCases.ValidateZeroAllocationHotPath();
AudioCases.ValidateDefaultEngineLifecycleAndFallback();

Console.WriteLine("Native AOT 3D audio spatialization, attenuation, Doppler, bus submixing, stealing, WAV decode, zero-alloc render, and default backend: PASS");


internal static class AudioProfile
{
    private const int BlockFrames = 256;
    private const int WarmupBlocks = 50;
    private const int MeasuredBlocks = 500;
    private const double BlockBudgetMilliseconds = BlockFrames * 1000.0 / 48000.0;

    public static void Run()
    {
        Console.WriteLine(FormattableString.Invariant(
            $"Audio profile: {MeasuredBlocks} blocks of {BlockFrames} stereo frames at 48 kHz after {WarmupBlocks} warmup blocks (budget {BlockBudgetMilliseconds:F3} ms/block)."));
        foreach (var voiceCount in (ReadOnlySpan<int>)[16, 64, 256])
            Measure(voiceCount, occlusion: 0f, AudioReverbSettings.None, AudioDesensitizationState.None, "dry");

        Measure(64, occlusion: 0.72f, AudioReverbSettings.InteriorRoom, new AudioDesensitizationState(0.5f, 0.4f, 0.6f), "interior_occluded_desensitized");
    }

    private static void Measure(
        int voiceCount,
        float occlusion,
        AudioReverbSettings reverb,
        AudioDesensitizationState desensitization,
        string label)
    {
        var clip = AudioCases.CreateConstantClip("profile", 48000, 1, 48000, 0.25f);
        using var engine = AudioEngine.CreateHeadless(maxVoices: Math.Max(voiceCount, 64), sampleRate: 48000);
        engine.Reverb = reverb;
        engine.AuditoryDesensitization = desensitization;
        for (var i = 0; i < voiceCount; i++)
        {
            var angle = i * (MathF.Tau / voiceCount);
            var pos = new Vector3(MathF.Cos(angle) * 6f, 0f, MathF.Sin(angle) * 6f);
            engine.Play(clip, AudioPlayOptions.Create3D(pos, loop: true, dopplerFactor: 1f, occlusion: occlusion, reverbSend: reverb.WetMix > 0f ? 0.85f : 0f));
        }

        var buffer = new float[BlockFrames * 2];
        var timings = new FrameTimings(MeasuredBlocks);
        long allocatedBytes = 0;

        for (var block = 0; block < WarmupBlocks + MeasuredBlocks; block++)
        {
            var startBytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            engine.RenderHeadless(buffer);
            var elapsed = Stopwatch.GetTimestamp() - start;
            var blockAlloc = GC.GetAllocatedBytesForCurrentThread() - startBytes;

            if (block < WarmupBlocks)
                continue;
            allocatedBytes += blockAlloc;
            timings.Record(elapsed);
        }

        var summary = timings.SummarizeExtended();
        var budgetPct = summary.MeanMilliseconds / BlockBudgetMilliseconds * 100.0;
        Console.WriteLine(FormattableString.Invariant(
            $"Audio profile ({label}): voices={voiceCount} mean_ms={summary.MeanMilliseconds:F4} p95_ms={summary.P95Milliseconds:F4} max_ms={summary.MaxMilliseconds:F4} budget_pct={budgetPct:F2}% alloc_bytes={allocatedBytes}."));
    }
}
