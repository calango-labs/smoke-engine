using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Platform;
using Smoke.Platform.Windows;
using Smoke.Runtime;

namespace Smoke.Platform.Tests.VisualTesting;

/// <summary>One scheduled capture step inside a single Vulkan capture session.</summary>
public sealed record VisualCaptureStage(
    string Checkpoint,
    string View,
    Camera3D Camera,
    string OutputPath,
    Action<VisualBeaconFlightScene>? BeforeStage = null);

/// <summary>Result of running a real Vulkan capture session.</summary>
public sealed record VisualVulkanSessionResult(
    bool ReadbackSupported,
    bool ReadbackRestored,
    GraphicsDeviceInfo? Device,
    string? SurfaceFormat,
    VisualTemporalStabilizationInfo? TemporalStabilization,
    IReadOnlyList<VisualCaptureOutcome> Captures);

/// <summary>Probe result reporting whether real Vulkan swapchain readback is available on this machine.</summary>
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

/// <summary>Runs opt-in real Vulkan captures over <see cref="SmokeRuntime.RunAsync"/>.</summary>
public static class VisualVulkanCaptureSession
{
    public static async Task<VisualVulkanSessionResult> CaptureBeaconFlightAsync(
        IReadOnlyList<VisualCaptureStage> stages,
        uint width = VisualBeaconFlightScene.DefaultWidth,
        uint height = VisualBeaconFlightScene.DefaultHeight,
        GraphicsQualityLevel preset = GraphicsQualityLevel.High,
        int warmupFrames = VisualBeaconFlightScene.DefaultWarmupFrames,
        TimeSpan? perStageTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stages);
        if (stages.Count == 0)
            throw new ArgumentException("At least one capture stage is required.", nameof(stages));

