using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Platform.Windows;
using Smoke.Runtime;
using Smoke.Testing;

namespace Smoke.Platform.Tests.VisualTesting;

/// <summary>Probes Vulkan 1.3+ readback capability without altering shipping runtime paths.</summary>
public static class VisualVulkanProbe
{
    public static VisualHardwareAvailability Probe()
    {
        if (!OperatingSystem.IsWindows())
            return new VisualHardwareAvailability(false, $"Current OS '{Environment.OSVersion.Platform}' has no headless Win32 Vulkan readback probe configured.", null);

        try
        {
            using var window = new WindowsApplicationWindow("Smoke Visual Probe", 64, 64, resizable: false);
            using var renderer = new VulkanViewportRenderer(
                VulkanSurfaceTarget.Win32(window.Handle, window.ModuleHandle),
                validation: false,
                pipelineCacheDirectory: "off");
            var device = renderer.GetSelectedDevice();
            var supported = renderer.FrameReadbackSupported;
            return supported
                ? new VisualHardwareAvailability(true, "Vulkan transferable RGBA8/BGRA8 swapchain readback available.", device)
                : new VisualHardwareAvailability(false, $"Vulkan device '{device.Name}' surface does not support transferable RGBA8/BGRA8 readback.", device);
        }
        catch (Exception ex)
        {
            return new VisualHardwareAvailability(false, ex.Message, null);
        }
    }
}

/// <summary>Creates a session for one capture and disposes it afterwards.</summary>
internal static class VisualCaptureHost
{
    public static async Task<GameCaptureResult> CaptureAsync<TGame>(
        Func<CancellationToken, ValueTask<GameTestSession<TGame>>> sessionFactory,
        Func<TGame, GameScene> sceneSelector,
        IReadOnlyList<GameCaptureStage<TGame>> stages,
        uint width = 640,
        uint height = 360,
        GraphicsQualityLevel preset = GraphicsQualityLevel.High,
        int warmupFrames = 4,
        TimeSpan? perStageTimeout = null,
        Func<IViewportRenderer, GraphicsQualityLevel, VisualTemporalStabilizationInfo>? configureRenderer = null,
        Action<TGame, IViewportRenderer>? drawAdditional = null,
        bool vulkanValidation = false,
        Action<string>? validationMessageHandler = null,
        CancellationToken cancellationToken = default)
        where TGame : Game
    {
        await using var session = await sessionFactory(cancellationToken).ConfigureAwait(false);
        return await GameCapture.CaptureAsync(session, sceneSelector, stages, width, height, preset, warmupFrames, perStageTimeout,
            configureRenderer, drawAdditional, vulkanValidation, validationMessageHandler, cancellationToken).ConfigureAwait(false);
    }
}
