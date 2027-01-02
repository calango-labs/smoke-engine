using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Mathematics;
using Smoke.Platform;
using Smoke.Runtime;

namespace Smoke.Testing;

/// <summary>One frame to capture with <see cref="GameCapture"/>. The actions run once, before the warm-up frames of the stage.</summary>
public sealed record GameCaptureStage<TGame>(
    string Checkpoint,
    string View,
    Camera3D Camera,
    string OutputPath,
    Action<TGame>? BeforeStage = null,
    Action<TGame, DebugDrawList>? PopulateOverlay = null,
    Action<TGame, IViewportRenderer>? ConfigureStageRenderer = null)
    where TGame : Game;

/// <summary>What <see cref="GameCapture"/> captured, with one outcome per stage that ran.</summary>
public sealed record GameCaptureResult(
    bool ReadbackSupported,
    bool ReadbackRestored,
    GraphicsDeviceInfo? Device,
    string? SurfaceFormat,
    VisualTemporalStabilizationInfo? TemporalStabilization,
    IReadOnlyList<VisualCaptureOutcome> Captures)
{
    /// <summary>Describes the captures in a visual report.</summary>
    public VisualCaptureMetadata BuildMetadata(int width, int height, GraphicsQualityLevel preset = GraphicsQualityLevel.High, int seed = 0, int warmupFrames = 4) =>
        new(
            Backend: "vulkan",
            DeviceName: Device?.Name ?? "unknown",
            ApiVersion: Device?.ApiVersion,
            IsDiscrete: Device?.IsDiscrete,
            VendorId: Device?.VendorId,
            DeviceId: Device?.DeviceId,
            DriverVersion: Device?.DriverVersion,
            SurfaceFormat: SurfaceFormat,
            ColorSpace: SurfaceFormat?.Contains("Unorm", StringComparison.OrdinalIgnoreCase) == true
                ? TextureColorSpace.Linear
                : TextureColorSpace.Srgb,
            Orientation: VisualImageOrientation.TopDown,
            PixelFormat: TexturePixelFormat.Rgba8,
            Width: width,
            Height: height,
            Preset: preset.ToString(),
            Seed: seed,
            WarmupFrames: warmupFrames,
            TemporalStabilization: TemporalStabilization);
}

/// <summary>
/// Saves rendered frames of a game that a <see cref="GameTestSession{TGame}"/> drives, without a visible window.
/// A test project that does not use it never loads the graphics backend.
/// </summary>
public static class GameCapture
{
    /// <summary>Renders the scene of the session once per stage and saves a PNG for each. The game does not advance, and its own <c>Draw</c> does not run.</summary>
    /// <remarks>
    /// Opens a hidden window, so it needs a desktop and a GPU with Vulkan. A device that cannot read frames back yields
    /// <see cref="GameCaptureResult.ReadbackSupported"/> false and one failed capture. Validation messages reach only
    /// <paramref name="validationMessageHandler"/>. Without it, <paramref name="vulkanValidation"/> enables the layer but nothing
    /// observes its messages. A layer that was requested and is unavailable is reported the same way.
    /// </remarks>
    /// <param name="session">The game to look at, in its current state.</param>
    /// <param name="sceneSelector">Finds the scene to draw.</param>
    /// <param name="stages">The frames to capture, in order.</param>
    /// <param name="width">Width of every image in pixels.</param>
    /// <param name="height">Height of every image in pixels.</param>
    /// <param name="preset">Quality passed to <paramref name="configureRenderer"/>.</param>
    /// <param name="warmupFrames">Frames drawn before each capture, after loading.</param>
    /// <param name="perStageTimeout">Time allowed for each stage. Defaults to 15 seconds.</param>
    /// <param name="configureRenderer">Sets up light and effects. Defaults to <see cref="VisualDeterministicRenderer.Configure"/>.</param>
    /// <param name="drawAdditional">Draws what the scene does not contain, such as the HUD.</param>
    /// <param name="vulkanValidation">Enables the Vulkan validation layer.</param>
    /// <param name="validationMessageHandler">Receives validation messages.</param>
    /// <param name="cancellationToken">Ends the capture.</param>
    public static async Task<GameCaptureResult> CaptureAsync<TGame>(
        GameTestSession<TGame> session,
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
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sceneSelector);
        ArgumentNullException.ThrowIfNull(stages);
        if (stages.Count == 0)
            throw new ArgumentException("At least one capture stage is required.", nameof(stages));

        var app = new CaptureSessionApplication<TGame>(
            session.Game,
            sceneSelector(session.Game),
            checked((int)session.FrameIndex),
            checked((int)session.SimulationStep),
            stages,
            width,
            height,
            preset,
            warmupFrames,
            perStageTimeout ?? TimeSpan.FromSeconds(15),
            configureRenderer ?? VisualDeterministicRenderer.Configure,
            drawAdditional,
            cancellationToken);

