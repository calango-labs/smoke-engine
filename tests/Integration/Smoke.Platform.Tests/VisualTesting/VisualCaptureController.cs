using Smoke.Graphics.Abstractions;
using System.Diagnostics;

namespace Smoke.Platform.Tests.VisualTesting;

/// <summary>Configuration for one opt-in frame capture executed via <see cref="IFrameCapture"/>.</summary>
public sealed record VisualCaptureRequest(
    string OutputPath,
    uint ExpectedWidth,
    uint ExpectedHeight,
    int WarmupFrames = 4,
    TimeSpan? Timeout = null,
    bool RestoreOnComplete = true,
    Func<string, VisualImageBuffer, Task>? SaveAsyncOverride = null)
{
    public TimeSpan EffectiveTimeout => Timeout ?? TimeSpan.FromSeconds(15);
}

/// <summary>Result produced when a capture finishes, fails, times out, or is cancelled.</summary>
public sealed record VisualCaptureOutcome(
    bool Succeeded,
    string Status,
    string? ErrorCode,
    string? ErrorMessage,
    VisualImageBuffer? Image,
    string? OutputPath,
    int? FrameIndex,
    int? SimulationStep,
    ulong? PresentedFrameIndex);

/// <summary>
/// Non-blocking state machine orchestrating opt-in frame readback over <see cref="IViewportRenderer"/>.
/// Waits for loading completion, warmup frames, explicit submission confirmation, and fence completion
/// without blocking the thread that needs to present the next frame.
/// </summary>
public sealed class VisualCaptureController : IDisposable
{
    public const string UnsupportedCode = "VISUAL_CAPTURE_UNSUPPORTED";
    public const string TimeoutCode = "VISUAL_CAPTURE_TIMEOUT";
    public const string CancelledCode = "VISUAL_CAPTURE_CANCELLED";
    public const string ResizedCode = "VISUAL_CAPTURE_RESIZED";
    public const string DisposedCode = "VISUAL_CAPTURE_DISPOSED";
    public const string StaleOutputCode = "VISUAL_STALE_OUTPUT_FILE";
    public const string OutputInvalidCode = "VISUAL_OUTPUT_INVALID";
    public const string WriteFailedCode = "VISUAL_WRITE_FAILED";

    private enum CaptureStage
    {
        Idle,
        WaitingForLoad,
        WarmingUp,
        WaitingForSubmission,
        WaitingForGpuCompletion,
        Saving,
        Completed,
        Failed
    }

    private CaptureStage _stage = CaptureStage.Idle;
    private VisualCaptureRequest? _request;
    private CancellationToken _cancellationToken;
    private IViewportRenderer? _restoreTarget;
    private bool _previousReadbackEnabled;
    private bool _needsRestore;
    private long _startedTicks;
    private ulong _lastSeenPresent;
    private int _warmupCompleted;
    private ulong _baselinePresent;
    private int? _capturedFrameIndex;
    private int? _capturedSimulationStep;
    private ulong _capturedPresentedFrame;
    private Task<VisualCaptureOutcome>? _saveTask;
    private VisualCaptureOutcome? _outcome;
    private bool _disposed;

    public bool IsActive => _stage is CaptureStage.WaitingForLoad or CaptureStage.WarmingUp
        or CaptureStage.WaitingForSubmission or CaptureStage.WaitingForGpuCompletion;

    public bool IsSaving => _stage == CaptureStage.Saving;

    public VisualCaptureOutcome? CurrentOutcome => _outcome;

    public bool BeginCapture(
        IViewportRenderer renderer,
        VisualCaptureRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OutputPath);
        if (request.ExpectedWidth == 0 || request.ExpectedHeight == 0)
            throw new ArgumentOutOfRangeException(nameof(request), "Expected capture dimensions must be positive.");
        if (request.WarmupFrames < 0)
            throw new ArgumentOutOfRangeException(nameof(request), "WarmupFrames cannot be negative.");
        if (request.EffectiveTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(request), "Capture timeout must be positive.");