        var app = new CaptureSessionApplication(stages, width, height, preset, warmupFrames, perStageTimeout ?? TimeSpan.FromSeconds(15), cancellationToken);
        try
        {
            await SmokeRuntime.RunAsync(
                "Smoke Visual Test",
                checked((int)width),
                checked((int)height),
                app,
                options: new RuntimeOptions
                {
                    ShowWindow = false,
                    Resizable = false,
                    VulkanValidation = false,
                    PipelineCacheDirectory = "off"
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await app.FinishPendingAsync().ConfigureAwait(false);
        }

        return app.BuildResult();
    }

    private sealed class CaptureSessionApplication(
        IReadOnlyList<VisualCaptureStage> stages,
        uint width,
        uint height,
        GraphicsQualityLevel preset,
        int warmupFrames,
        TimeSpan perStageTimeout,
        CancellationToken cancellationToken) : IRuntimeApplication<IViewportRenderer>
    {
        private readonly VisualCaptureOutcome?[] _outcomes = new VisualCaptureOutcome?[stages.Count];
        private readonly List<VisualCaptureController> _controllers = [];
        private readonly List<Task> _pendingSaves = [];
        private GameHost? _host;
        private VisualBeaconFlightScene? _scene;
        private int _frameIndex;
        private int _simulationStep;
        private int _stageIndex;
        private bool _readbackSupported;
        private bool _previousReadbackEnabled;
        private bool _readbackRestored = true;
        private GraphicsDeviceInfo? _device;
        private string? _surfaceFormat;
        private VisualTemporalStabilizationInfo? _temporalStabilization;
        private VisualCaptureController? _activeController;

        public void Prepare(Action<float> reportProgress)
        {
            var (host, scene, frameIndex, simulationStep) = VisualBeaconFlightScene.CreateAtApproachCheckpoint();
            _host = host;
            _scene = scene;
            _frameIndex = frameIndex;
            _simulationStep = simulationStep;
            reportProgress(1f);
        }

        public void Initialize(IViewportRenderer renderer)
        {
            _device = renderer.GetSelectedDevice();
            if (renderer is VulkanViewportRenderer vulkan)
                _surfaceFormat = vulkan.SurfaceFormat.ToString();

            _readbackSupported = renderer.FrameReadbackSupported;
            _previousReadbackEnabled = renderer.FrameReadbackEnabled;
            _temporalStabilization = VisualBeaconFlightScene.ConfigureDeterministicRenderer(renderer, preset);
            _scene!.Scene.Initialize(renderer);

            if (!_readbackSupported)
            {
                _outcomes[0] = new VisualCaptureOutcome(
                    false, "error", VisualCaptureController.UnsupportedCode,
                    "Vulkan surface does not support transferable RGBA8/BGRA8 readback.",
                    null, stages[0].OutputPath, _frameIndex, _simulationStep, null);
                return;
            }

            StartStage(renderer, 0);
        }

        public bool ProcessInput(IViewportRenderer renderer, in InputEvent input) => true;

        public void Update(IViewportRenderer renderer, bool drawable)
        {
            if (!drawable || _scene is null)
                return;

            _scene.Scene.Draw(renderer);
            if (_stageIndex < stages.Count)
                renderer.SetCamera(stages[_stageIndex].Camera);
        }

        public bool OnPresented(IApplicationWindow window, IViewportRenderer renderer, RuntimeFrameTiming timing)
        {
            if (renderer is VulkanViewportRenderer vulkan && vulkan.SurfaceFormat != Silk.NET.Vulkan.Format.Undefined)
                _surfaceFormat = vulkan.SurfaceFormat.ToString();

            if (!_readbackSupported || _activeController is null)
                return false;

            var needsMoreFrames = _activeController.OnAfterPresent(
                renderer,
                renderer.Width,
                renderer.Height,
                _frameIndex,
                _simulationStep);
            if (needsMoreFrames)
                return true;

            if (_activeController.IsSaving)
            {
                _pendingSaves.Add(CollectOutcomeAsync(_stageIndex, _activeController));
            }
            else if (_activeController.CurrentOutcome is { } immediateFailure)
            {
                _outcomes[_stageIndex] = immediateFailure;
                return false;
            }

            _stageIndex++;
            if (_stageIndex >= stages.Count)
                return false;

            return StartStage(renderer, _stageIndex);
        }

        public void OnShutdown(IViewportRenderer renderer)
        {
            foreach (var controller in _controllers)
                controller.Restore(renderer);

            renderer.FrameReadbackEnabled = _previousReadbackEnabled;
            _readbackRestored = renderer.FrameReadbackEnabled == _previousReadbackEnabled;
            if (renderer is VulkanViewportRenderer vulkan && vulkan.SurfaceFormat != Silk.NET.Vulkan.Format.Undefined)
                _surfaceFormat = vulkan.SurfaceFormat.ToString();
        }

        private bool StartStage(IViewportRenderer renderer, int index)
        {
            var stage = stages[index];
            stage.BeforeStage?.Invoke(_scene!);
            _scene!.Scene.Draw(renderer);
            renderer.SetCamera(stage.Camera);

            var controller = new VisualCaptureController();
            _controllers.Add(controller);
            _activeController = controller;
            var started = controller.BeginCapture(
                renderer,
                new VisualCaptureRequest(
                    stage.OutputPath,
                    width,
                    height,
                    warmupFrames,
                    perStageTimeout,
                    RestoreOnComplete: false),
                cancellationToken);
            if (!started)
            {
                _outcomes[index] = controller.CurrentOutcome!;
                return false;
            }

            return true;
        }

        private async Task CollectOutcomeAsync(int stageIndex, VisualCaptureController controller)
        {
            var outcome = await controller.WaitForCompletionAsync().ConfigureAwait(false);
            _outcomes[stageIndex] = outcome;
        }

        public async Task FinishPendingAsync()
        {
            try
            {
                await Task.WhenAll(_pendingSaves).ConfigureAwait(false);
            }
            finally
            {
                foreach (var controller in _controllers)
                    controller.Dispose();
                _host?.Dispose();
                _host = null;
            }
        }

        public VisualVulkanSessionResult BuildResult()
        {
            List<VisualCaptureOutcome> ordered = new(_outcomes.Length);
            foreach (var outcome in _outcomes)
            {
                if (outcome is not null)
                    ordered.Add(outcome);
            }
            return new(_readbackSupported, _readbackRestored, _device, _surfaceFormat, _temporalStabilization, ordered);
        }
    }
}