        try
        {
            await SmokeRuntime.RunAsync(
                "Smoke Visual Capture",
                checked((int)width),
                checked((int)height),
                app,
                validationMessageHandler,
                options: new RuntimeOptions
                {
                    ShowWindow = false,
                    Resizable = false,
                    VulkanValidation = vulkanValidation,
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

    private sealed class CaptureSessionApplication<TGame>(
        TGame game,
        GameScene world,
        int frameIndex,
        int simulationStep,
        IReadOnlyList<GameCaptureStage<TGame>> stages,
        uint width,
        uint height,
        GraphicsQualityLevel preset,
        int warmupFrames,
        TimeSpan perStageTimeout,
        Func<IViewportRenderer, GraphicsQualityLevel, VisualTemporalStabilizationInfo> configureRenderer,
        Action<TGame, IViewportRenderer>? drawAdditional,
        CancellationToken cancellationToken) : IRuntimeApplication<IViewportRenderer>
        where TGame : Game
    {
        private readonly VisualCaptureOutcome?[] _outcomes = new VisualCaptureOutcome?[stages.Count];
        private readonly List<VisualCaptureController> _controllers = [];
        private readonly List<Task> _pendingSaves = [];
        private DebugDrawList? _debugDrawList;
        private int _stageIndex;
        private bool _readbackSupported;
        private bool _previousReadbackEnabled;
        private bool _readbackRestored = true;
        private GraphicsDeviceInfo? _device;
        private string? _surfaceFormat;
        private VisualTemporalStabilizationInfo? _temporalStabilization;
        private VisualCaptureController? _activeController;

        public void Prepare(Action<float> reportProgress) => reportProgress(1f);

        public void Initialize(IViewportRenderer renderer)
        {
            _device = renderer.GetSelectedDevice();
            if (renderer is VulkanViewportRenderer vulkan)
                _surfaceFormat = vulkan.SurfaceFormat.ToString();

            _readbackSupported = renderer.FrameReadbackSupported;
            _previousReadbackEnabled = renderer.FrameReadbackEnabled;
            _temporalStabilization = configureRenderer(renderer, preset);
            world.Initialize(renderer);

            if (!_readbackSupported)
            {
                _outcomes[0] = new VisualCaptureOutcome(
                    false, "error", VisualCaptureController.UnsupportedCode,
                    "Vulkan surface does not support transferable RGBA8/BGRA8 readback.",
                    null, stages[0].OutputPath, frameIndex, simulationStep, null);
                return;
            }

            StartStage(renderer, 0);
        }

        public bool ProcessInput(IViewportRenderer renderer, in InputEvent input) => true;

        public void Update(IViewportRenderer renderer, bool drawable)
        {
            if (!drawable)
                return;

            world.Draw(renderer);
            drawAdditional?.Invoke(game, renderer);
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
                frameIndex,
                simulationStep);
            if (needsMoreFrames)
                return true;

            if (_activeController.IsSaving)
            {
                _pendingSaves.Add(CollectOutcomeAsync(_stageIndex, _activeController));
            }
            else if (_activeController.CurrentOutcome is { } immediateFailure)
            {
                _outcomes[_stageIndex] = immediateFailure;
            }

            // Always clear transient stage overlays/diagnostics before advancing so nothing leaks to subsequent frames.
            ClearStageOverlays(renderer);

            _stageIndex++;
            if (_stageIndex >= stages.Count)
                return false;

            return StartStage(renderer, _stageIndex);
        }

        public void OnShutdown(IViewportRenderer renderer)
        {
            ClearStageOverlays(renderer);
            foreach (var controller in _controllers)
                controller.Restore(renderer);

            renderer.FrameReadbackEnabled = _previousReadbackEnabled;
            _readbackRestored = renderer.FrameReadbackEnabled == _previousReadbackEnabled;
            if (renderer is VulkanViewportRenderer vulkan && vulkan.SurfaceFormat != Silk.NET.Vulkan.Format.Undefined)
                _surfaceFormat = vulkan.SurfaceFormat.ToString();
        }

        private void ClearStageOverlays(IViewportRenderer renderer)
        {
            if (_debugDrawList is not null)
            {
                _debugDrawList.Clear();
                renderer.SetDebugDrawList(null);
            }
        }

        private bool StartStage(IViewportRenderer renderer, int index)
        {
            var stage = stages[index];
            stage.BeforeStage?.Invoke(game);
            stage.ConfigureStageRenderer?.Invoke(game, renderer);

            if (stage.PopulateOverlay is not null)
            {
                _debugDrawList ??= new DebugDrawList();
                _debugDrawList.Clear();
                stage.PopulateOverlay(game, _debugDrawList);
                renderer.SetDebugDrawList(_debugDrawList);
            }
            else
            {
                ClearStageOverlays(renderer);
            }

            world.Draw(renderer);
            drawAdditional?.Invoke(game, renderer);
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
            }
        }

        public GameCaptureResult BuildResult()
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
