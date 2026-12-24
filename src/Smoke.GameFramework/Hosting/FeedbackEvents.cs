using System.Numerics;

namespace Smoke.Hosting;

/// <summary>Standard zero-allocation gamepad vibration pulse published over <see cref="GameEventBus"/>.</summary>
public readonly record struct HapticPulseEvent(
    float LowFrequency,
    float HighFrequency,
    float DurationSeconds);

/// <summary>Standard zero-allocation camera impulse/shake published over <see cref="GameEventBus"/>.</summary>
public readonly record struct CameraImpulseEvent(
    float DurationSeconds,
    float Intensity,
    float PitchKickRadians = 0f);

/// <summary>Standard zero-allocation transient HUD banner notice published over <see cref="GameEventBus"/>.</summary>
public readonly record struct BannerNoticeEvent(
    int CategoryId,
    float DurationSeconds,
    int Payload = 0);

/// <summary>Standard zero-allocation 3D audio cue published over <see cref="GameEventBus"/>.</summary>
public readonly record struct AudioCueEvent(
    int CueId,
    Vector3 Position,
    int Variant = 0);

/// <summary>Builder extensions for reserving standard framework feedback channels on <see cref="GameEventBus"/>.</summary>
public static class FeedbackEventsHostBuilderExtensions
{
    public static GameHostBuilder AddStandardFeedbackEvents(
        this GameHostBuilder builder,
        int hapticCapacity = 8,
        int cameraImpulseCapacity = 8,
        int bannerNoticeCapacity = 16,
        int audioCueCapacity = 32)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .ReserveEvents<HapticPulseEvent>(hapticCapacity)
            .ReserveEvents<CameraImpulseEvent>(cameraImpulseCapacity)
            .ReserveEvents<BannerNoticeEvent>(bannerNoticeCapacity)
            .ReserveEvents<AudioCueEvent>(audioCueCapacity);
    }
}
