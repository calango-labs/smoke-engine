using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Inspection.Visual;

/// <summary>Probe result reporting whether real GPU swapchain readback is available on this machine.</summary>
public sealed record VisualHardwareAvailability(
    bool Available,
    string Reason,
    GraphicsDeviceInfo? Device);

/// <summary>Decides whether missing hardware capability produces an explicit skip or mandatory failure.</summary>
public static class VisualHardwarePolicy
{
    public const string UnavailableCode = "VISUAL_HARDWARE_UNAVAILABLE";

    public static (string Status, bool ShouldFail, string Code, string Message) EvaluateAvailability(
        bool available,
        bool required,
        string reason)
    {
        if (available)
            return ("passed", false, string.Empty, string.Empty);

        return required
            ? ("error", true, UnavailableCode, $"Required Vulkan visual capture hardware is unavailable: {reason}")
            : ("skipped", false, UnavailableCode, $"Optional Vulkan visual capture skipped: {reason}");
    }
}

/// <summary>Stabilizes temporal renderer settings for repeatable visual captures.</summary>
public static class VisualDeterministicRenderer
{
    public static VisualTemporalStabilizationInfo Configure(
        IViewportRenderer renderer,
        GraphicsQualityLevel preset = GraphicsQualityLevel.High)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        var profile = new GraphicsQualityProfile();
        var settings = profile.GetPreset(preset) with { RenderScale = 1.0f };
        profile.Apply(renderer, settings);

        renderer.TemporalAntiAliasingEnabled = false;
        renderer.AutoExposure = AutoExposureSettings.Disabled;
        renderer.DynamicRenderScale = default;
        renderer.AsyncPipelineCompilationEnabled = false;
        renderer.MotionBlurSeconds = 0f;
        renderer.WindStrength = 0f;
        renderer.VSyncEnabled = false;
        renderer.RenderScale = 1.0f;
        renderer.Light = DirectionalLight.Default;
        renderer.Atmosphere = new ViewportAtmosphere(
            horizonColor: new Vector3(0.45f, 0.62f, 0.80f),
            zenithColor: new Vector3(0.14f, 0.34f, 0.68f),
            fogStart: 30f,
            fogEnd: 140f,
            skyAmbientColor: new Vector3(0.42f, 0.52f, 0.68f),
            groundAmbientColor: new Vector3(0.20f, 0.22f, 0.26f),
            sunGlowIntensity: 0f,
            exposure: 1.0f,
            toneMappingEnabled: true,
            cloudCoverage: 0f,
            bloomIntensity: 0f,
            ambientOcclusionStrength: 0f);

        return new VisualTemporalStabilizationInfo(
            TemporalAntiAliasingEnabled: renderer.TemporalAntiAliasingEnabled,
            AutoExposureEnabled: renderer.AutoExposure.Enabled,
            DynamicRenderScaleEnabled: renderer.DynamicRenderScale.Enabled,
            AsyncPipelineCompilationEnabled: renderer.AsyncPipelineCompilationEnabled,
            CloudCoverage: renderer.Atmosphere.Value.CloudCoverage,
            MotionBlurSeconds: renderer.MotionBlurSeconds);
    }
}