        _request = request;
        _cancellationToken = cancellationToken;
        _startedTicks = Stopwatch.GetTimestamp();
        _warmupCompleted = 0;
        _lastSeenPresent = renderer.PresentedFrameCount;
        _baselinePresent = 0;
        _capturedFrameIndex = null;
        _capturedSimulationStep = null;
        _capturedPresentedFrame = 0;
        _saveTask = null;
        _outcome = null;

        if (cancellationToken.IsCancellationRequested)
        {
            Fail(renderer, "failed", CancelledCode, "Visual capture was cancelled before starting.");
            return false;
        }

        if (!renderer.FrameReadbackSupported)
        {
            Fail(renderer, "error", UnsupportedCode,
                "The active graphics backend does not support transferable RGBA8/BGRA8 frame readback.");
            return false;
        }

        _previousReadbackEnabled = renderer.FrameReadbackEnabled;
        _restoreTarget = renderer;
        _needsRestore = true;

        try
        {
            renderer.FrameReadbackEnabled = true;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            Fail(renderer, "error", UnsupportedCode, $"Failed to enable frame readback: {ex.Message}");
            return false;
        }

        if (!renderer.FrameReadbackEnabled)
        {
            Fail(renderer, "error", UnsupportedCode,
                "The active graphics backend ignored FrameReadbackEnabled = true.");
            return false;
        }

