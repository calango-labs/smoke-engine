using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Optional depth-of-field post-processing settings for <see cref="IRenderSettings.DepthOfField"/>.
/// Disabled by default so games pay zero GPU memory or shader cost unless opted in.
/// </summary>
public readonly record struct DepthOfFieldSettings(
    bool Enabled = false,
    float FocusDistance = 12f,
    float FocalRange = 6f,
    float MaxBlurRadiusPixels = 8f,
    float NearFieldScale = 1f)
{
    public const float MaxSupportedBlurRadiusPixels = 32f;
    public const float MaxSupportedNearFieldScale = 2f;

    public static DepthOfFieldSettings Disabled => default;
    public static DepthOfFieldSettings Default => new(Enabled: true);

    public void Validate()
    {
        if (!Enabled)
            return;

        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(FocusDistance);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(FocalRange);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(MaxBlurRadiusPixels);
        if (MaxBlurRadiusPixels > MaxSupportedBlurRadiusPixels)
            throw new ArgumentOutOfRangeException(nameof(MaxBlurRadiusPixels), $"MaxBlurRadiusPixels must not exceed {MaxSupportedBlurRadiusPixels}.");
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(NearFieldScale);
        if (NearFieldScale > MaxSupportedNearFieldScale)
            throw new ArgumentOutOfRangeException(nameof(NearFieldScale), $"NearFieldScale must not exceed {MaxSupportedNearFieldScale}.");
    }

    /// <summary>
    /// Computes the signed normalized Circle of Confusion in <c>[-1, 1]</c> for a surface at <paramref name="viewDepth"/>.
    /// Negative values indicate near-field blur (closer than <see cref="FocusDistance"/>); positive values indicate
    /// far-field blur (beyond <see cref="FocusDistance"/>); zero indicates sharp focus.
    /// </summary>
    public static float ComputeNormalizedCoC(float viewDepth, in DepthOfFieldSettings settings)
    {
        if (!settings.Enabled || !float.IsFinite(viewDepth) || viewDepth <= 0f)
            return 0f;

        var safeDepth = MathF.Max(viewDepth, 1e-4f);
        var signed = (safeDepth - settings.FocusDistance) * settings.FocusDistance / (safeDepth * settings.FocalRange);
        if (signed < 0f)
            signed *= settings.NearFieldScale;

        return Math.Clamp(signed, -1f, 1f);
    }

    /// <summary>
    /// Computes the signed Circle of Confusion radius in pixels, clamped to
    /// <c>[-MaxBlurRadiusPixels, +MaxBlurRadiusPixels]</c>.
    /// </summary>
    public static float ComputeSignedCoC(float viewDepth, in DepthOfFieldSettings settings) =>
        ComputeNormalizedCoC(viewDepth, in settings) * settings.MaxBlurRadiusPixels;

    /// <summary>Computes the unsigned blur radius in pixels for a surface at <paramref name="viewDepth"/>.</summary>
    public static float ComputeBlurRadiusPixels(float viewDepth, in DepthOfFieldSettings settings) =>
        MathF.Abs(ComputeSignedCoC(viewDepth, in settings));
}

