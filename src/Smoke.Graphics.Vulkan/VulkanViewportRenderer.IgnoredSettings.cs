using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    private IgnoredRenderSettings _reportedIgnoredSettings;

    partial void CheckCloudsIgnored(ref bool ignored);

    /// <inheritdoc/>
    public IgnoredRenderSettings IgnoredSettings
    {
        get
        {
            var ignored = IgnoredRenderSettings.None;
            var postProcessing = PostProcessingEnabled && Atmosphere is not null;
            // The sample count is known once the swapchain exists.
            if (_swapchain.Handle != 0 && !_swapchainNeedsRecreation && ActiveMsaaSampleCount != MsaaSampleCount)
                ignored |= IgnoredRenderSettings.MsaaSampleCount;
            if (_motionBlur.IsActive && !(MotionBlurRequested && TemporalAARequested && postProcessing))
                ignored |= IgnoredRenderSettings.MotionBlur;
            if (_depthOfField.Enabled && !postProcessing)
                ignored |= IgnoredRenderSettings.DepthOfField;
            if (_autoExposure.Enabled && !(postProcessing && Atmosphere is { ToneMappingEnabled: true }))
                ignored |= IgnoredRenderSettings.AutoExposure;
            var cloudsIgnored = false;
            CheckCloudsIgnored(ref cloudsIgnored);
            if (cloudsIgnored)
                ignored |= IgnoredRenderSettings.VolumetricClouds;
            return ignored;
        }
    }

    /// <summary>Tells a developer running with validation about each setting once, when it starts being ignored.</summary>
    private void ReportIgnoredSettings()
    {
        var ignored = IgnoredSettings;
        var added = ignored & ~_reportedIgnoredSettings;
        _reportedIgnoredSettings = ignored;
        if (added != IgnoredRenderSettings.None)
            ValidationMessage?.Invoke($"Smoke WARNING: these render settings are on but have no effect: {added}. See IgnoredRenderSettings for what each one needs.");
    }
}
