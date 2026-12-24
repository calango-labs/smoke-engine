using Smoke.Audio.Aot;
using Smoke.Audio.Tests;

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
