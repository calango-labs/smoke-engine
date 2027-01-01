using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    /// <summary>Which optional parts of the scene one frame records.</summary>
    private struct FramePasses
    {
        public int FrameSlot;
        public bool InstancingEnabled;
        public bool Instanced;
        public bool DepthPrePass;
        public bool Clouds;
        public bool Fog;
        public bool OpaqueSnapshot;
        public bool NewOpaqueSnapshot;
        public bool Grass;
        public bool GpuParticles;
        public bool WorldSpaceUI;
        public bool DebugLines;
        public uint DebugDepthVertices;
        public uint DebugOverlayVertices;
    }

    /// <summary>The render graph handles of the scene images. Handles of images the frame does not use are invalid.</summary>
    private struct SceneImages
    {
        public RenderGraphImageHandle Hdr;
        public RenderGraphImageHandle Depth;
        public RenderGraphImageHandle MsaaColor;
        public RenderGraphImageHandle ResolvedDepth;
        public RenderGraphImageHandle SnapshotColor;
        public RenderGraphImageHandle SnapshotDepth;
        public bool Msaa;

        /// <summary>The single-sample depth, which later passes can read.</summary>
        public readonly RenderGraphImageHandle ReadableDepth => Msaa ? ResolvedDepth : Depth;
    }

    private struct SceneDrawStatistics
    {
        public int Draws;
        public int Batches;
        public long Triangles;
    }

    private SceneImages RegisterSceneImages(in FramePasses passes)
    {
        var depthAspect = VulkanDynamicRendering.GetDepthAspect(_depthFormat);
        var images = new SceneImages
        {
            Msaa = _msaaSamples != SampleCountFlags.Count1Bit,
            SnapshotColor = RenderGraphImageHandle.Invalid,
            SnapshotDepth = RenderGraphImageHandle.Invalid,
            MsaaColor = RenderGraphImageHandle.Invalid,
            ResolvedDepth = RenderGraphImageHandle.Invalid
        };
        if (passes.OpaqueSnapshot)
        {
            var initial = passes.NewOpaqueSnapshot ? RenderGraphImageUsage.Undefined : RenderGraphImageUsage.ShaderRead;
            images.SnapshotColor = _renderGraph.RegisterImage(_hdrSceneTarget.OpaqueColor, ImageAspectFlags.ColorBit, initial);
            images.SnapshotDepth = _renderGraph.RegisterImage(_hdrSceneTarget.OpaqueDepth, depthAspect, initial);
            // The same material pipeline is also bound for opaque draws.
            _renderGraph.DeclareUsage(images.SnapshotColor, RenderGraphImageUsage.ShaderRead);
            _renderGraph.DeclareUsage(images.SnapshotDepth, RenderGraphImageUsage.ShaderRead);
        }
        images.Depth = _renderGraph.RegisterImage(_depthImage, depthAspect, RenderGraphImageUsage.Undefined);
        images.Hdr = _renderGraph.RegisterImage(
            _hdrSceneTarget.HdrColorImage, ImageAspectFlags.ColorBit, RenderGraphImageUsage.Undefined);
        if (images.Msaa)
        {
            images.MsaaColor = _renderGraph.RegisterImage(
                _msaaColorTarget.Image, ImageAspectFlags.ColorBit, RenderGraphImageUsage.Undefined);
            images.ResolvedDepth = _renderGraph.RegisterImage(
                _hdrSceneTarget.ResolvedDepthImage, depthAspect, RenderGraphImageUsage.Undefined);
        }
        return images;
    }

    private void SetSceneViewport()
    {
        var viewport = new Viewport(0, 0, _renderExtent.Width, _renderExtent.Height, 0, 1);
        var scissor = new Rect2D { Offset = new Offset2D(0, 0), Extent = _renderExtent };
        _vk!.CmdSetViewport(_commandBuffer, 0, 1, &viewport);
        _vk.CmdSetScissor(_commandBuffer, 0, 1, &scissor);
    }

    private void BindSceneDescriptors()
    {
        var shadowSet = _shadowSet;
        var bindlessSet = _bindlessTable.DescriptorSet;
        _vk!.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 1, 1, &shadowSet, 0, null);
        _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 3, 1, &bindlessSet, 0, null);
    }

    private void RecordDepthPrePass(ReadOnlySpan<ViewportMeshInstance> instances, in FrameView view, in FrameSelection selection,
        in FramePasses passes, in SceneImages images)
    {
        _renderGraph.DeclareUsage(images.Depth, RenderGraphImageUsage.DepthStencilWrite);
        _renderGraph.FlushBarriers(_vk!, _commandBuffer);
        VulkanDynamicRendering.BeginDepthRendering(
            _vk!, _commandBuffer, _depthImageView, _renderExtent,
            AttachmentLoadOp.Clear, clearDepth: 1f, includeStencil: VulkanDynamicRendering.HasStencil(_depthFormat));
        SetSceneViewport();
        BindSceneDescriptors();
        var visibleCount = selection.VisibleCount;
        if (visibleCount != 0)
        {
            var primaryOpacityContext = _meshInstances is null ? default : selection.OpacityContext;
            RecordMeshDepthCommands(_geometry!, _meshPrimitives.Span, _meshMaterials.Span,
                instances, _visibleInstances.AsSpan(0, visibleCount), view.Scene, passes.Instanced, 0, _primaryHasPartialOpacity,
                in _meshBounds, _meshInstances is null ? default : _primaryInstanceBounds, grassCardCullRange: null,
                in primaryOpacityContext, selection.PrimaryGpuCommandStart, selection.PrimaryGpuBatchIndex, selection.PrimaryGpuCommandCount);
        }
        var firstInstance = passes.Instanced ? visibleCount : 0;
        var batchConstants = view.Scene;
        batchConstants.InstanceEnabled = 1f;
        foreach (var batch in _orderedBatches.AsSpan(0, _orderedBatchCount))
        {
            RecordMeshDepthCommands(batch.Geometry!, batch.Primitives.Span, batch.Materials.Span,
                batch.Instances, batch.Selection.AsSpan(0, batch.VisibleCount), batchConstants, passes.InstancingEnabled,
                firstInstance, batch.HasPartialOpacity,
                in batch.Bounds, batch.TransformedBounds, CullUnexpandedGrassCards ? batch.GrassCardCullRange : null,
                in selection.OpacityContext, batch.GpuCullCommandIndex, batch.GpuCullBatchIndex, batch.GpuCullCommandCount);
            firstInstance += batch.VisibleCount;
        }
        if (selection.SkinnedVisible != 0)
            RecordSkinnedDepthCommands(batchConstants);
        _vk!.CmdEndRendering(_commandBuffer);
    }

    /// <summary>
    /// Records the color pass. It breaks the pass after the opaque geometry and the sky when a later draw samples them, and
    /// resumes it for the blended geometry. The HDR color and the readable depth end in the shader read layout.
    /// </summary>
    private SceneDrawStatistics RecordScenePass(ReadOnlySpan<ViewportMeshInstance> instances, in FrameView view,
        in FrameSelection selection, in FramePasses passes, in SceneImages images, in SceneUniforms uniforms,
        ViewportAtmosphere? atmosphere, ViewportRainCloud rainCloud)
    {
        var msaa = images.Msaa;
        _renderGraph.DeclareUsage(msaa ? images.MsaaColor : images.Hdr, RenderGraphImageUsage.ColorAttachmentWrite);
        if (msaa)
        {
            _renderGraph.DeclareUsage(images.Hdr, RenderGraphImageUsage.ColorAttachmentWrite);
            _renderGraph.DeclareUsage(images.ResolvedDepth, RenderGraphImageUsage.DepthStencilWrite);
        }
        _renderGraph.DeclareUsage(images.Depth, RenderGraphImageUsage.DepthStencilWrite);
        _renderGraph.FlushBarriers(_vk!, _commandBuffer);

        var colorAttachment = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = msaa ? _msaaColorImageView : _hdrColorView,
            ImageLayout = ImageLayout.ColorAttachmentOptimal,
            ResolveMode = msaa ? ResolveModeFlags.AverageBit : ResolveModeFlags.None,
            ResolveImageView = msaa ? _hdrColorView : default,
            ResolveImageLayout = msaa ? ImageLayout.ColorAttachmentOptimal : ImageLayout.Undefined,
            LoadOp = AttachmentLoadOp.Clear,
            StoreOp = msaa ? AttachmentStoreOp.DontCare : AttachmentStoreOp.Store,
            ClearValue = new ClearValue { Color = new ClearColorValue(0.055f, 0.067f, 0.085f, 1f) }
        };
        var depthAttachment = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = _depthImageView,
            ImageLayout = ImageLayout.DepthStencilAttachmentOptimal,
            ResolveMode = msaa ? ResolveModeFlags.SampleZeroBit : ResolveModeFlags.None,
            ResolveImageView = msaa ? _hdrSceneTarget.ResolvedDepthAttachmentView : default,
            ResolveImageLayout = msaa ? ImageLayout.DepthStencilAttachmentOptimal : ImageLayout.Undefined,
            LoadOp = passes.DepthPrePass ? AttachmentLoadOp.Load : AttachmentLoadOp.Clear,
            StoreOp = msaa ? AttachmentStoreOp.DontCare : AttachmentStoreOp.Store,
            ClearValue = new ClearValue { DepthStencil = new ClearDepthStencilValue(1f, 0) }
        };
        var rendering = new RenderingInfo
        {
            SType = StructureType.RenderingInfo,
            RenderArea = new Rect2D { Offset = new Offset2D(0, 0), Extent = _renderExtent },
            LayerCount = 1,
            ColorAttachmentCount = 1,
            PColorAttachments = &colorAttachment,
            PDepthAttachment = &depthAttachment,
            PStencilAttachment = VulkanDynamicRendering.HasStencil(_depthFormat) ? &depthAttachment : null
        };
        var volumetrics = passes.Clouds || passes.Fog;
        if ((volumetrics || passes.OpaqueSnapshot) && msaa)
        {
            // Preserve samples across the pass break. Refraction also needs an opaque resolve.
            if (!passes.OpaqueSnapshot)
                colorAttachment.ResolveMode = ResolveModeFlags.None;
            colorAttachment.StoreOp = AttachmentStoreOp.Store;
            depthAttachment.StoreOp = AttachmentStoreOp.Store;
        }
        _vk!.CmdBeginRendering(_commandBuffer, &rendering);
        SetSceneViewport();
        BindSceneDescriptors();

        var statistics = default(SceneDrawStatistics);
        var batchConstants = view.Scene;
        batchConstants.InstanceEnabled = 1f;
        RecordOpaqueGeometry(instances, in view, in batchConstants, in selection, in passes, in uniforms, ref statistics,
            out var hasTranslucent, out var hasSkinnedTranslucent);
        if (atmosphere is { } sky)
        {
            EnsureSkyPipeline();
            _skyPass.Record(in sky, _light, view.Eye, view.WorldEye, CloudShadowDrift, view.Scene.Projection, _atmosphereTime, rainCloud);
        }
        if (passes.OpaqueSnapshot)
        {
            _vk.CmdEndRendering(_commandBuffer);
            RecordOpaqueSnapshot(in images);
            colorAttachment.LoadOp = depthAttachment.LoadOp = AttachmentLoadOp.Load;
            if (!volumetrics)
                _vk.CmdBeginRendering(_commandBuffer, &rendering);
        }
        if (volumetrics)
        {
            if (!passes.OpaqueSnapshot)
                _vk.CmdEndRendering(_commandBuffer);
            RecordVolumetrics(in passes, in images, colorAttachment.ImageView);
            colorAttachment.LoadOp = depthAttachment.LoadOp = AttachmentLoadOp.Load;
            if (msaa)
            {
                colorAttachment.ResolveMode = ResolveModeFlags.AverageBit;
                colorAttachment.StoreOp = AttachmentStoreOp.DontCare;
                depthAttachment.StoreOp = AttachmentStoreOp.DontCare;
            }
            _vk.CmdBeginRendering(_commandBuffer, &rendering);
            BindSceneDescriptors();
        }
        // Alpha-blended primitives draw last, over opaque geometry and sky, with the same instance ranges.
        if (hasTranslucent)
            RecordTranslucentGeometry(instances, in view, in batchConstants, in selection, in passes, ref statistics);
        if (hasSkinnedTranslucent && selection.SkinnedVisible != 0)
        {
            var unused = false;
            statistics.Draws += RecordSkinnedCommands(batchConstants, translucentPass: true, useDepthEqual: false,
                ref unused, ref statistics.Batches, ref statistics.Triangles);
        }
        if (passes.GpuParticles)
            RecordGpuParticlesPass(passes.FrameSlot, in batchConstants, ref statistics.Draws);
        if (passes.WorldSpaceUI)
        {
            EnsureWorldSpaceUIPipelines();
            _worldSpaceUIPass!.Record(in view.WorldToClip, view.WorldEye, view.Up);
        }
        if (passes.DebugLines)
        {
            EnsureDebugDrawPipelines();
            _debugDrawPass.Record(view.WorldToClip, passes.DebugDepthVertices, passes.DebugOverlayVertices);
        }
        _vk.CmdEndRendering(_commandBuffer);
        _renderGraph.DeclareUsage(images.Hdr, RenderGraphImageUsage.ShaderRead);
        _renderGraph.DeclareUsage(images.ReadableDepth, RenderGraphImageUsage.ShaderRead);
        _renderGraph.FlushBarriers(_vk, _commandBuffer);
        return statistics;
    }

    private void RecordOpaqueGeometry(ReadOnlySpan<ViewportMeshInstance> instances, in FrameView view,
        in SceneConstants batchConstants, in FrameSelection selection, in FramePasses passes, in SceneUniforms uniforms,
        ref SceneDrawStatistics statistics, out bool hasTranslucent, out bool hasSkinnedTranslucent)
    {
        hasTranslucent = false;
        hasSkinnedTranslucent = false;
        var visibleCount = selection.VisibleCount;
        var minimumShader = MinimumOpaqueShader(uniforms.RainWeather.X, _rainCellCount,
            uniforms.SurfaceWetness.X, SpecularLightingEnabled && uniforms.SkyAmbient.W > 0.5f && uniforms.ReflectionCenter.W >= 0f,
            _hasLightProbeVolume);
        if (visibleCount != 0)
        {
            var primaryOpacityContext = _meshInstances is null ? default : selection.OpacityContext;
            statistics.Batches++;
            statistics.Draws += RecordMeshCommands(_geometry!, _meshPrimitives.Span, _meshMaterials.Span,
                instances, _visibleInstances.AsSpan(0, visibleCount), view.Scene, passes.Instanced, 0,
                translucentPass: false, useDepthEqual: passes.DepthPrePass, ref hasTranslucent, ref statistics.Triangles,
                in _meshBounds, _meshInstances is null ? default : _primaryInstanceBounds, grassCardCullRange: null,
                in primaryOpacityContext, selection.PrimaryGpuCommandStart, selection.PrimaryGpuBatchIndex,
                selection.PrimaryGpuCommandCount, minimumShader);
        }
        var firstInstance = passes.Instanced ? visibleCount : 0;
        foreach (var batch in _orderedBatches.AsSpan(0, _orderedBatchCount))
        {
            statistics.Draws += RecordMeshCommands(batch.Geometry!, batch.Primitives.Span, batch.Materials.Span,
                batch.Instances, batch.Selection.AsSpan(0, batch.VisibleCount), batchConstants, passes.InstancingEnabled, firstInstance,
                translucentPass: false, useDepthEqual: passes.DepthPrePass, ref hasTranslucent, ref statistics.Triangles,
                in batch.Bounds, batch.TransformedBounds, CullUnexpandedGrassCards ? batch.GrassCardCullRange : null,
                in selection.OpacityContext, batch.GpuCullCommandIndex, batch.GpuCullBatchIndex, batch.GpuCullCommandCount, minimumShader);
            firstInstance += batch.VisibleCount;
            statistics.Batches++;
        }
        if (selection.SkinnedVisible != 0)
            statistics.Draws += RecordSkinnedCommands(batchConstants, translucentPass: false, useDepthEqual: passes.DepthPrePass,
                ref hasSkinnedTranslucent, ref statistics.Batches, ref statistics.Triangles, minimumShader);
        if (passes.Grass)
            RecordGrassPass(passes.FrameSlot, in batchConstants, ref statistics.Draws);
    }

    private void RecordTranslucentGeometry(ReadOnlySpan<ViewportMeshInstance> instances, in FrameView view,
        in SceneConstants batchConstants, in FrameSelection selection, in FramePasses passes, ref SceneDrawStatistics statistics)
    {
        BindSceneDescriptors();
        var unused = false;
        var visibleCount = selection.VisibleCount;
        // Draw batches back-to-front so overlapping translucent geometry blends in the correct order.
        for (var i = _orderedBatchCount - 1; i >= 0; i--)
        {
            var batch = _orderedBatches[i];
            if (batch.HasBlendMaterial)
            {
                statistics.Draws += RecordMeshCommands(batch.Geometry!, batch.Primitives.Span, batch.Materials.Span,
                    batch.Instances, batch.Selection.AsSpan(0, batch.VisibleCount), batchConstants, passes.InstancingEnabled,
                    batch.PackedFirstInstance, translucentPass: true, useDepthEqual: false, ref unused, ref statistics.Triangles,
                    in batch.Bounds, batch.TransformedBounds, CullUnexpandedGrassCards ? batch.GrassCardCullRange : null,
                    in selection.OpacityContext, reverseInstances: !batch.IsPureTranslucent);
            }
        }
        if (visibleCount != 0)
        {
            var primaryOpacityContext = _meshInstances is null ? default : selection.OpacityContext;
            statistics.Draws += RecordMeshCommands(_geometry!, _meshPrimitives.Span, _meshMaterials.Span,
                instances, _visibleInstances.AsSpan(0, visibleCount), view.Scene, passes.Instanced, 0,
                translucentPass: true, useDepthEqual: false, ref unused, ref statistics.Triangles,
                in _meshBounds, _meshInstances is null ? default : _primaryInstanceBounds, grassCardCullRange: null,
                in primaryOpacityContext, reverseInstances: !_primaryIsPureTranslucent);
        }
    }

    /// <summary>Copies the opaque color and depth for materials that sample the scene behind them. Runs between rendering passes.</summary>
    private void RecordOpaqueSnapshot(in SceneImages images)
    {
        var depthSource = images.ReadableDepth;
        _renderGraph.DeclareUsage(images.Hdr, RenderGraphImageUsage.TransferSrc);
        _renderGraph.DeclareUsage(depthSource, RenderGraphImageUsage.TransferSrc);
        _renderGraph.DeclareUsage(images.SnapshotColor, RenderGraphImageUsage.TransferDst);
        _renderGraph.DeclareUsage(images.SnapshotDepth, RenderGraphImageUsage.TransferDst);
        _renderGraph.FlushBarriers(_vk!, _commandBuffer);
        CopyOpaqueImage(_hdrSceneTarget.HdrColorImage, _hdrSceneTarget.OpaqueColor, ImageAspectFlags.ColorBit);
        CopyOpaqueImage(images.Msaa ? _hdrSceneTarget.ResolvedDepthImage : _depthImage,
            _hdrSceneTarget.OpaqueDepth, ImageAspectFlags.DepthBit);
        _renderGraph.DeclareUsage(images.Hdr, RenderGraphImageUsage.ColorAttachmentWrite);
        _renderGraph.DeclareUsage(depthSource, RenderGraphImageUsage.DepthStencilWrite);
        _renderGraph.DeclareUsage(images.SnapshotColor, RenderGraphImageUsage.ShaderRead);
        _renderGraph.DeclareUsage(images.SnapshotDepth, RenderGraphImageUsage.ShaderRead);
        if (images.Msaa)
        {
            _renderGraph.DeclareUsage(images.MsaaColor, RenderGraphImageUsage.ColorAttachmentWrite);
            _renderGraph.DeclareUsage(images.Depth, RenderGraphImageUsage.DepthStencilWrite);
        }
        _renderGraph.FlushBarriers(_vk!, _commandBuffer);
    }

    /// <summary>
    /// Draws clouds and fog, which need the opaque depth. Translucent geometry blends over them. Runs between rendering passes.
    /// </summary>
    private void RecordVolumetrics(in FramePasses passes, in SceneImages images, ImageView colorView)
    {
        var color = images.Msaa ? images.MsaaColor : images.Hdr;
        _renderGraph.DeclareUsage(images.ReadableDepth, RenderGraphImageUsage.ShaderRead);
        _renderGraph.DeclareUsage(color, RenderGraphImageUsage.ColorAttachmentWrite);
        _renderGraph.FlushBarriers(_vk!, _commandBuffer);
        if (passes.Clouds)
            RecordCloudMarch();
        VulkanDynamicRendering.BeginColorRendering(_vk!, _commandBuffer, colorView, _renderExtent, AttachmentLoadOp.Load);
        SetSceneViewport();
        if (passes.Clouds)
            RecordCloudComposite();
        if (passes.Fog)
            RecordFogComposite();
        _vk!.CmdEndRendering(_commandBuffer);

        _renderGraph.DeclareUsage(images.ReadableDepth, RenderGraphImageUsage.DepthStencilWrite);
        _renderGraph.DeclareUsage(color, RenderGraphImageUsage.ColorAttachmentWrite);
        _renderGraph.FlushBarriers(_vk, _commandBuffer);
    }
}