        _stage = CaptureStage.WaitingForLoad;
        return true;
    }

    /// <summary>
    /// Advances capture state after a presentation attempt without blocking the window/renderer thread.
    /// Returns <c>true</c> while the controller still needs more presented frames.
    /// </summary>
    public bool OnAfterPresent(
        IViewportRenderer renderer,
        uint drawableWidth,
        uint drawableHeight,
        int? frameIndex,
        int? simulationStep)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (_disposed || !IsActive || _request is null)
            return false;

        if (_cancellationToken.IsCancellationRequested)
        {
            Fail(renderer, "failed", CancelledCode, "Visual capture was cancelled while waiting for a frame.");
            return false;
        }

        if (Stopwatch.GetElapsedTime(_startedTicks) >= _request.EffectiveTimeout)
        {
            Fail(renderer, "error", TimeoutCode,
                $"Visual capture timed out after {_request.EffectiveTimeout.TotalMilliseconds:F0} ms in stage '{_stage}'.");
            return false;
        }

        if (drawableWidth != _request.ExpectedWidth || drawableHeight != _request.ExpectedHeight)
        {
            Fail(renderer, "error", ResizedCode,
                $"Viewport resized during capture: expected {_request.ExpectedWidth}x{_request.ExpectedHeight}, got {drawableWidth}x{drawableHeight}.");
            return false;
        }

        if (renderer.IsLoadingScene)
            return true;

        if (_stage == CaptureStage.WaitingForLoad)
        {
            _stage = CaptureStage.WarmingUp;
            _lastSeenPresent = renderer.PresentedFrameCount;
            if (_request.WarmupFrames > 0)
                return true;
        }

        if (_stage == CaptureStage.WarmingUp)
        {
            if (renderer.PresentedFrameCount > _lastSeenPresent)
            {
                _lastSeenPresent = renderer.PresentedFrameCount;
                _warmupCompleted++;
            }

            if (_warmupCompleted < _request.WarmupFrames)
                return true;

            _baselinePresent = renderer.PresentedFrameCount;
            try
            {
                renderer.RequestFrameReadback();
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
            {
                Fail(renderer, "error", UnsupportedCode, $"Failed to request frame readback: {ex.Message}");
                return false;
            }

            _stage = CaptureStage.WaitingForSubmission;
            return true;
        }

        if (_stage == CaptureStage.WaitingForSubmission)
        {
            var state = renderer.GetFrameReadbackState();
            if (!state.IsSupported || !state.IsEnabled)
            {
                Fail(renderer, "error", UnsupportedCode,
                    "Frame readback support or enablement was lost while awaiting submission.");
                return false;
            }

            if (state.HasSubmittedCapture && state.CapturedPresentedFrame > _baselinePresent)
            {
                _capturedFrameIndex = frameIndex;
                _capturedSimulationStep = simulationStep;
                _capturedPresentedFrame = state.CapturedPresentedFrame;
                _stage = CaptureStage.WaitingForGpuCompletion;
            }
            else
            {
                return true;
            }
        }

        if (_stage == CaptureStage.WaitingForGpuCompletion)
        {
            var state = renderer.GetFrameReadbackState();
            if (!state.HasSubmittedCapture)
            {
                Fail(renderer, "error", ResizedCode,
                    "Submitted capture was discarded before GPU completion (swapchain resized or released).");
                return false;
            }

            if (state.CapturedWidth != _request.ExpectedWidth || state.CapturedHeight != _request.ExpectedHeight)
            {
                Fail(renderer, "error", ResizedCode,
                    $"Captured frame dimensions mismatch: expected {_request.ExpectedWidth}x{_request.ExpectedHeight}, got {state.CapturedWidth}x{state.CapturedHeight}.");
                return false;
            }

            if (!state.IsCaptureReady)
                return true;

            if (!renderer.TryReadCapturedFrame(out var rawImage, TimeSpan.Zero))
                return true;

            if (rawImage.Width != (int)_request.ExpectedWidth || rawImage.Height != (int)_request.ExpectedHeight)
            {
                Fail(renderer, "error", ResizedCode,
                    $"Readback image dimensions mismatch: expected {_request.ExpectedWidth}x{_request.ExpectedHeight}, got {rawImage.Width}x{rawImage.Height}.");
                return false;
            }

            VisualImageBuffer buffer;
            try
            {
                buffer = VisualImageBuffer.FromRgbaTextureImage(in rawImage, VisualImageOrientation.TopDown);
            }
            catch (Exception ex) when (ex is ArgumentException or OverflowException)
            {
                Fail(renderer, "error", OutputInvalidCode, $"Readback buffer was invalid: {ex.Message}");
                return false;
            }

            if (_request.RestoreOnComplete)
                Restore(renderer);

            var request = _request;
            var frameIdx = _capturedFrameIndex;
            var simStep = _capturedSimulationStep;
            var presentedFrame = _capturedPresentedFrame;
            var ct = _cancellationToken;
            _stage = CaptureStage.Saving;
            _saveTask = Task.Run(() => SaveAndVerifyAsync(buffer, request, frameIdx, simStep, presentedFrame, ct), CancellationToken.None);
            return false;
        }

        return false;
    }

    /// <summary>Awaits background PNG persistence and verification, returning the final capture outcome.</summary>
    public async Task<VisualCaptureOutcome> WaitForCompletionAsync()
    {
        if (_saveTask is not null)
        {
            var result = await _saveTask.ConfigureAwait(false);
            _outcome = result;
            _stage = result.Succeeded ? CaptureStage.Completed : CaptureStage.Failed;
            _saveTask = null;
            return result;
        }

        if (_outcome is not null)
            return _outcome;

        return new VisualCaptureOutcome(
            Succeeded: false,
            Status: "error",
            ErrorCode: DisposedCode,
            ErrorMessage: "Capture ended before producing an outcome.",
            Image: null,
            OutputPath: _request?.OutputPath,
            FrameIndex: _capturedFrameIndex,
            SimulationStep: _capturedSimulationStep,
            PresentedFrameIndex: _capturedPresentedFrame == 0 ? null : _capturedPresentedFrame);
    }

    public void Restore(IViewportRenderer? renderer = null)
    {
        var target = renderer ?? _restoreTarget;
        if (!_needsRestore || target is null)
            return;

        _needsRestore = false;
        _restoreTarget = null;
        try
        {
            target.FrameReadbackEnabled = _previousReadbackEnabled;
        }
        catch (ObjectDisposedException)
        {
        }
        catch (NotSupportedException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (IsActive)
        {
            _outcome = new VisualCaptureOutcome(
                Succeeded: false,
                Status: "error",
                ErrorCode: DisposedCode,
                ErrorMessage: "Visual capture controller was disposed before capture completed.",
                Image: null,
                OutputPath: _request?.OutputPath,
                FrameIndex: _capturedFrameIndex,
                SimulationStep: _capturedSimulationStep,
                PresentedFrameIndex: _capturedPresentedFrame == 0 ? null : _capturedPresentedFrame);
            _stage = CaptureStage.Failed;
        }

        Restore();
    }

    private void Fail(IViewportRenderer renderer, string status, string code, string message)
    {
        _outcome = new VisualCaptureOutcome(
            Succeeded: false,
            Status: status,
            ErrorCode: code,
            ErrorMessage: message,
            Image: null,
            OutputPath: _request?.OutputPath,
            FrameIndex: _capturedFrameIndex,
            SimulationStep: _capturedSimulationStep,
            PresentedFrameIndex: _capturedPresentedFrame == 0 ? null : _capturedPresentedFrame);
        _stage = CaptureStage.Failed;
        Restore(renderer);
    }

    private static async Task<VisualCaptureOutcome> SaveAndVerifyAsync(
        VisualImageBuffer image,
        VisualCaptureRequest request,
        int? frameIndex,
        int? simulationStep,
        ulong presentedFrame,
        CancellationToken cancellationToken)
    {
        var fullOutputPath = Path.GetFullPath(request.OutputPath);
        var hadPreExistingFile = File.Exists(fullOutputPath);
        var tempPath = $"{fullOutputPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = Path.GetDirectoryName(fullOutputPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            if (request.SaveAsyncOverride is not null)
                await request.SaveAsyncOverride(tempPath, image).ConfigureAwait(false);
            else
                VisualPngCodec.SaveToFileAtomic(tempPath, image);

            cancellationToken.ThrowIfCancellationRequested();

            if (!File.Exists(tempPath))
            {
                return hadPreExistingFile
                    ? new VisualCaptureOutcome(
                        false, "error", StaleOutputCode,
                        $"No fresh PNG was written; refusing to trust pre-existing file '{fullOutputPath}'.",
                        null, fullOutputPath, frameIndex, simulationStep, presentedFrame)
                    : new VisualCaptureOutcome(
                        false, "error", WriteFailedCode,
                        $"Capture save operation completed without creating '{fullOutputPath}'.",
                        null, fullOutputPath, frameIndex, simulationStep, presentedFrame);
            }

            VisualImageBuffer verified;
            try
            {
                verified = VisualPngCodec.LoadFromFile(tempPath, image.ColorSpace);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or OverflowException or ArgumentException)
            {
                return new VisualCaptureOutcome(
                    false, "error", OutputInvalidCode,
                    $"Freshly captured PNG failed integrity decoding: {ex.Message}",
                    null, fullOutputPath, frameIndex, simulationStep, presentedFrame);
            }

            if (verified.Width != (int)request.ExpectedWidth || verified.Height != (int)request.ExpectedHeight)
            {
                return new VisualCaptureOutcome(
                    false, "error", OutputInvalidCode,
                    $"Freshly captured PNG dimensions {verified.Width}x{verified.Height} do not match expected {request.ExpectedWidth}x{request.ExpectedHeight}.",
                    null, fullOutputPath, frameIndex, simulationStep, presentedFrame);
            }

            File.Move(tempPath, fullOutputPath, overwrite: true);
            return new VisualCaptureOutcome(
                true, "passed", null, null, verified, fullOutputPath, frameIndex, simulationStep, presentedFrame);
        }
        catch (OperationCanceledException)
        {
            return new VisualCaptureOutcome(
                false, "failed", CancelledCode,
                "Visual capture was cancelled while writing PNG output.",
                null, fullOutputPath, frameIndex, simulationStep, presentedFrame);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new VisualCaptureOutcome(
                false, "error", WriteFailedCode,
                $"Failed to persist captured PNG to '{fullOutputPath}': {ex.Message}",
                null, fullOutputPath, frameIndex, simulationStep, presentedFrame);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
