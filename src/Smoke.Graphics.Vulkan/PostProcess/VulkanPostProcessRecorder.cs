using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Records the compute-based offscreen TAA, SSAO + contact shadows, and Karis bloom / backdrop blur pyramid,
/// followed by the final HDR composite render pass onto the active command buffer via <see cref="IVulkanPassHost"/>.
/// Zero per-frame allocations.
/// </summary>
internal static unsafe class VulkanPostProcessRecorder
{
    private const float BackdropLevelWeight = 3f;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct BloomDownsampleConstants
    {
        public Vector4 TexelAndFlags;
        public Vector4 ThresholdParams;
        // xy: source UV scale (srcActive / srcAlloc), zw: unused.
        public Vector4 UvBounds;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct BloomUpsampleConstants
    {
        public Vector4 Params;
        // xy: source UV scale (srcActive / srcAlloc), zw: unused.
        public Vector4 UvBounds;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct PostConstants
    {
        public Vector4 ExposureTone;
        public Vector4 AoBloom;
        // xy: sun position in UV space, z: light shaft intensity (0 disables), w: shaft density.
        public Vector4 Shafts;
        // rgb: linear sun shaft tint.
        public Vector4 ShaftColor;
        // x: saturation, y: contrast, z: olive, w: grading enabled.
        public Vector4 Grade;
        // rgb: shadow tint, w: effective upscaler sharpness.
        public Vector4 GradeShadow;
        // rgb: highlight tint, w: encoded upscaler mode + upscaling bit (mode | (isUpscaling ? 4 : 0)).
        public Vector4 GradeHighlight;
        // xy: scene UV scale (renderExtent / maxRenderExtent), zw: half-res UV scale (activeHalf / maxHalf).
        public Vector4 UvScales;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct TaaConstants
    {
        public Vector4 Eye;
        public Vector4 Center;
        public Vector4 PrevEye;
        public Vector4 PrevCenter;
        public Vector4 Projection;
        // xy: previous camera focal scales, zw: current viewport texel size.
        public Vector4 HistoryFocalAndTexel;
        // xy: current frame scene UV scale, zw: previous frame scene UV scale.
        public Vector4 UvScales;
    }

    /// <summary>The TAA resolve of a frame (<see cref="VulkanTaaPass.Resolve"/>): the history image read and the one written.</summary>
    internal readonly record struct TaaResolve(bool Active, int Source, int Target, TaaConstants Constants);

    internal readonly record struct RecordContext(
        ViewportAtmosphere? Atmosphere,
        DirectionalLight Light,
        Vector3 Eye,
        Vector4 Projection,
        float ModelScale,
        float FarPlane,
        bool PostProcessingEnabled,
        bool AmbientOcclusionEnabled,
        bool BloomEnabled,
        bool LightShaftsEnabled,
        float BackdropBlur,
        Extent2D HalfExtent,
        Extent2D MaxHalfExtent,
        Image SwapchainImage,
        ImageView SwapchainImageView,
        uint OverlayRectangleCount,
        uint UIQuadCount,
        string DeviceName,
        string MeshName,
        float Yaw,
        float Pitch,
        float Distance,
        Version? ApiVersion,
        TimeSpan Elapsed,
        int DrawCount,
        TaaResolve Taa,
        Vector4 Contact,
        ColorGrade Grade,
        ViewportUpscalerMode UpscalerMode,
        float UpscalerSharpness,
        bool AutoExposureEnabled,
        bool ColorGradingLut3DEnabled,
        ToneMapper ToneMapper,
        float MotionBlurShutter,
        MotionBlurSettings MotionBlur = default,
        DepthOfFieldSettings DepthOfField = default,
        Image FsrEasuImage = default,
        Image DofImage = default);

    public static void Record(
        IVulkanPassHost host,
        in RecordContext ctx,
        VulkanPostProcessLayouts layouts,
        VulkanPostProcessPipelines pipelines,
        VulkanPostProcessDescriptors descriptors,
        VulkanSsaoTargets ssaoTargets,
        VulkanBloomPyramid bloomPyramid,
        VulkanTaaTargets taaTargets,
        VulkanOverlayPass overlayPass,
        VulkanUIMsdfPass uiMsdfPass,
        IVulkanViewportOverlay? debugOverlay,
        VulkanComputePostProcess computePost,
        Image sceneDepthImage,
        Image hdrColorImage)
    {
        var vk = host.Vk;
        var cmd = host.CommandBuffer;
        var extent = host.RenderExtent;
        var maxExtent = host.MaxRenderExtent;
        var outputExtent = host.Extent;
        var halfExtent = ctx.HalfExtent;
        var maxHalfExtent = ctx.MaxHalfExtent;

        var sceneUvScale = new Vector2(
            (float)extent.Width / Math.Max(1u, maxExtent.Width),
            (float)extent.Height / Math.Max(1u, maxExtent.Height));
        var halfUvScale = new Vector2(
            (float)halfExtent.Width / Math.Max(1u, maxHalfExtent.Width),
            (float)halfExtent.Height / Math.Max(1u, maxHalfExtent.Height));

        var hasAtmosphere = ctx.Atmosphere.HasValue;
        var atmo = ctx.Atmosphere.GetValueOrDefault();
        var postEnabled = ctx.PostProcessingEnabled && hasAtmosphere;
        var aoStrength = postEnabled && ctx.AmbientOcclusionEnabled ? atmo.AmbientOcclusionStrength : 0f;
        var aoActive = aoStrength > 1e-4f;
        // The SSAO pass also traces the sun contact shadows, so it runs when either is on.
        var contactActive = postEnabled && ctx.Contact.W > 0f;
        var backdropBlur = postEnabled ? Math.Clamp(ctx.BackdropBlur, 0f, 1f) : 0f;
        var blurActive = backdropBlur > 1e-3f;
        var bloomIntensity = postEnabled && ctx.BloomEnabled && !blurActive ? atmo.BloomIntensity : 0f;
        var bloomActive = bloomIntensity > 1e-4f;
        var exposure = postEnabled && atmo.ToneMappingEnabled ? atmo.Exposure : 0f;
        var splitTone = postEnabled && atmo.HasHemisphereAmbient ? 1f : 0f;
        var vignette = postEnabled ? atmo.VignetteIntensity : 0f;
        var dangerPulse = postEnabled ? atmo.DangerPulse : 0f;
        var shafts = Vector4.Zero;
        var shaftColor = Vector3.Zero;

        if (postEnabled && ctx.LightShaftsEnabled && !blurActive && atmo.ToneMappingEnabled)
        {
            var toSun = ctx.Light.DirectionToLight;
            var forward = Vector3.Normalize(-ctx.Eye);
            var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
            var up = Vector3.Cross(right, forward);
            var facing = Vector3.Dot(toSun, forward);
            var elevation = Math.Clamp((toSun.Y + 0.02f) / 0.18f, 0f, 1f);
            if (facing > 0.05f && elevation > 0f)
            {
                var ndcX = Vector3.Dot(toSun, right) / facing * ctx.Projection.X;
                var ndcY = -Vector3.Dot(toSun, up) / facing * ctx.Projection.Y;
                var sunLuma = Vector3.Dot(ctx.Light.Color * ctx.Light.Intensity, new Vector3(0.2126f, 0.7152f, 0.0722f));
                var intensity = Math.Clamp(0.05f + atmo.SunGlowIntensity * 0.22f, 0f, 0.6f) * elevation
                    * Math.Clamp(sunLuma * 0.35f, 0f, 1.2f) * MathF.Sqrt(facing);
                shafts = new Vector4(ndcX * 0.5f + 0.5f, ndcY * 0.5f + 0.5f, intensity, 0.92f);
                var tint = ctx.Light.Color;
                shaftColor = tint / MathF.Max(MathF.Max(tint.X, tint.Y), MathF.Max(tint.Z, 1e-3f));
            }
        }

        var isUpscaling = extent.Width < outputExtent.Width || extent.Height < outputExtent.Height;
        var effectiveSharpness = ResolveSharpness(ctx.UpscalerMode, ctx.UpscalerSharpness, isUpscaling || ctx.Taa.Active, postEnabled, extent, outputExtent);
        var runFsrEasu = postEnabled && isUpscaling && ctx.UpscalerMode == ViewportUpscalerMode.Fsr1 &&
            effectiveSharpness > 0f && ctx.FsrEasuImage.Handle != 0;

        var bloomMipCount = bloomPyramid.MipCount;
        var taaOut = computePost.RecordOffscreenPasses(
            cmd, extent, maxExtent, halfExtent, maxHalfExtent, in ctx,
            ssaoTargets, bloomPyramid, taaTargets, sceneDepthImage, hdrColorImage,
            runFsrEasu, ctx.FsrEasuImage, outputExtent, ctx.DofImage, out var fsrEasuActive, out var dofActive);

        // The composite upsamples the scene to the swapchain; overlays and UI draw at the swapchain size.
        VulkanDynamicRendering.TransitionImageLayout2(
            vk, cmd, ctx.SwapchainImage, ImageAspectFlags.ColorBit,
            ImageLayout.Undefined, ImageLayout.ColorAttachmentOptimal,
            PipelineStageFlags2.ColorAttachmentOutputBit,
            PipelineStageFlags2.ColorAttachmentOutputBit,
            AccessFlags2.None,
            AccessFlags2.ColorAttachmentWriteBit);
        VulkanDynamicRendering.BeginColorRendering(vk, cmd, ctx.SwapchainImageView, outputExtent, AttachmentLoadOp.DontCare);
        var fullViewport = new Viewport(0, 0, outputExtent.Width, outputExtent.Height, 0, 1);
        var fullScissor = new Rect2D { Offset = new Offset2D(0, 0), Extent = outputExtent };
        vk.CmdSetViewport(cmd, 0, 1, &fullViewport);
        vk.CmdSetScissor(cmd, 0, 1, &fullScissor);
        vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, pipelines.Post);
        var postSet = fsrEasuActive
            ? descriptors.PostFsrSet
            : (dofActive
                ? descriptors.PostDofSet
                : (taaOut >= 0 ? descriptors.GetPostTaaSet(taaOut) : descriptors.PostSet));
        vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, layouts.PostPipelineLayout, 0, 1, &postSet, 0, null);
        var upscalerFlags = (int)ctx.UpscalerMode
            | (isUpscaling ? 4 : 0)
            | (ctx.AutoExposureEnabled ? 8 : 0)
            | (ctx.ColorGradingLut3DEnabled ? 16 : 0)
            | (ctx.ToneMapper == ToneMapper.Hable ? 32 : 0)
            | (ctx.ToneMapper == ToneMapper.Filmic ? 64 : 0)
            | (fsrEasuActive ? 128 : 0);
        var postConst = new PostConstants
        {
            ExposureTone = new Vector4(exposure, splitTone, vignette, dangerPulse),
            AoBloom = new Vector4(aoStrength, bloomIntensity, backdropBlur, 1f / BackdropChainWeight(bloomMipCount)),
            Shafts = shafts,
            ShaftColor = new Vector4(shaftColor, contactActive ? 1f : 0f),
            Grade = new Vector4(ctx.Grade.Saturation, ctx.Grade.Contrast, ctx.Grade.Olive, ctx.Grade.IsIdentity ? 0f : 1f),
            GradeShadow = new Vector4(ctx.Grade.ShadowTint, effectiveSharpness),
            GradeHighlight = new Vector4(ctx.Grade.HighlightTint, upscalerFlags),
            UvScales = new Vector4(sceneUvScale.X, sceneUvScale.Y, halfUvScale.X, halfUvScale.Y)
        };
        vk.CmdPushConstants(cmd, layouts.PostPipelineLayout, ShaderStageFlags.FragmentBit, 0,
            (uint)sizeof(PostConstants), &postConst);
        vk.CmdDraw(cmd, 3, 1, 0, 0);

        if (ctx.OverlayRectangleCount != 0)
            overlayPass.Record(ctx.OverlayRectangleCount);
        if (ctx.UIQuadCount != 0)
            uiMsdfPass.Record(ctx.UIQuadCount);
        if (debugOverlay is not null)
        {
            var frame = new VulkanViewportFrame(
                (float)Math.Max(ctx.Elapsed.TotalSeconds, 1.0 / 1000.0), ctx.DeviceName, outputExtent, ctx.DrawCount,
                ctx.MeshName, ctx.Yaw, ctx.Pitch, ctx.Distance, ctx.ApiVersion);
            debugOverlay.BeginFrame(frame);
            debugOverlay.RecordDrawCommands(cmd);
        }
        vk.CmdEndRendering(cmd);
        VulkanDynamicRendering.TransitionImageLayout2(
            vk, cmd, ctx.SwapchainImage, ImageAspectFlags.ColorBit,
            ImageLayout.ColorAttachmentOptimal, ImageLayout.PresentSrcKhr,
            PipelineStageFlags2.ColorAttachmentOutputBit,
            PipelineStageFlags2.BottomOfPipeBit,
            AccessFlags2.ColorAttachmentWriteBit,
            AccessFlags2.None);
    }

    // Upscaling and the temporal resolve both average detail away. An image that went through neither is already sharp.
    private static float ResolveSharpness(
        ViewportUpscalerMode mode,
        float sharpness,
        bool isSoftened,
        bool postEnabled,
        Extent2D renderExtent,
        Extent2D outputExtent)
    {
        if (!isSoftened || !postEnabled)
            return 0f;
        var clamped = Math.Clamp(sharpness, 0f, 1f);
        if (mode == ViewportUpscalerMode.Bilinear)
        {
            var scale = (float)renderExtent.Width / Math.Max(1u, outputExtent.Width);
            return Math.Clamp((1f - scale) * 2f * clamped, 0f, 1f);
        }
        return clamped;
    }

    private static float BackdropChainWeight(int mipCount)
    {
        var total = 0f;
        var w = 1f;
        for (var m = 0; m < Math.Max(mipCount, 1); m++, w *= BackdropLevelWeight)
            total += w;
        return total;
    }
}
