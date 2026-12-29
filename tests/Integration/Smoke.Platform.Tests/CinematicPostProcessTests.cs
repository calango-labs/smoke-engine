using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class CinematicPostProcessTests
{
    [Fact]
    public void DepthOfFieldDefaultsAreDisabledAndValidateRejectsInvalidParameters()
    {
        var disabled = DepthOfFieldSettings.Disabled;
        Assert.False(disabled.Enabled);
        disabled.Validate();
        default(DepthOfFieldSettings).Validate();

        var defaults = DepthOfFieldSettings.Default;
        Assert.True(defaults.Enabled);
        Assert.True(defaults.FocusDistance > 0f);
        Assert.True(defaults.FocalRange > 0f);
        Assert.InRange(defaults.MaxBlurRadiusPixels, 0.1f, DepthOfFieldSettings.MaxSupportedBlurRadiusPixels);
        Assert.InRange(defaults.NearFieldScale, 0f, DepthOfFieldSettings.MaxSupportedNearFieldScale);
        defaults.Validate();

        Assert.Throws<ArgumentOutOfRangeException>(() => new DepthOfFieldSettings(Enabled: true, FocusDistance: 0f).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new DepthOfFieldSettings(Enabled: true, FocusDistance: float.NaN).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new DepthOfFieldSettings(Enabled: true, FocalRange: -1f).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new DepthOfFieldSettings(Enabled: true, MaxBlurRadiusPixels: 0f).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new DepthOfFieldSettings(Enabled: true, MaxBlurRadiusPixels: DepthOfFieldSettings.MaxSupportedBlurRadiusPixels + 1f).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new DepthOfFieldSettings(Enabled: true, NearFieldScale: -0.1f).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new DepthOfFieldSettings(Enabled: true, NearFieldScale: DepthOfFieldSettings.MaxSupportedNearFieldScale + 0.1f).Validate());
    }

    [Fact]
    public void DepthOfFieldCircleOfConfusionMathHandlesFocusNearFarAndClamping()
    {
        var settings = new DepthOfFieldSettings(
            Enabled: true,
            FocusDistance: 10f,
            FocalRange: 5f,
            MaxBlurRadiusPixels: 8f,
            NearFieldScale: 1f);

        // Disabled or invalid depth returns zero blur.
        Assert.Equal(0f, DepthOfFieldSettings.ComputeSignedCoC(20f, DepthOfFieldSettings.Disabled));
        Assert.Equal(0f, DepthOfFieldSettings.ComputeSignedCoC(0f, in settings));
        Assert.Equal(0f, DepthOfFieldSettings.ComputeSignedCoC(-5f, in settings));
        Assert.Equal(0f, DepthOfFieldSettings.ComputeSignedCoC(float.NaN, in settings));

        // Exact focus plane has zero CoC.
        Assert.Equal(0f, DepthOfFieldSettings.ComputeSignedCoC(10f, in settings), precision: 5);
        Assert.Equal(0f, DepthOfFieldSettings.ComputeBlurRadiusPixels(10f, in settings), precision: 5);

        // Near-field is negative and grows monotonically toward the lens, clamped at -MaxBlurRadiusPixels.
        var nearClose = DepthOfFieldSettings.ComputeSignedCoC(8f, in settings);
        var nearCloser = DepthOfFieldSettings.ComputeSignedCoC(4f, in settings);
        var nearExtreme = DepthOfFieldSettings.ComputeSignedCoC(0.5f, in settings);
        Assert.True(nearClose < 0f);
        Assert.True(nearCloser < nearClose);
        Assert.Equal(-settings.MaxBlurRadiusPixels, nearExtreme, precision: 5);
        Assert.Equal(MathF.Abs(nearClose), DepthOfFieldSettings.ComputeBlurRadiusPixels(8f, in settings), precision: 5);

        // Far-field is positive and grows monotonically with distance, clamped at +MaxBlurRadiusPixels.
        var farMid = DepthOfFieldSettings.ComputeSignedCoC(15f, in settings);
        var farDistant = DepthOfFieldSettings.ComputeSignedCoC(100f, in settings);
        var farSky = DepthOfFieldSettings.ComputeSignedCoC(60000f, in settings);
        Assert.True(farMid > 0f);
        Assert.True(farDistant > farMid);
        Assert.Equal(settings.MaxBlurRadiusPixels, farSky, precision: 5);

        // NearFieldScale = 0 suppresses near-field blur while leaving far-field blur unchanged.
        var farOnly = settings with { NearFieldScale = 0f };
        Assert.Equal(0f, DepthOfFieldSettings.ComputeSignedCoC(4f, in farOnly), precision: 5);
        Assert.Equal(farMid, DepthOfFieldSettings.ComputeSignedCoC(15f, in farOnly), precision: 5);
    }

    [Fact]
    public void MotionBlurDefaultsValidateAndClampVelocities()
    {
        var disabled = MotionBlurSettings.Disabled;
        Assert.False(disabled.Enabled);
        Assert.False(disabled.IsActive);
        disabled.Validate();
        Assert.Equal(0f, disabled.ComputeEffectiveShutterScale(1f / 60f));

        var defaults = MotionBlurSettings.Default;
        Assert.True(defaults.Enabled);
        Assert.True(defaults.IsActive);
        defaults.Validate();

        Assert.Throws<ArgumentOutOfRangeException>(() => new MotionBlurSettings(Enabled: true, ShutterSeconds: -0.01f).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new MotionBlurSettings(Enabled: true, Intensity: -0.5f).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new MotionBlurSettings(Enabled: true, MaxVelocityFraction: 0f).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new MotionBlurSettings(Enabled: true, MaxVelocityFraction: MotionBlurSettings.MaxAllowedVelocityFraction + 0.01f).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new MotionBlurSettings(Enabled: true, SampleCount: MotionBlurSettings.MinSampleCount - 1).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new MotionBlurSettings(Enabled: true, SampleCount: MotionBlurSettings.MaxSampleCount + 1).Validate());

        // Frame-rate-independent shutter scaling and upper clamp.
        var shutter = new MotionBlurSettings(Enabled: true, ShutterSeconds: 1f / 120f, Intensity: 1f);
        Assert.Equal(0.5f, shutter.ComputeEffectiveShutterScale(1f / 60f), precision: 4);
        Assert.Equal(1.0f, shutter.ComputeEffectiveShutterScale(1f / 120f), precision: 4);
        Assert.Equal(MotionBlurSettings.MaxShutterScale, shutter.ComputeEffectiveShutterScale(1f / 10000f), precision: 4);

        // Velocity clamping preserves direction, enforces max velocity fraction, and rejects camera cuts.
        const float viewportHeight = 1000f;
        var small = MotionBlurSettings.ClampVelocityPixels(new Vector2(12f, -16f), viewportHeight, shutterScale: 0.5f, maxVelocityFraction: 0.045f);
        Assert.Equal(6f, small.X, precision: 4);
        Assert.Equal(-8f, small.Y, precision: 4);

        var clamped = MotionBlurSettings.ClampVelocityPixels(new Vector2(300f, 0f), viewportHeight, shutterScale: 1f, maxVelocityFraction: 0.045f);
        Assert.Equal(45f, clamped.X, precision: 4);
        Assert.Equal(0f, clamped.Y, precision: 4);

        var diagonal = MotionBlurSettings.ClampVelocityPixels(new Vector2(200f, 200f), viewportHeight, shutterScale: 1f, maxVelocityFraction: 0.05f);
        Assert.Equal(50f, diagonal.Length(), precision: 4);
        Assert.Equal(diagonal.X, diagonal.Y, precision: 4);

        // Camera cut (> 50% of viewport height in a single frame) is rejected.
        var cut = MotionBlurSettings.ClampVelocityPixels(new Vector2(600f, 0f), viewportHeight, shutterScale: 1f, maxVelocityFraction: 0.045f);
        Assert.Equal(Vector2.Zero, cut);
    }

    [Fact]
    public void PostProcessSchedulerAndRenderGraphRespectEnabledVsDisabledPasses()
    {
        var tracker = new RenderGraphStateTracker();

        PostProcessRenderGraphHandles RegisterHandles()
        {
            tracker.BeginFrame();
            return new PostProcessRenderGraphHandles(
                HdrColor: tracker.RegisterImage(RenderGraphImageUsage.ColorAttachmentWrite),
                SceneDepth: tracker.RegisterImage(RenderGraphImageUsage.DepthStencilWrite),
                TaaHistoryTarget: tracker.RegisterImage(RenderGraphImageUsage.ShaderRead),
                MotionBlurTarget: tracker.RegisterImage(RenderGraphImageUsage.ShaderRead),
                DepthOfFieldTarget: tracker.RegisterImage(RenderGraphImageUsage.ShaderRead),
                SsaoTarget: tracker.RegisterImage(RenderGraphImageUsage.FragmentShaderRead),
                BloomTarget: tracker.RegisterImage(RenderGraphImageUsage.FragmentShaderRead),
                FsrEasuTarget: tracker.RegisterImage(RenderGraphImageUsage.FragmentShaderRead));
        }

        // 1. Both DoF and Motion Blur disabled (with TAA on): neither pass scheduled, zero transitions for their targets.
        var handles = RegisterHandles();
        var disabledSchedule = PostProcessScheduler.Plan(new PostProcessScheduleInput(
            PostProcessingEnabled: true, HasAtmosphere: true, TaaActive: true, TaaHistoryValid: true, SingleSample: true,
            MotionBlurRequested: false, DepthOfFieldRequested: false,
            AmbientOcclusionActive: false, ContactShadowsActive: false, BloomActive: false, BackdropBlurActive: false, FsrEasuReady: false));
        Assert.True(disabledSchedule.RunTaa);
        Assert.False(disabledSchedule.RunMotionBlur);
        Assert.False(disabledSchedule.RunDepthOfField);
        var finalDisabled = PostProcessScheduler.RecordTransitions(tracker, in disabledSchedule, in handles);
        Assert.Equal(handles.TaaHistoryTarget, finalDisabled);
        Assert.DoesNotContain(tracker.PendingTransitions.ToArray(), t => t.Handle == handles.MotionBlurTarget || t.Handle == handles.DepthOfFieldTarget);

        // 2. DoF enabled without TAA: DoF still runs directly on HDR color and becomes the composite source.
        handles = RegisterHandles();
        var dofOnlySchedule = PostProcessScheduler.Plan(new PostProcessScheduleInput(
            PostProcessingEnabled: true, HasAtmosphere: true, TaaActive: false, TaaHistoryValid: false, SingleSample: false,
            MotionBlurRequested: true, DepthOfFieldRequested: true,
            AmbientOcclusionActive: false, ContactShadowsActive: false, BloomActive: true, BackdropBlurActive: false, FsrEasuReady: false));
        Assert.False(dofOnlySchedule.RunTaa);
        Assert.False(dofOnlySchedule.RunMotionBlur);
        Assert.True(dofOnlySchedule.RunDepthOfField);
        Assert.True(dofOnlySchedule.RunBloomOrBackdrop);
        var finalDofOnly = PostProcessScheduler.RecordTransitions(tracker, in dofOnlySchedule, in handles);
        Assert.Equal(handles.DepthOfFieldTarget, finalDofOnly);
        Assert.Contains(tracker.PendingTransitions.ToArray(), t => t.Handle == handles.DepthOfFieldTarget && t.Next == RenderGraphImageUsage.ComputeShaderWrite);
        Assert.DoesNotContain(tracker.PendingTransitions.ToArray(), t => t.Handle == handles.MotionBlurTarget);

        // 3. Motion Blur requires TAA, single-sample, valid history, and no backdrop blur.
        var msaaSchedule = PostProcessScheduler.Plan(new PostProcessScheduleInput(
            PostProcessingEnabled: true, HasAtmosphere: true, TaaActive: true, TaaHistoryValid: true, SingleSample: false,
            MotionBlurRequested: true, DepthOfFieldRequested: false,
            AmbientOcclusionActive: false, ContactShadowsActive: false, BloomActive: false, BackdropBlurActive: false, FsrEasuReady: false));
        Assert.False(msaaSchedule.RunMotionBlur);

        var backdropSchedule = PostProcessScheduler.Plan(new PostProcessScheduleInput(
            PostProcessingEnabled: true, HasAtmosphere: true, TaaActive: true, TaaHistoryValid: true, SingleSample: true,
            MotionBlurRequested: true, DepthOfFieldRequested: true,
            AmbientOcclusionActive: false, ContactShadowsActive: false, BloomActive: true, BackdropBlurActive: true, FsrEasuReady: false));
        Assert.False(backdropSchedule.RunMotionBlur);
        Assert.False(backdropSchedule.RunDepthOfField);

        // 4. Both Motion Blur and DoF enabled with TAA + FSR: Motion Blur -> DoF -> FSR -> Composite.
        handles = RegisterHandles();
        var fullSchedule = PostProcessScheduler.Plan(new PostProcessScheduleInput(
            PostProcessingEnabled: true, HasAtmosphere: true, TaaActive: true, TaaHistoryValid: true, SingleSample: true,
            MotionBlurRequested: true, DepthOfFieldRequested: true,
            AmbientOcclusionActive: true, ContactShadowsActive: false, BloomActive: true, BackdropBlurActive: false, FsrEasuReady: true));
        Assert.True(fullSchedule.RunTaa);
        Assert.True(fullSchedule.RunMotionBlur);
        Assert.True(fullSchedule.RunDepthOfField);
        Assert.True(fullSchedule.RunFsrEasu);
        var finalFull = PostProcessScheduler.RecordTransitions(tracker, in fullSchedule, in handles);
        Assert.Equal(handles.FsrEasuTarget, finalFull);
        Assert.Contains(tracker.PendingTransitions.ToArray(), t => t.Handle == handles.MotionBlurTarget && t.Next == RenderGraphImageUsage.ComputeShaderWrite);
        Assert.Contains(tracker.PendingTransitions.ToArray(), t => t.Handle == handles.DepthOfFieldTarget && t.Next == RenderGraphImageUsage.ComputeShaderWrite);

        // Steady-state zero allocations.
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 16; i++)
        {
            handles = RegisterHandles();
            var s = PostProcessScheduler.Plan(new PostProcessScheduleInput(
                PostProcessingEnabled: true, HasAtmosphere: true, TaaActive: true, TaaHistoryValid: true, SingleSample: true,
                MotionBlurRequested: true, DepthOfFieldRequested: true,
                AmbientOcclusionActive: false, ContactShadowsActive: false, BloomActive: true, BackdropBlurActive: false, FsrEasuReady: false));
            _ = PostProcessScheduler.RecordTransitions(tracker, in s, in handles);
        }
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void RendererKeepsCinematicPostProcessDisabledAndUnallocatedByDefault()
    {
        using var renderer = new VulkanViewportRenderer(0, 0);
        IRenderSettings settings = renderer;

        Assert.False(settings.DepthOfField.Enabled);
        Assert.False(settings.MotionBlur.Enabled);
        Assert.Equal(0f, settings.MotionBlurSeconds);
        Assert.False(renderer.HasDepthOfFieldAllocation);
        Assert.False(renderer.HasDepthOfFieldPipeline);
        Assert.False(renderer.HasMotionBlurPipeline);

        // Legacy MotionBlurSeconds stays synchronized with MotionBlurSettings.
        settings.MotionBlurSeconds = 0.01f;
        Assert.True(settings.MotionBlur.Enabled);
        Assert.Equal(0.01f, settings.MotionBlur.ShutterSeconds, precision: 5);
        Assert.Equal(0.01f, settings.MotionBlurSeconds, precision: 5);

        settings.MotionBlurSeconds = 0f;
        Assert.False(settings.MotionBlur.Enabled);
        Assert.Equal(0f, settings.MotionBlurSeconds);

        // Rich settings validate on assignment and remain unallocated without a device/frame.
        settings.DepthOfField = new DepthOfFieldSettings(Enabled: true, FocusDistance: 15f, FocalRange: 8f, MaxBlurRadiusPixels: 10f);
        Assert.True(settings.DepthOfField.Enabled);
        Assert.False(renderer.HasDepthOfFieldAllocation);
        Assert.False(renderer.HasDepthOfFieldPipeline);

        settings.MotionBlur = new MotionBlurSettings(Enabled: true, ShutterSeconds: 1f / 90f, Intensity: 1.5f, MaxVelocityFraction: 0.06f, SampleCount: 12);
        Assert.True(settings.MotionBlur.Enabled);
        Assert.Equal(12, settings.MotionBlur.SampleCount);
        Assert.False(renderer.HasMotionBlurPipeline);

        Assert.Throws<ArgumentOutOfRangeException>(() => settings.DepthOfField = new DepthOfFieldSettings(Enabled: true, FocusDistance: -1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.MotionBlur = new MotionBlurSettings(Enabled: true, SampleCount: 2));
    }
}
