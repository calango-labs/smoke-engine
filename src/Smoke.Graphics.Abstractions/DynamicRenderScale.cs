using Smoke.Extensions;

namespace Smoke.Graphics.Abstractions;

/// <summary>Spatial upscaling and sharpening mode applied by the post-process composite pass.</summary>
public enum ViewportUpscalerMode
{
    /// <summary>Hardware bilinear upsampling paired with a 4-tap neighborhood unsharp mask when scaled down.</summary>
    Bilinear = 0,

    /// <summary>AMD FidelityFX Contrast Adaptive Sharpening (5-tap adaptive sharpening in HDR luma-compressed space).</summary>
    ContrastAdaptiveSharpening = 1,

    /// <summary>AMD FidelityFX Super Resolution 1: 12-tap EASU edge-directed Lanczos2 upsampling followed by RCAS sharpening.</summary>
    Fsr1 = 2
}

/// <summary>
/// Closed-loop GPU-time-driven dynamic render scale policy for <see cref="IRenderSettings.DynamicRenderScale"/>.
/// </summary>
public readonly record struct DynamicRenderScaleSettings
{
    public bool Enabled { get; init; }
    public double TargetGpuFrameMilliseconds { get; init; } = 13.5;
    public float MinScale { get; init; } = 0.5f;
    public float MaxScale { get; init; } = 1.0f;
    public float StepDown { get; init; } = 0.05f;
    public float StepUp { get; init; } = 0.025f;
    public double HighWatermarkRatio { get; init; } = 1.05;
    public double LowWatermarkRatio { get; init; } = 0.85;
    public int CooldownFrames { get; init; } = 15;
    public float SmoothingAlpha { get; init; } = 0.2f;

    public DynamicRenderScaleSettings()
    {
    }

    public static DynamicRenderScaleSettings Disabled => new() { Enabled = false };
    public static DynamicRenderScaleSettings Default60Fps => new() { Enabled = true, TargetGpuFrameMilliseconds = 13.5 };
    public static DynamicRenderScaleSettings Default120Fps => new() { Enabled = true, TargetGpuFrameMilliseconds = 6.5 };

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(TargetGpuFrameMilliseconds);
        ArgumentOutOfRangeException.ThrowIfNotInRange(MinScale, 0.5f, 1.0f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(MaxScale, MinScale, 1.0f);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(StepDown);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(StepUp);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(LowWatermarkRatio);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(HighWatermarkRatio);
        if (LowWatermarkRatio >= HighWatermarkRatio)
            throw new ArgumentOutOfRangeException(nameof(LowWatermarkRatio), "LowWatermarkRatio must be strictly less than HighWatermarkRatio.");
        ArgumentOutOfRangeException.ThrowIfNegative(CooldownFrames);
        ArgumentOutOfRangeException.ThrowIfNotInRange(SmoothingAlpha, 1e-4f, 1.0f);
    }
}

/// <summary>Runtime diagnostics for closed-loop dynamic render scaling.</summary>
public readonly record struct DynamicRenderScaleStats(
    bool Enabled,
    float ActiveScale,
    double SmoothedGpuMilliseconds,
    int ScaleDownCount,
    int ScaleUpCount);

/// <summary>
/// Allocation-free closed-loop controller adjusting render scale from completed <see cref="ViewportGpuFrameTiming"/> samples
/// using exponential moving average smoothing, hysteresis watermarks, and frame cooldowns.
/// </summary>
public sealed class DynamicRenderScaleController
{
    private const float ScaleEpsilon = 1e-4f;

    private bool _hasSample;
    private int _cooldownRemaining;
    private ulong _lastPresent;

    public DynamicRenderScaleSettings Settings { get; private set; } = DynamicRenderScaleSettings.Disabled;
    public float CurrentScale { get; private set; } = 1.0f;
    public double SmoothedGpuMilliseconds { get; private set; }
    public int ScaleDownCount { get; private set; }
    public int ScaleUpCount { get; private set; }

    public DynamicRenderScaleStats Snapshot => new(
        Settings.Enabled,
        CurrentScale,
        SmoothedGpuMilliseconds,
        ScaleDownCount,
        ScaleUpCount);

    public void Configure(DynamicRenderScaleSettings settings, float initialScale)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(initialScale);
        if (settings.Enabled)
        {
            settings.Validate();
            Settings = settings;
            CurrentScale = Math.Clamp(initialScale, settings.MinScale, settings.MaxScale);
        }
        else
        {
            Settings = settings;
            CurrentScale = Math.Clamp(initialScale, 0.5f, 1.0f);
        }

        _hasSample = false;
        _cooldownRemaining = 0;
        _lastPresent = 0;
        SmoothedGpuMilliseconds = 0;
        ScaleDownCount = 0;
        ScaleUpCount = 0;
    }

    public void Reset(float scale)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(scale);
        CurrentScale = Settings.Enabled
            ? Math.Clamp(scale, Settings.MinScale, Settings.MaxScale)
            : Math.Clamp(scale, 0.5f, 1.0f);
        _hasSample = false;
        _cooldownRemaining = 0;
        _lastPresent = 0;
        SmoothedGpuMilliseconds = 0;
        ScaleDownCount = 0;
        ScaleUpCount = 0;
    }

    public bool Update(ViewportGpuFrameTiming? timing, out float newScale)
    {
        if (!Settings.Enabled || timing is not { } sample)
        {
            newScale = CurrentScale;
            return false;
        }

        if (sample.Present == 0 || sample.Present <= _lastPresent)
        {
            newScale = CurrentScale;
            return false;
        }

        if (!double.IsFinite(sample.Milliseconds) || sample.Milliseconds <= 0.0)
        {
            newScale = CurrentScale;
            return false;
        }

        _lastPresent = sample.Present;
        SmoothedGpuMilliseconds = _hasSample
            ? SmoothedGpuMilliseconds + Settings.SmoothingAlpha * (sample.Milliseconds - SmoothedGpuMilliseconds)
            : sample.Milliseconds;
        _hasSample = true;

        if (_cooldownRemaining > 0)
        {
            _cooldownRemaining--;
            newScale = CurrentScale;
            return false;
        }

        var highBudget = Settings.TargetGpuFrameMilliseconds * Settings.HighWatermarkRatio;
        var lowBudget = Settings.TargetGpuFrameMilliseconds * Settings.LowWatermarkRatio;

        if (SmoothedGpuMilliseconds > highBudget && CurrentScale > Settings.MinScale + ScaleEpsilon)
        {
            var next = Math.Max(Settings.MinScale, CurrentScale - Settings.StepDown);
            if (MathF.Abs(next - CurrentScale) > ScaleEpsilon)
            {
                CurrentScale = next;
                ScaleDownCount++;
                _cooldownRemaining = Settings.CooldownFrames;
                newScale = next;
                return true;
            }
        }
        else if (SmoothedGpuMilliseconds < lowBudget && CurrentScale < Settings.MaxScale - ScaleEpsilon)
        {
            var next = Math.Min(Settings.MaxScale, CurrentScale + Settings.StepUp);
            if (MathF.Abs(next - CurrentScale) > ScaleEpsilon)
            {
                CurrentScale = next;
                ScaleUpCount++;
                _cooldownRemaining = Settings.CooldownFrames;
                newScale = next;
                return true;
            }
        }

        newScale = CurrentScale;
        return false;
    }
}
