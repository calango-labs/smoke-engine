using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Compute-shader implementations of offscreen post-processing stages (TAA resolve, half-res GTAO + contact shadows,
/// and HDR bloom downsample/upsample) writing directly into storage-capable targets before final swapchain composite.
/// </summary>
internal sealed unsafe class VulkanComputePostProcess(IVulkanPassHost host, int maxBloomMips)
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct SsaoComputeConstants
    {
        public Vector4 Projection;
        public Vector4 AoParams;
        public Vector4 InvExtent;
        public Vector4 Contact;
        public Vector4 UvBounds;
        public Vector4 DstBounds;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TaaComputeConstants
    {
        public Vector4 Eye;
        public Vector4 Center;
        public Vector4 PrevEye;
        public Vector4 PrevCenter;
        public Vector4 Projection;
        public Vector4 HistoryFocalAndTexel;
        public Vector4 UvScales;
        public Vector4 DstBounds;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct DofComputeConstants
    {
        public Vector4 Projection;
        public Vector4 DofParams;
        public Vector4 Extents;
    }

    private DescriptorSetLayout _singleSamplerSingleStorageLayout;
    private DescriptorSetLayout _ssaoSsilLayout;
    private DescriptorSetLayout _taaComputeLayout;
    private DescriptorSetLayout _dofComputeLayout;
    private PipelineLayout _ssaoLayout;
    private PipelineLayout _bloomLayout;
    internal RigidMotionTracker Motion { get; } = new();
    internal bool SingleSample { get; set; }
    private Pipeline _readbackPipeline;

    // Only the validation executable embeds this shader variant.
    internal void EnableMotionReadback(System.Reflection.Assembly assembly)
    {
        if (_readbackPipeline.Handle == 0)
            _readbackPipeline = CreateComputePipeline(host.Vk, host.Device, host.PipelineCache, _taaLayout,
                "taa.motion.comp.spv", "motion readback", assembly);
    }
    private GpuBuffer _motionBuffer;
    private PipelineLayout _taaLayout;

    private Pipeline _ssaoPipeline;
    private Pipeline _bloomDownsamplePipeline;
    private Pipeline _bloomUpsamplePipeline;
    private Pipeline _taaPipeline;
    private PipelineLayout _fsrEasuLayout;
    private Pipeline _fsrEasuPipeline;
    private PipelineLayout _dofLayout;
    private Pipeline _dofPipeline;
    private PipelineCache _pipelineCache;
    private string? _shaderOverrideDirectory;
    private Pipeline _motionBlurPipeline;

    internal bool HasMotionBlurPipeline => _motionBlurPipeline.Handle != 0;
    internal bool HasDepthOfFieldPipeline => _dofPipeline.Handle != 0;

    private DescriptorPool _pool;
    private DescriptorSet _ssaoSet;
    private DescriptorSet _bloomDownHdrSet;
    private DescriptorSet _bloomDownDofSet;
    private readonly DescriptorSet[] _bloomDownTaaSets = new DescriptorSet[VulkanTaaTargets.Count];
    private readonly DescriptorSet[] _bloomDownMipSets = new DescriptorSet[maxBloomMips];
    private readonly DescriptorSet[] _bloomUpMipSets = new DescriptorSet[maxBloomMips];
    // 0 and 1 resolve against history image k; 2 and 3 blur resolved image k - 2 into the motion blur image.
    private readonly DescriptorSet[] _taaSets = new DescriptorSet[4];
    private DescriptorSet _fsrEasuHdrSet;
    private DescriptorSet _fsrEasuDofSet;
    private readonly DescriptorSet[] _fsrEasuTaaSets = new DescriptorSet[VulkanTaaTargets.Count];
    private DescriptorSet _dofHdrSet;
    private readonly DescriptorSet[] _dofTaaSets = new DescriptorSet[VulkanTaaTargets.Count];
    private DescriptorImageInfo _cloudDistance;

    /// <summary>Whether the cloud distance given to <see cref="SetCloudDistance"/> belongs to this frame.</summary>
    public bool CloudDistanceActive { get; set; }

    /// <summary>
    /// Gives TAA the distance to the clouds over the sky. Call only when no frame in flight uses the TAA descriptor sets, and before
    /// the view it replaces is destroyed.
    /// </summary>
    public void SetCloudDistance(Sampler sampler, ImageView view, ImageLayout layout)
    {
        _cloudDistance = new DescriptorImageInfo(sampler, view, layout);
        foreach (var set in _taaSets)
            if (set.Handle != 0)
                WriteCloudDistance(set);
    }

    private void WriteCloudDistance(DescriptorSet set)
    {
        var info = _cloudDistance;
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = set,
            DstBinding = 5,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.CombinedImageSampler,
            PImageInfo = &info
        };
        host.Vk.UpdateDescriptorSets(host.Device, 1, &write, 0, null);
    }

    public bool IsReady => _ssaoPipeline.Handle != 0 && _pool.Handle != 0;

    public void CreateLayoutsAndPipelines(PipelineCache pipelineCache, string? shaderOverrideDirectory = null)
    {
        var vk = host.Vk;
        var device = host.Device;
        _pipelineCache = pipelineCache;
        _shaderOverrideDirectory = shaderOverrideDirectory;

        var bindings2 = stackalloc DescriptorSetLayoutBinding[2]
        {
            new DescriptorSetLayoutBinding { Binding = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 1, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }
        };
        var layout2Info = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 2,
            PBindings = bindings2
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &layout2Info, null, out _singleSamplerSingleStorageLayout), "vkCreateDescriptorSetLayout(compute post 2)");

        var bindingsSsao = stackalloc DescriptorSetLayoutBinding[4]
        {
            new DescriptorSetLayoutBinding { Binding = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 1, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 2, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 3, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }
        };
        var layoutSsaoInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 4,
            PBindings = bindingsSsao
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &layoutSsaoInfo, null, out _ssaoSsilLayout), "vkCreateDescriptorSetLayout(compute ssao+ssil)");

        var bindingsTaa = stackalloc DescriptorSetLayoutBinding[6]
        {
            new DescriptorSetLayoutBinding { Binding = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 1, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 2, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 3, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 4, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 5, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }
        };
        var layoutTaaInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 6,
            PBindings = bindingsTaa
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &layoutTaaInfo, null, out _taaComputeLayout), "vkCreateDescriptorSetLayout(compute taa)");

        _ssaoLayout = CreatePipelineLayout(vk, device, _ssaoSsilLayout, (uint)sizeof(SsaoComputeConstants), "compute ssao");
        var bloomPushSize = (uint)Math.Max(sizeof(VulkanPostProcessRecorder.BloomDownsampleConstants), sizeof(VulkanPostProcessRecorder.BloomUpsampleConstants));
        _bloomLayout = CreatePipelineLayout(vk, device, _singleSamplerSingleStorageLayout, bloomPushSize, "compute bloom");
        _taaLayout = CreatePipelineLayout(vk, device, _taaComputeLayout, (uint)sizeof(TaaComputeConstants), "compute taa");

        _ssaoPipeline = CreateComputePipeline(vk, device, pipelineCache, _ssaoLayout, "Smoke.Graphics.Vulkan.Shaders.ssao.comp.spv", "compute ssao", overrideDirectory: shaderOverrideDirectory);
        _bloomDownsamplePipeline = CreateComputePipeline(vk, device, pipelineCache, _bloomLayout, "Smoke.Graphics.Vulkan.Shaders.bloom_downsample.comp.spv", "compute bloom down", overrideDirectory: shaderOverrideDirectory);
        _bloomUpsamplePipeline = CreateComputePipeline(vk, device, pipelineCache, _bloomLayout, "Smoke.Graphics.Vulkan.Shaders.bloom_upsample.comp.spv", "compute bloom up", overrideDirectory: shaderOverrideDirectory);
        _taaPipeline = CreateComputePipeline(vk, device, pipelineCache, _taaLayout, "Smoke.Graphics.Vulkan.Shaders.taa.comp.spv", "compute taa", overrideDirectory: shaderOverrideDirectory);
    }

    public void EnsureMotionBlurPipeline(PipelineCache pipelineCache, string? shaderOverrideDirectory = null)
    {
        if (_motionBlurPipeline.Handle != 0 || _taaLayout.Handle == 0)
            return;
        var cache = pipelineCache.Handle != 0 ? pipelineCache : _pipelineCache;
        var overrides = shaderOverrideDirectory ?? _shaderOverrideDirectory;
        _motionBlurPipeline = CreateComputePipeline(host.Vk, host.Device, cache, _taaLayout,
            "Smoke.Graphics.Vulkan.Shaders.motion_blur.comp.spv", "compute motion blur", overrideDirectory: overrides);
    }

    public void EnsureDepthOfFieldPipeline(PipelineCache pipelineCache, string? shaderOverrideDirectory = null)
    {
        if (_dofPipeline.Handle != 0)
            return;
        var vk = host.Vk;
        var device = host.Device;
        var cache = pipelineCache.Handle != 0 ? pipelineCache : _pipelineCache;
        var overrides = shaderOverrideDirectory ?? _shaderOverrideDirectory;
        if (_dofComputeLayout.Handle == 0)
        {
            var bindingsDof = stackalloc DescriptorSetLayoutBinding[3]
            {
                new DescriptorSetLayoutBinding { Binding = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
                new DescriptorSetLayoutBinding { Binding = 1, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
                new DescriptorSetLayoutBinding { Binding = 2, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }
            };
            var layoutDofInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = 3,
                PBindings = bindingsDof
            };
            VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &layoutDofInfo, null, out _dofComputeLayout), "vkCreateDescriptorSetLayout(compute dof)");
        }
        if (_dofLayout.Handle == 0)
            _dofLayout = CreatePipelineLayout(vk, device, _dofComputeLayout, (uint)sizeof(DofComputeConstants), "compute dof");
        _dofPipeline = CreateComputePipeline(vk, device, cache, _dofLayout,
            "Smoke.Graphics.Vulkan.Shaders.dof.comp.spv", "compute dof", overrideDirectory: overrides);
    }

    public void EnsureFsrEasuPipeline(PipelineCache pipelineCache, string? shaderOverrideDirectory = null)
    {
        if (_fsrEasuPipeline.Handle != 0)
            return;
        var vk = host.Vk;
        var device = host.Device;
        var cache = pipelineCache.Handle != 0 ? pipelineCache : _pipelineCache;
        var overrides = shaderOverrideDirectory ?? _shaderOverrideDirectory;
        _fsrEasuLayout = CreatePipelineLayout(vk, device, _singleSamplerSingleStorageLayout, (uint)sizeof(Vector4), "compute fsr easu");
        _fsrEasuPipeline = CreateComputePipeline(vk, device, cache, _fsrEasuLayout,
            "Smoke.Graphics.Vulkan.Shaders.fsr_easu.comp.spv", "compute fsr easu", overrideDirectory: overrides);
    }

    public void CreateDescriptorSets(
        VulkanPostProcessLayouts layouts,
        VulkanSsaoTargets ssaoTargets,
        VulkanBloomPyramid bloomPyramid,
        VulkanTaaTargets taaTargets,
        ImageView hdrColorView,
        ImageView sceneDepthSampledView,
        ImageView fsrEasuView = default,
        ImageView dofView = default)
    {
        DestroyDescriptorPool();

        var vk = host.Vk;
        var device = host.Device;
        var mipCount = bloomPyramid.MipCount;
        var hasFsr = fsrEasuView.Handle != 0;
        var hasDof = dofView.Handle != 0 && _dofComputeLayout.Handle != 0;
        var dofSetCount = hasDof ? 1 + VulkanTaaTargets.Count : 0;
        var singleSets = 1 + 1 + VulkanTaaTargets.Count + Math.Max(0, mipCount - 1) + Math.Max(0, mipCount - 1)
            + (hasFsr ? 1 + VulkanTaaTargets.Count : 0)
            + (hasDof ? 1 + (hasFsr ? 1 : 0) : 0);
        var totalSets = (uint)(singleSets + _taaSets.Length + dofSetCount);
        // The TAA and motion blur sets have four samplers each; SSAO has an extra sampler/image; DoF has two samplers and one storage image.
        var samplerCount = (uint)(singleSets + 4 * _taaSets.Length + 1 + 2 * dofSetCount);
        var storageCount = (uint)(singleSets + _taaSets.Length + 1 + dofSetCount);

        _motionBuffer.ExcludeFromMeshUsage = true;
        host.CreateBuffer((ulong)(RigidMotionTracker.Capacity * sizeof(Matrix4x4)),
            BufferUsageFlags.TransferDstBit | BufferUsageFlags.StorageBufferBit, MemoryPropertyFlags.DeviceLocalBit, ref _motionBuffer);
        var sizes = stackalloc DescriptorPoolSize[3]
        {
            new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = samplerCount },
            new DescriptorPoolSize { Type = DescriptorType.StorageImage, DescriptorCount = storageCount },
            new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = (uint)_taaSets.Length }
        };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = totalSets,
            PoolSizeCount = 3,
            PPoolSizes = sizes
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorPool(device, &poolInfo, null, out _pool), "vkCreateDescriptorPool(compute post)");

        var linear = layouts.LinearClampSampler;
        var nearest = layouts.NearestClampSampler;

        _ssaoSet = Allocate(_ssaoSsilLayout);
        WriteSsaoSsilSet(_ssaoSet, nearest, linear, sceneDepthSampledView, ssaoTargets.ViewA, hdrColorView, ssaoTargets.ViewB);

        _bloomDownHdrSet = Allocate(_singleSamplerSingleStorageLayout);
        WriteSamplerAndStorage(_bloomDownHdrSet, linear, hdrColorView, bloomPyramid.GetMipView(0));

        for (var k = 0; k < VulkanTaaTargets.Count; k++)
        {
            _bloomDownTaaSets[k] = Allocate(_singleSamplerSingleStorageLayout);
            WriteSamplerAndStorage(_bloomDownTaaSets[k], linear, taaTargets.GetView(k), bloomPyramid.GetMipView(0));
        }

        for (var k = 0; k < _taaSets.Length; k++)
        {
            var source = k % 2;
            var target = k < 2 ? 1 - source : VulkanTaaTargets.MotionBlurIndex;
            _taaSets[k] = Allocate(_taaComputeLayout);
            WriteTaaSet(_taaSets[k], nearest, linear, hdrColorView, taaTargets.GetView(source), sceneDepthSampledView, taaTargets.GetView(target));
            WriteCloudDistance(_taaSets[k]);
        }

        for (var m = 1; m < mipCount; m++)
        {
            _bloomDownMipSets[m] = Allocate(_singleSamplerSingleStorageLayout);
            WriteSamplerAndStorage(_bloomDownMipSets[m], linear, bloomPyramid.GetMipView(m - 1), bloomPyramid.GetMipView(m));
        }

        for (var m = 0; m < mipCount - 1; m++)
        {
            _bloomUpMipSets[m] = Allocate(_singleSamplerSingleStorageLayout);
            WriteSamplerAndStorage(_bloomUpMipSets[m], linear, bloomPyramid.GetMipView(m + 1), bloomPyramid.GetMipView(m));
        }

        if (hasFsr)
        {
            _fsrEasuHdrSet = Allocate(_singleSamplerSingleStorageLayout);
            WriteSamplerAndStorage(_fsrEasuHdrSet, nearest, hdrColorView, fsrEasuView);
            for (var k = 0; k < VulkanTaaTargets.Count; k++)
            {
                _fsrEasuTaaSets[k] = Allocate(_singleSamplerSingleStorageLayout);
                WriteSamplerAndStorage(_fsrEasuTaaSets[k], nearest, taaTargets.GetView(k), fsrEasuView);
            }
        }

        if (hasDof)
        {
            _dofHdrSet = Allocate(_dofComputeLayout);
            WriteDofSet(_dofHdrSet, linear, nearest, hdrColorView, sceneDepthSampledView, dofView);
            for (var k = 0; k < VulkanTaaTargets.Count; k++)
            {
                _dofTaaSets[k] = Allocate(_dofComputeLayout);
                WriteDofSet(_dofTaaSets[k], linear, nearest, taaTargets.GetView(k), sceneDepthSampledView, dofView);
            }
            _bloomDownDofSet = Allocate(_singleSamplerSingleStorageLayout);
            WriteSamplerAndStorage(_bloomDownDofSet, linear, dofView, bloomPyramid.GetMipView(0));
            if (hasFsr)
            {
                _fsrEasuDofSet = Allocate(_singleSamplerSingleStorageLayout);
                WriteSamplerAndStorage(_fsrEasuDofSet, nearest, dofView, fsrEasuView);
            }
        }
    }

    public int RecordOffscreenPasses(
        CommandBuffer cmd,
        Extent2D renderExtent,
        Extent2D maxRenderExtent,
        Extent2D halfExtent,
        Extent2D maxHalfExtent,
        in VulkanPostProcessRecorder.RecordContext ctx,
        VulkanSsaoTargets ssaoTargets,
        VulkanBloomPyramid bloomPyramid,
        VulkanTaaTargets taaTargets,
        Image sceneDepthImage,
        Image hdrColorImage,
        bool runFsrEasu,
        Image fsrEasuImage,
        Extent2D outputExtent,
        Image dofImage,
        out bool fsrEasuActive,
        out bool dofActive)
    {
        fsrEasuActive = false;
        dofActive = false;
        var vk = host.Vk;
        var sceneUvScale = new Vector2(
            (float)renderExtent.Width / Math.Max(1u, maxRenderExtent.Width),
            (float)renderExtent.Height / Math.Max(1u, maxRenderExtent.Height));

        var atmo = ctx.Atmosphere.GetValueOrDefault();
        var postEnabled = ctx.PostProcessingEnabled && ctx.Atmosphere.HasValue;
        var aoStrength = postEnabled && ctx.AmbientOcclusionEnabled ? atmo.AmbientOcclusionStrength : 0f;
        var aoActive = aoStrength > 1e-4f;
        var contactActive = postEnabled && ctx.Contact.W > 0f;
        var backdropBlur = postEnabled ? Math.Clamp(ctx.BackdropBlur, 0f, 1f) : 0f;
        var blurActive = backdropBlur > 1e-3f;
        var bloomIntensity = postEnabled && ctx.BloomEnabled && !blurActive ? atmo.BloomIntensity : 0f;
        var bloomActive = bloomIntensity > 1e-4f;
        var fsrReady = runFsrEasu && _fsrEasuPipeline.Handle != 0 && fsrEasuImage.Handle != 0 && _fsrEasuHdrSet.Handle != 0;
        var dofReady = ctx.DepthOfField.Enabled && _dofPipeline.Handle != 0 && dofImage.Handle != 0 && _dofHdrSet.Handle != 0;
        var motionBlurReady = ctx.MotionBlurShutter > 0f && _motionBlurPipeline.Handle != 0 && _readbackPipeline.Handle == 0;

        var schedule = PostProcessScheduler.Plan(new PostProcessScheduleInput(
            PostProcessingEnabled: ctx.PostProcessingEnabled,
            HasAtmosphere: ctx.Atmosphere.HasValue,
            TaaActive: ctx.Taa.Active,
            TaaHistoryValid: ctx.Taa.Constants.Center.W > 0f,
            SingleSample: SingleSample,
            MotionBlurRequested: motionBlurReady,
            DepthOfFieldRequested: dofReady,
            AmbientOcclusionActive: aoActive,
            ContactShadowsActive: contactActive,
            BloomActive: bloomActive,
            BackdropBlurActive: blurActive,
            FsrEasuReady: fsrReady));

        if (!schedule.AnyOffscreenPass)
            return -1;

        // Ensure scene color/depth attachment writes from graphics pass are visible to compute shader stages.
        VulkanDynamicRendering.MemoryBarrier2(
            vk,
            cmd,
            PipelineStageFlags2.ColorAttachmentOutputBit | PipelineStageFlags2.LateFragmentTestsBit,
            AccessFlags2.ColorAttachmentWriteBit | AccessFlags2.DepthStencilAttachmentWriteBit,
            PipelineStageFlags2.ComputeShaderBit,
            AccessFlags2.ShaderReadBit);
        _ = sceneDepthImage;
        _ = hdrColorImage;

        var taaOut = -1;
        if (schedule.RunTaa)
        {
            var transforms = SingleSample ? Motion.Transforms : default;
            if (!transforms.IsEmpty)
            {
                VulkanDynamicRendering.MemoryBarrier2(vk, cmd,
                    PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.TransferBit,
                    AccessFlags2.ShaderReadBit | AccessFlags2.TransferWriteBit,
                    PipelineStageFlags2.TransferBit, AccessFlags2.TransferWriteBit);
                fixed (Matrix4x4* data = transforms)
                    vk.CmdUpdateBuffer(cmd, _motionBuffer.Handle, 0, (ulong)(transforms.Length * sizeof(Matrix4x4)), data);
                VulkanDynamicRendering.MemoryBarrier2(vk, cmd,
                    PipelineStageFlags2.TransferBit, AccessFlags2.TransferWriteBit,
                    PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderReadBit);
            }
            var source = ctx.Taa.Source;
            var target = ctx.Taa.Target;
            var dstImg = taaTargets.GetImage(target);
            TransitionColorToGeneral(vk, cmd, dstImg, 0, 1, readModifyWrite: false);

            vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _readbackPipeline.Handle != 0 ? _readbackPipeline : _taaPipeline);
            var taaSet = _taaSets[source];
            vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _taaLayout, 0, 1, &taaSet, 0, null);
            var taaConst = new TaaComputeConstants
            {
                Eye = ctx.Taa.Constants.Eye,
                Center = ctx.Taa.Constants.Center,
                PrevEye = ctx.Taa.Constants.PrevEye,
                PrevCenter = ctx.Taa.Constants.PrevCenter,
                Projection = ctx.Taa.Constants.Projection,
                HistoryFocalAndTexel = ctx.Taa.Constants.HistoryFocalAndTexel,
                UvScales = ctx.Taa.Constants.UvScales,
                DstBounds = new Vector4(renderExtent.Width, renderExtent.Height, transforms.Length,
                    (SingleSample ? 1f : 0f) + (CloudDistanceActive ? 2f : 0f))
            };
            vk.CmdPushConstants(cmd, _taaLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(TaaComputeConstants), &taaConst);
            vk.CmdDispatch(cmd, (renderExtent.Width + 7u) / 8u, (renderExtent.Height + 7u) / 8u, 1);

            TransitionGeneralToShaderRead(vk, cmd, dstImg, 0, 1, PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.FragmentShaderBit);
            taaOut = target;

            // The history stays sharp: the blur writes a copy that only bloom and the composite read. Menus blur the scene themselves.
            if (schedule.RunMotionBlur)
            {
                var blurred = taaTargets.GetImage(VulkanTaaTargets.MotionBlurIndex);
                TransitionColorToGeneral(vk, cmd, blurred, 0, 1, readModifyWrite: false);
                vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _motionBlurPipeline);
                var blurSet = _taaSets[2 + target];
                vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _taaLayout, 0, 1, &blurSet, 0, null);
                taaConst.PrevCenter.W = ctx.MotionBlurShutter;
                taaConst.UvScales.Z = ctx.MotionBlur.MaxVelocityFraction > 0f ? ctx.MotionBlur.MaxVelocityFraction : 0.045f;
                taaConst.UvScales.W = ctx.MotionBlur.SampleCount >= MotionBlurSettings.MinSampleCount ? ctx.MotionBlur.SampleCount : 10f;
                vk.CmdPushConstants(cmd, _taaLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(TaaComputeConstants), &taaConst);
                vk.CmdDispatch(cmd, (renderExtent.Width + 7u) / 8u, (renderExtent.Height + 7u) / 8u, 1);
                TransitionGeneralToShaderRead(vk, cmd, blurred, 0, 1, PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.FragmentShaderBit);
                taaOut = VulkanTaaTargets.MotionBlurIndex;
            }
        }

        if (schedule.RunDepthOfField)
        {
            TransitionColorToGeneral(vk, cmd, dofImage, 0, 1, readModifyWrite: false);
            vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _dofPipeline);
            var dofSet = taaOut >= 0 ? _dofTaaSets[taaOut] : _dofHdrSet;
            vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _dofLayout, 0, 1, &dofSet, 0, null);
            var dofConst = new DofComputeConstants
            {
                Projection = ctx.Projection,
                DofParams = new Vector4(
                    ctx.DepthOfField.FocusDistance * ctx.ModelScale,
                    ctx.DepthOfField.FocalRange * ctx.ModelScale,
                    ctx.DepthOfField.MaxBlurRadiusPixels,
                    ctx.DepthOfField.NearFieldScale),
                Extents = new Vector4(renderExtent.Width, renderExtent.Height, sceneUvScale.X, sceneUvScale.Y)
            };
            vk.CmdPushConstants(cmd, _dofLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(DofComputeConstants), &dofConst);
            vk.CmdDispatch(cmd, (renderExtent.Width + 7u) / 8u, (renderExtent.Height + 7u) / 8u, 1);
            TransitionGeneralToShaderRead(vk, cmd, dofImage, 0, 1, PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.FragmentShaderBit);
            dofActive = true;
        }

        if (schedule.RunSsao)
        {
            TransitionColorToGeneral(vk, cmd, ssaoTargets.ImageA, 0, 1, readModifyWrite: false);
            TransitionColorToGeneral(vk, cmd, ssaoTargets.ImageB, 0, 1, readModifyWrite: false);

            vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _ssaoPipeline);
            var ssaoSet = _ssaoSet;
            vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _ssaoLayout, 0, 1, &ssaoSet, 0, null);
            var ssaoConst = new SsaoComputeConstants
            {
                Projection = ctx.Projection,
                AoParams = new Vector4(atmo.AmbientOcclusionRadius * ctx.ModelScale, 0.025f, aoStrength, ctx.FarPlane),
                InvExtent = new Vector4(1f / halfExtent.Width, 1f / halfExtent.Height, 1f / renderExtent.Width, 1f / renderExtent.Height),
                Contact = ctx.Contact,
                UvBounds = new Vector4(sceneUvScale.X, sceneUvScale.Y, renderExtent.Width, renderExtent.Height),
                DstBounds = new Vector4(halfExtent.Width, halfExtent.Height, 0f, 0f)
            };
            vk.CmdPushConstants(cmd, _ssaoLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(SsaoComputeConstants), &ssaoConst);
            vk.CmdDispatch(cmd, (halfExtent.Width + 7u) / 8u, (halfExtent.Height + 7u) / 8u, 1);

            TransitionGeneralToShaderRead(vk, cmd, ssaoTargets.ImageA, 0, 1, PipelineStageFlags2.FragmentShaderBit);
            TransitionGeneralToShaderRead(vk, cmd, ssaoTargets.ImageB, 0, 1, PipelineStageFlags2.FragmentShaderBit);
        }

        var bloomMipCount = bloomPyramid.MipCount;
        if (schedule.RunBloomOrBackdrop)
        {
            var threshold = atmo.BloomThreshold;
            var knee = threshold * 0.5f;
            vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _bloomDownsamplePipeline);
            for (var m = 0; m < bloomMipCount; m++)
            {
                var mipAllocExtent = bloomPyramid.GetMipExtent(m);
                var mipActiveExtent = new Extent2D(
                    Math.Clamp(halfExtent.Width >> m, 1u, mipAllocExtent.Width),
                    Math.Clamp(halfExtent.Height >> m, 1u, mipAllocExtent.Height));
                var srcAllocExtent = m == 0 ? maxRenderExtent : bloomPyramid.GetMipExtent(m - 1);
                var srcActiveExtent = m == 0
                    ? renderExtent
                    : new Extent2D(Math.Clamp(halfExtent.Width >> (m - 1), 1u, srcAllocExtent.Width), Math.Clamp(halfExtent.Height >> (m - 1), 1u, srcAllocExtent.Height));
                var srcUvScale = new Vector2(
                    (float)srcActiveExtent.Width / Math.Max(1u, srcAllocExtent.Width),
                    (float)srcActiveExtent.Height / Math.Max(1u, srcAllocExtent.Height));

                TransitionColorToGeneral(vk, cmd, bloomPyramid.Image, (uint)m, 1, readModifyWrite: false);
                var srcSet = m == 0
                    ? (dofActive ? _bloomDownDofSet : (taaOut >= 0 ? _bloomDownTaaSets[taaOut] : _bloomDownHdrSet))
                    : _bloomDownMipSets[m];
                vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _bloomLayout, 0, 1, &srcSet, 0, null);
                var downConst = new VulkanPostProcessRecorder.BloomDownsampleConstants
                {
                    TexelAndFlags = new Vector4(1f / srcAllocExtent.Width, 1f / srcAllocExtent.Height, m == 0 && !blurActive ? 1f : 0f, 12.0f),
                    ThresholdParams = new Vector4(threshold, knee, 0f, 0f),
                    UvBounds = new Vector4(srcUvScale.X, srcUvScale.Y, mipActiveExtent.Width, mipActiveExtent.Height)
                };
                vk.CmdPushConstants(cmd, _bloomLayout, ShaderStageFlags.ComputeBit, 0,
                    (uint)sizeof(VulkanPostProcessRecorder.BloomDownsampleConstants), &downConst);
                vk.CmdDispatch(cmd, (mipActiveExtent.Width + 7u) / 8u, (mipActiveExtent.Height + 7u) / 8u, 1);

                TransitionGeneralToShaderRead(vk, cmd, bloomPyramid.Image, (uint)m, 1, PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.FragmentShaderBit);
            }

            vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _bloomUpsamplePipeline);
            for (var m = bloomMipCount - 2; m >= 0; m--)
            {
                var mipAllocExtent = bloomPyramid.GetMipExtent(m);
                var mipActiveExtent = new Extent2D(
                    Math.Clamp(halfExtent.Width >> m, 1u, mipAllocExtent.Width),
                    Math.Clamp(halfExtent.Height >> m, 1u, mipAllocExtent.Height));
                var srcAllocExtent = bloomPyramid.GetMipExtent(m + 1);
                var srcActiveExtent = new Extent2D(
                    Math.Clamp(halfExtent.Width >> (m + 1), 1u, srcAllocExtent.Width),
                    Math.Clamp(halfExtent.Height >> (m + 1), 1u, srcAllocExtent.Height));
                var srcUvScale = new Vector2(
                    (float)srcActiveExtent.Width / Math.Max(1u, srcAllocExtent.Width),
                    (float)srcActiveExtent.Height / Math.Max(1u, srcAllocExtent.Height));

                TransitionColorToGeneral(vk, cmd, bloomPyramid.Image, (uint)m, 1, readModifyWrite: true);
                var upSet = _bloomUpMipSets[m];
                vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _bloomLayout, 0, 1, &upSet, 0, null);
                var filterRadius = blurActive ? 3.5f : 1.25f;
                var upConst = new VulkanPostProcessRecorder.BloomUpsampleConstants
                {
                    Params = new Vector4(
                        filterRadius / mipActiveExtent.Width * srcUvScale.X,
                        filterRadius / mipActiveExtent.Height * srcUvScale.Y,
                        blurActive ? 3f : 1.0f,
                        0f),
                    UvBounds = new Vector4(srcUvScale.X, srcUvScale.Y, mipActiveExtent.Width, mipActiveExtent.Height)
                };
                vk.CmdPushConstants(cmd, _bloomLayout, ShaderStageFlags.ComputeBit, 0,
                    (uint)sizeof(VulkanPostProcessRecorder.BloomUpsampleConstants), &upConst);
                vk.CmdDispatch(cmd, (mipActiveExtent.Width + 7u) / 8u, (mipActiveExtent.Height + 7u) / 8u, 1);

                TransitionGeneralToShaderRead(vk, cmd, bloomPyramid.Image, (uint)m, 1, PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.FragmentShaderBit);
            }
        }

        if (schedule.RunFsrEasu)
        {
            TransitionColorToGeneral(vk, cmd, fsrEasuImage, 0, 1, readModifyWrite: false);
            vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _fsrEasuPipeline);
            var fsrSet = dofActive ? _fsrEasuDofSet : (taaOut >= 0 ? _fsrEasuTaaSets[taaOut] : _fsrEasuHdrSet);
            vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _fsrEasuLayout, 0, 1, &fsrSet, 0, null);
            var extents = new Vector4(renderExtent.Width, renderExtent.Height, outputExtent.Width, outputExtent.Height);
            vk.CmdPushConstants(cmd, _fsrEasuLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(Vector4), &extents);
            vk.CmdDispatch(cmd, (outputExtent.Width + 7u) / 8u, (outputExtent.Height + 7u) / 8u, 1);
            TransitionGeneralToShaderRead(vk, cmd, fsrEasuImage, 0, 1, PipelineStageFlags2.FragmentShaderBit);
            fsrEasuActive = true;
        }

        return taaOut;
    }

    public void DestroyDescriptorPool() => DetachDescriptorPool().Dispose();

    /// <summary>Takes the descriptor sets and their motion buffer out of use. Dispose the result once submitted frames have completed.</summary>
    public IDisposable DetachDescriptorPool()
    {
        var retired = new RetiredDescriptors(host, _pool, _motionBuffer);
        _pool = default;
        // The sets went with the pool.
        Array.Clear(_taaSets);
        _bloomDownDofSet = default;
        _fsrEasuHdrSet = default;
        _fsrEasuDofSet = default;
        Array.Clear(_fsrEasuTaaSets);
        _dofHdrSet = default;
        Array.Clear(_dofTaaSets);
        _motionBuffer = default;
        return retired;
    }

    private sealed class RetiredDescriptors(IVulkanPassHost host, DescriptorPool pool, GpuBuffer motionBuffer) : IDisposable
    {
        public void Dispose()
        {
            if (pool.Handle != 0)
                host.Vk.DestroyDescriptorPool(host.Device, pool, null);
            if (motionBuffer.Handle.Handle != 0)
                host.DestroyBuffer(motionBuffer);
            pool = default;
            motionBuffer = default;
        }
    }

    public void DestroyAll()
    {
        DestroyDescriptorPool();
        var vk = host.Vk;
        var device = host.Device;
        if (_ssaoPipeline.Handle != 0) vk.DestroyPipeline(device, _ssaoPipeline, null);
        if (_bloomDownsamplePipeline.Handle != 0) vk.DestroyPipeline(device, _bloomDownsamplePipeline, null);
        if (_bloomUpsamplePipeline.Handle != 0) vk.DestroyPipeline(device, _bloomUpsamplePipeline, null);
        if (_readbackPipeline.Handle != 0) vk.DestroyPipeline(device, _readbackPipeline, null);
        _readbackPipeline = default;
        if (_taaPipeline.Handle != 0) vk.DestroyPipeline(device, _taaPipeline, null);
        if (_fsrEasuPipeline.Handle != 0) vk.DestroyPipeline(device, _fsrEasuPipeline, null);
        if (_dofPipeline.Handle != 0) vk.DestroyPipeline(device, _dofPipeline, null);
        if (_motionBlurPipeline.Handle != 0) vk.DestroyPipeline(device, _motionBlurPipeline, null);
        _motionBlurPipeline = default;
        if (_ssaoLayout.Handle != 0) vk.DestroyPipelineLayout(device, _ssaoLayout, null);
        if (_bloomLayout.Handle != 0) vk.DestroyPipelineLayout(device, _bloomLayout, null);
        if (_taaLayout.Handle != 0) vk.DestroyPipelineLayout(device, _taaLayout, null);
        if (_fsrEasuLayout.Handle != 0) vk.DestroyPipelineLayout(device, _fsrEasuLayout, null);
        if (_dofLayout.Handle != 0) vk.DestroyPipelineLayout(device, _dofLayout, null);
        if (_singleSamplerSingleStorageLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _singleSamplerSingleStorageLayout, null);
        if (_ssaoSsilLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _ssaoSsilLayout, null);
        if (_taaComputeLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _taaComputeLayout, null);
        if (_dofComputeLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _dofComputeLayout, null);
        _ssaoPipeline = default;
        _bloomDownsamplePipeline = default;
        _bloomUpsamplePipeline = default;
        _taaPipeline = default;
        _fsrEasuPipeline = default;
        _dofPipeline = default;
        _ssaoLayout = default;
        _bloomLayout = default;
        _taaLayout = default;
        _fsrEasuLayout = default;
        _dofLayout = default;
        _singleSamplerSingleStorageLayout = default;
        _ssaoSsilLayout = default;
        _taaComputeLayout = default;
        _dofComputeLayout = default;
    }

    private static PipelineLayout CreatePipelineLayout(Vk vk, Device device, DescriptorSetLayout setLayout, uint pushBytes, string name)
    {
        var range = new PushConstantRange { StageFlags = ShaderStageFlags.ComputeBit, Offset = 0, Size = pushBytes };
        var info = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &range
        };
        VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(device, &info, null, out var layout), $"vkCreatePipelineLayout({name})");
        return layout;
    }

    private static Pipeline CreateComputePipeline(Vk vk, Device device, PipelineCache cache, PipelineLayout layout, string shaderResource, string name, System.Reflection.Assembly? assembly = null, string? overrideDirectory = null)
    {
        var module = VulkanShaderLoader.CreateModule(vk, device, shaderResource, assembly, overrideDirectory);
        try
        {
            byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var info = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Layout = layout,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entry
                }
            };
            VulkanResult.EnsureSuccess(vk.CreateComputePipelines(device, cache, 1, &info, null, out var pipeline), $"vkCreateComputePipelines({name})");
            return pipeline;
        }
        finally
        {
            vk.DestroyShaderModule(device, module, null);
        }
    }

    private DescriptorSet Allocate(DescriptorSetLayout layout)
    {
        var alloc = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = 1,
            PSetLayouts = &layout
        };
        VulkanResult.EnsureSuccess(host.Vk.AllocateDescriptorSets(host.Device, &alloc, out var set), "vkAllocateDescriptorSets(compute post)");
        return set;
    }

    private void WriteSamplerAndStorage(DescriptorSet set, Sampler sampler, ImageView readView, ImageView storageView)
    {
        var readInfo = new DescriptorImageInfo { Sampler = sampler, ImageView = readView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        var writeInfo = new DescriptorImageInfo { ImageView = storageView, ImageLayout = ImageLayout.General };
        var writes = stackalloc WriteDescriptorSet[2]
        {
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &readInfo },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &writeInfo }
        };
        host.Vk.UpdateDescriptorSets(host.Device, 2, writes, 0, null);
    }

    private void WriteSsaoSsilSet(DescriptorSet set, Sampler nearest, Sampler linear, ImageView depthView, ImageView aoStorageView, ImageView hdrColorView, ImageView ssilStorageView)
    {
        var infos = stackalloc DescriptorImageInfo[4]
        {
            new DescriptorImageInfo { Sampler = nearest, ImageView = depthView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal },
            new DescriptorImageInfo { ImageView = aoStorageView, ImageLayout = ImageLayout.General },
            new DescriptorImageInfo { Sampler = linear, ImageView = hdrColorView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal },
            new DescriptorImageInfo { ImageView = ssilStorageView, ImageLayout = ImageLayout.General }
        };
        var writes = stackalloc WriteDescriptorSet[4]
        {
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &infos[0] },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &infos[1] },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 2, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &infos[2] },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 3, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &infos[3] }
        };
        host.Vk.UpdateDescriptorSets(host.Device, 4, writes, 0, null);
    }

    private void WriteTaaSet(DescriptorSet set, Sampler nearest, Sampler linear, ImageView currView, ImageView histView, ImageView depthView, ImageView dstView)
    {
        var infos = stackalloc DescriptorImageInfo[4]
        {
            new DescriptorImageInfo { Sampler = nearest, ImageView = currView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal },
            new DescriptorImageInfo { Sampler = linear, ImageView = histView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal },
            new DescriptorImageInfo { Sampler = nearest, ImageView = depthView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal },
            new DescriptorImageInfo { ImageView = dstView, ImageLayout = ImageLayout.General }
        };
        var buffer = new DescriptorBufferInfo { Buffer = _motionBuffer.Handle, Range = Vk.WholeSize };
        var writes = stackalloc WriteDescriptorSet[5]
        {
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &infos[0] },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &infos[1] },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 2, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &infos[2] },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 3, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &infos[3] },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 4, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &buffer }
        };
        host.Vk.UpdateDescriptorSets(host.Device, 5, writes, 0, null);
    }

    private void WriteDofSet(DescriptorSet set, Sampler linear, Sampler nearest, ImageView srcView, ImageView depthView, ImageView dstView)
    {
        var infos = stackalloc DescriptorImageInfo[3]
        {
            new DescriptorImageInfo { Sampler = linear, ImageView = srcView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal },
            new DescriptorImageInfo { Sampler = nearest, ImageView = depthView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal },
            new DescriptorImageInfo { ImageView = dstView, ImageLayout = ImageLayout.General }
        };
        var writes = stackalloc WriteDescriptorSet[3]
        {
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &infos[0] },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &infos[1] },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 2, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &infos[2] }
        };
        host.Vk.UpdateDescriptorSets(host.Device, 3, writes, 0, null);
    }

    private static void TransitionColorToGeneral(Vk vk, CommandBuffer cmd, Image image, uint baseMip, uint mipCount, bool readModifyWrite) =>
        VulkanDynamicRendering.TransitionImageLayout2(
            vk, cmd, image, ImageAspectFlags.ColorBit,
            ImageLayout.ShaderReadOnlyOptimal, ImageLayout.General,
            PipelineStageFlags2.FragmentShaderBit | PipelineStageFlags2.ComputeShaderBit,
            PipelineStageFlags2.ComputeShaderBit,
            AccessFlags2.ShaderReadBit,
            readModifyWrite ? (AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit) : AccessFlags2.ShaderWriteBit,
            baseMip, mipCount);

    private static void TransitionGeneralToShaderRead(Vk vk, CommandBuffer cmd, Image image, uint baseMip, uint mipCount, PipelineStageFlags2 dstStage) =>
        VulkanDynamicRendering.TransitionImageLayout2(
            vk, cmd, image, ImageAspectFlags.ColorBit,
            ImageLayout.General, ImageLayout.ShaderReadOnlyOptimal,
            PipelineStageFlags2.ComputeShaderBit,
            dstStage,
            AccessFlags2.ShaderWriteBit,
            AccessFlags2.ShaderReadBit,
            baseMip, mipCount);
}