/// <summary>
/// Optional camera and per-object motion blur settings for <see cref="IRenderSettings.MotionBlur"/>.
/// Disabled by default so games pay zero pipeline, target, or dispatch cost unless opted in.
/// </summary>
public readonly record struct MotionBlurSettings(
    bool Enabled = false,
    float ShutterSeconds = 1f / 120f,
    float Intensity = 1f,
    float MaxVelocityFraction = 0.045f,
    int SampleCount = 10)
{
    public const int MinSampleCount = 4;
    public const int MaxSampleCount = 24;
    public const float MaxAllowedVelocityFraction = 0.25f;
    public const float MaxShutterScale = 4f;
    public const float CameraCutVelocityFraction = 0.5f;

    public static MotionBlurSettings Disabled => default;
    public static MotionBlurSettings Default => new(Enabled: true);

    public void Validate()
    {
        if (!Enabled)
            return;

        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(ShutterSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(Intensity);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(MaxVelocityFraction);
        if (MaxVelocityFraction > MaxAllowedVelocityFraction)
            throw new ArgumentOutOfRangeException(nameof(MaxVelocityFraction), $"MaxVelocityFraction must not exceed {MaxAllowedVelocityFraction}.");
        if (SampleCount < MinSampleCount || SampleCount > MaxSampleCount)
            throw new ArgumentOutOfRangeException(nameof(SampleCount), $"SampleCount must lie in [{MinSampleCount}, {MaxSampleCount}].");
    }

    /// <summary>Whether motion blur produces a non-zero shutter exposure.</summary>
    public bool IsActive => Enabled && ShutterSeconds > 0f && Intensity > 0f;

    /// <summary>
    /// Converts <see cref="ShutterSeconds"/> and <see cref="Intensity"/> into a frame-rate-independent
    /// shutter scale clamped to <c>[0, MaxShutterScale]</c>.
    /// </summary>
    public float ComputeEffectiveShutterScale(float frameDeltaSeconds)
    {
        if (!IsActive || !float.IsFinite(frameDeltaSeconds))
            return 0f;

        return MathF.Min((ShutterSeconds * Intensity) / MathF.Max(frameDeltaSeconds, 1e-4f), MaxShutterScale);
    }

    /// <summary>
    /// Scales a raw per-pixel motion vector by <paramref name="shutterScale"/>, rejects camera cuts exceeding
    /// <see cref="CameraCutVelocityFraction"/> of <paramref name="viewportHeight"/>, and clamps length to
    /// <paramref name="maxVelocityFraction"/> of <paramref name="viewportHeight"/>.
    /// </summary>
    public static Vector2 ClampVelocityPixels(
        Vector2 rawVelocityPixels,
        float viewportHeight,
        float shutterScale,
        float maxVelocityFraction)
    {
        if (!float.IsFinite(viewportHeight) || viewportHeight <= 0f ||
            !float.IsFinite(shutterScale) || shutterScale <= 0f ||
            !float.IsFinite(maxVelocityFraction) || maxVelocityFraction <= 0f ||
            !float.IsFinite(rawVelocityPixels.X) || !float.IsFinite(rawVelocityPixels.Y))
        {
            return Vector2.Zero;
        }

        var rawLength = rawVelocityPixels.Length();
        if (rawLength > CameraCutVelocityFraction * viewportHeight)
            return Vector2.Zero;

        var scaled = rawVelocityPixels * shutterScale;
        var scaledLength = scaled.Length();
        var limit = Math.Clamp(maxVelocityFraction, 0f, MaxAllowedVelocityFraction) * viewportHeight;
        if (scaledLength <= limit || scaledLength <= 1e-4f)
            return scaled;

        return scaled * (limit / scaledLength);
    }
}

/// <summary>Inputs for scheduling optional offscreen post-processing passes for a single frame.</summary>
public readonly record struct PostProcessScheduleInput(
    bool PostProcessingEnabled,
    bool HasAtmosphere,
    bool TaaActive,
    bool TaaHistoryValid,
    bool SingleSample,
    bool MotionBlurRequested,
    bool DepthOfFieldRequested,
    bool AmbientOcclusionActive,
    bool ContactShadowsActive,
    bool BloomActive,
    bool BackdropBlurActive,
    bool FsrEasuReady);

/// <summary>Resolved set of offscreen post-processing passes scheduled for a frame.</summary>
public readonly record struct PostProcessSchedule(
    bool RunTaa,
    bool RunMotionBlur,
    bool RunDepthOfField,
    bool RunSsao,
    bool RunBloomOrBackdrop,
    bool RunFsrEasu)
{
    public bool AnyOffscreenPass =>
        RunTaa || RunMotionBlur || RunDepthOfField || RunSsao || RunBloomOrBackdrop || RunFsrEasu;
}

/// <summary>Image handles used when recording post-process pass transitions in a <see cref="RenderGraphStateTracker"/>.</summary>
public readonly record struct PostProcessRenderGraphHandles(
    RenderGraphImageHandle HdrColor,
    RenderGraphImageHandle SceneDepth,
    RenderGraphImageHandle TaaHistoryTarget,
    RenderGraphImageHandle MotionBlurTarget,
    RenderGraphImageHandle DepthOfFieldTarget,
    RenderGraphImageHandle SsaoTarget,
    RenderGraphImageHandle BloomTarget,
    RenderGraphImageHandle FsrEasuTarget);

/// <summary>
/// Portable, zero-allocation scheduler for optional post-processing passes and their render-graph image transitions.
/// </summary>
public static class PostProcessScheduler
{
    public static PostProcessSchedule Plan(in PostProcessScheduleInput input)
    {
        var postActive = input.PostProcessingEnabled && input.HasAtmosphere;
        var runTaa = postActive && input.TaaActive;
        var runMotionBlur = runTaa && input.MotionBlurRequested && input.SingleSample && input.TaaHistoryValid && !input.BackdropBlurActive;
        var runDof = postActive && input.DepthOfFieldRequested && !input.BackdropBlurActive;
        var runSsao = postActive && (input.AmbientOcclusionActive || input.ContactShadowsActive);
        var runBloomOrBackdrop = postActive && (input.BloomActive || input.BackdropBlurActive);
        var runFsr = postActive && input.FsrEasuReady;

        return new PostProcessSchedule(
            RunTaa: runTaa,
            RunMotionBlur: runMotionBlur,
            RunDepthOfField: runDof,
            RunSsao: runSsao,
            RunBloomOrBackdrop: runBloomOrBackdrop,
            RunFsrEasu: runFsr);
    }

    /// <summary>
    /// Declares render-graph transitions for every scheduled offscreen post-process pass and returns the final
    /// resolved color image handle to be sampled by the swapchain composite pass.
    /// </summary>
    public static RenderGraphImageHandle RecordTransitions(
        RenderGraphStateTracker tracker,
        in PostProcessSchedule schedule,
        in PostProcessRenderGraphHandles handles)
    {
        ArgumentNullException.ThrowIfNull(tracker);

        var activeColor = handles.HdrColor;
        if (!schedule.AnyOffscreenPass)
        {
            if (activeColor.IsValid)
                tracker.DeclareUsage(activeColor, RenderGraphImageUsage.FragmentShaderRead);
            return activeColor;
        }

        if (handles.HdrColor.IsValid)
            tracker.DeclareUsage(handles.HdrColor, RenderGraphImageUsage.ComputeShaderRead);
        if (handles.SceneDepth.IsValid)
            tracker.DeclareUsage(handles.SceneDepth, RenderGraphImageUsage.ComputeShaderRead);

        if (schedule.RunTaa && handles.TaaHistoryTarget.IsValid)
        {
            tracker.DeclareUsage(handles.TaaHistoryTarget, RenderGraphImageUsage.ComputeShaderWrite);
            tracker.DeclareUsage(handles.TaaHistoryTarget, RenderGraphImageUsage.ShaderRead);
            activeColor = handles.TaaHistoryTarget;

            if (schedule.RunMotionBlur && handles.MotionBlurTarget.IsValid)
            {
                tracker.DeclareUsage(handles.MotionBlurTarget, RenderGraphImageUsage.ComputeShaderWrite);
                tracker.DeclareUsage(handles.MotionBlurTarget, RenderGraphImageUsage.ShaderRead);
                activeColor = handles.MotionBlurTarget;
            }
        }

        if (schedule.RunDepthOfField && handles.DepthOfFieldTarget.IsValid)
        {
            tracker.DeclareUsage(activeColor, RenderGraphImageUsage.ComputeShaderRead);
            tracker.DeclareUsage(handles.DepthOfFieldTarget, RenderGraphImageUsage.ComputeShaderWrite);
            tracker.DeclareUsage(handles.DepthOfFieldTarget, RenderGraphImageUsage.ShaderRead);
            activeColor = handles.DepthOfFieldTarget;
        }

        if (schedule.RunSsao && handles.SsaoTarget.IsValid)
        {
            tracker.DeclareUsage(handles.SsaoTarget, RenderGraphImageUsage.ComputeShaderWrite);
            tracker.DeclareUsage(handles.SsaoTarget, RenderGraphImageUsage.FragmentShaderRead);
        }

        if (schedule.RunBloomOrBackdrop && handles.BloomTarget.IsValid)
        {
            tracker.DeclareUsage(activeColor, RenderGraphImageUsage.ComputeShaderRead);
            tracker.DeclareUsage(handles.BloomTarget, RenderGraphImageUsage.ComputeShaderWrite);
            tracker.DeclareUsage(handles.BloomTarget, RenderGraphImageUsage.FragmentShaderRead);
        }

        if (schedule.RunFsrEasu && handles.FsrEasuTarget.IsValid)
        {
            tracker.DeclareUsage(activeColor, RenderGraphImageUsage.ComputeShaderRead);
            tracker.DeclareUsage(handles.FsrEasuTarget, RenderGraphImageUsage.ComputeShaderWrite);
            tracker.DeclareUsage(handles.FsrEasuTarget, RenderGraphImageUsage.FragmentShaderRead);
            activeColor = handles.FsrEasuTarget;
        }
        else if (activeColor.IsValid)
        {
            tracker.DeclareUsage(activeColor, RenderGraphImageUsage.FragmentShaderRead);
        }

        return activeColor;
    }
}
