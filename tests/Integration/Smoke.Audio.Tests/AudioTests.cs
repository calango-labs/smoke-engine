using System.Numerics;
using Xunit;

namespace Smoke.Audio.Tests;

public sealed class AudioTests
{
    [Fact]
    public void ListenerBasisMatchesCamera3D() => AudioCases.ValidateListenerBasisMatchesCamera3D();

    [Fact]
    public void StereoPanningMatchesLeftCenterRightAndRear() => AudioCases.ValidateStereoPanningLeftCenterRightAndRear();

    [Fact]
    public void DistanceAttenuationModelsFollowCurves() => AudioCases.ValidateDistanceAttenuationModels();

    [Fact]
    public void PitchResamplingAndDopplerAdjustPlaybackSpeed() => AudioCases.ValidatePitchResamplingAndDoppler();

    [Fact]
    public void SpatialVoiceUpdateMatchesIndividualSettersAndIgnoresStaleHandles()
    {
        using var combined = AudioEngine.CreateHeadless(maxVoices: 1);
        using var separate = AudioEngine.CreateHeadless(maxVoices: 1);
        var samples = new float[512];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = MathF.Sin(i * 0.17f) * 0.25f;
        var clip = new AudioClip("spatial probe", 48_000, 1, samples);
        var options = AudioPlayOptions.Create3D(-Vector3.UnitZ, loop: true, dopplerFactor: 1f);
        var stale = combined.Play(clip, options);
        combined.Stop(stale);
        var updated = combined.Play(clip, options);
        var reference = separate.Play(clip, options);
        var position = new Vector3(2f, 0f, -5f);
        var velocity = Vector3.UnitZ * 2f;
        const float volume = 0.63f;
        const float pitch = 1.17f;

        combined.SetSpatialVoiceParameters(updated, position, volume, pitch, velocity);
        combined.SetSpatialVoiceParameters(stale, Vector3.Zero, 0f, 0.5f);
        separate.SetVoicePosition(reference, position, velocity);
        separate.SetVoiceVolume(reference, volume);
        separate.SetVoicePitch(reference, pitch);

        var actualOutput = new float[512];
        var expectedOutput = new float[512];
        combined.RenderHeadless(actualOutput);
        separate.RenderHeadless(expectedOutput);

        Assert.Contains(actualOutput, sample => sample != 0f);
        Assert.Equal(expectedOutput, actualOutput);
    }

    [Fact]
    public void BusVolumeMuteAndPauseControlSubmixes() => AudioCases.ValidateBusMixingMuteAndPause();

    [Fact]
    public void LoopingLifecycleAndStaleHandlesAreSafe() => AudioCases.ValidateLoopingLifecycleAndStaleHandles();

    [Fact]
    public void VoiceStealingAndSoftLimiterBoundOutput() => AudioCases.ValidateVoiceStealingPriorityAndSoftLimiter();

    [Fact]
    public void WavDecoderRoundTripsAndValidatesInputs() => AudioCases.ValidateWavDecodeEncodeRoundTripAndErrors();

    [Fact]
    public void MixerRenderAllocatesZeroBytesOnHotPath() => AudioCases.ValidateZeroAllocationHotPath();

    [Fact]
    public void DefaultEngineStartsAndDisposesCleanly() => AudioCases.ValidateDefaultEngineLifecycleAndFallback();

    [Fact]
    public void NullOutputAdvanceFinishesOneShotsAndFreesVoiceSlots() => AudioCases.ValidateNullOutputAdvanceFinishesOneShots();
}
