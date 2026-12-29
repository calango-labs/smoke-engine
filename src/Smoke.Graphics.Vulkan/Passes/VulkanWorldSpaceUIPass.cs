using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Pay-for-play 3D diegetic MSDF UI pass rendering <see cref="WorldSpaceUISurface"/> quads inside the HDR scene pass.
/// Reuses the MSDF font, image, and sprite-atlas descriptor set owned by <see cref="VulkanUIMsdfPass"/> and allocates
/// pipelines and vertex buffers lazily only when non-empty world-space UI surfaces are submitted.
/// </summary>
internal sealed unsafe class VulkanWorldSpaceUIPass(
    IVulkanPassHost host,
    VulkanUIMsdfPass uiMsdfPass,
    int maxFramesInFlight)
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct WorldUIPushConstants
    {
        public Matrix4x4 PixelToClip;
        public Vector4 ColorScale;
    }

    private readonly record struct SurfaceDraw(int SurfaceIndex, uint FirstInstance, uint InstanceCount);

    private WorldSpaceUISurface[] _surfaces = [];
    private int _surfaceCount;
    private SurfaceDraw[] _draws = [];
    private int _drawCount;

    private VulkanUIMsdfPass.GpuUIQuad[] _stagingQuads = [];
    private readonly GpuBuffer[] _quadBuffers = new GpuBuffer[maxFramesInFlight];
    private readonly ulong[] _quadBufferCapacities = new ulong[maxFramesInFlight];

    private PipelineLayout _pipelineLayout;
    private DescriptorSet _descriptorSet;
    private Pipeline _depthTestedPipeline;
    private Pipeline _overlayPipeline;

    public bool HasSurfaces => _surfaceCount > 0;
    public bool IsPipelineCreated => _depthTestedPipeline.Handle != 0 && _overlayPipeline.Handle != 0;

    public void SetSurfaces(ReadOnlySpan<WorldSpaceUISurface> surfaces)
    {
        // Release draw lists for removed surfaces, including when the UI is hidden.
        if (surfaces.Length < _surfaceCount)
            _surfaces.AsSpan(surfaces.Length, _surfaceCount - surfaces.Length).Clear();

        if (_surfaces.Length < surfaces.Length)
            _surfaces = new WorldSpaceUISurface[Math.Max(surfaces.Length, _surfaces.Length * 2)];
        surfaces.CopyTo(_surfaces);
        _surfaceCount = surfaces.Length;
    }

    public uint Prepare()
    {
        _drawCount = 0;
        if (_surfaceCount == 0)
            return 0;

        var totalQuads = 0;
        var activeSurfaces = 0;
        for (var i = 0; i < _surfaceCount; i++)
        {
            if (_surfaces[i].DrawList is { } list)
            {
                var count = list.PanelCount + list.GlyphCount;
                if (count > 0)
                {
                    totalQuads += count;
                    activeSurfaces++;
                }
            }
        }

        if (totalQuads == 0)
            return 0;

        uiMsdfPass.EnsureAtlasDescriptorsReady(out var setLayout, out _descriptorSet);
        EnsurePipelineLayout(setLayout);

        if (_stagingQuads.Length < totalQuads)
            _stagingQuads = new VulkanUIMsdfPass.GpuUIQuad[Math.Max(totalQuads, Math.Max(256, _stagingQuads.Length * 2))];
        if (_draws.Length < activeSurfaces)
            _draws = new SurfaceDraw[Math.Max(activeSurfaces, Math.Max(8, _draws.Length * 2))];

        var offsetQuads = 0;
        for (var i = 0; i < _surfaceCount; i++)
        {
            if (_surfaces[i].DrawList is not { } list)
                continue;
            var count = list.PanelCount + list.GlyphCount;
            if (count == 0)
                continue;

            VulkanUIMsdfPass.PackDrawListQuads(list, _stagingQuads.AsSpan(offsetQuads, count));
            _draws[_drawCount++] = new SurfaceDraw(i, (uint)offsetQuads, (uint)count);
            offsetQuads += count;
        }

        var slot = host.FrameIndex;
        var byteSpan = MemoryMarshal.AsBytes(_stagingQuads.AsSpan(0, totalQuads));
        if ((ulong)byteSpan.Length > _quadBufferCapacities[slot])
        {
            host.DestroyBuffer(in _quadBuffers[slot]);
            _quadBuffers[slot] = new GpuBuffer { ExcludeFromMeshUsage = true };
            var newCapacity = Math.Max(
                (ulong)byteSpan.Length,
                Math.Max(_quadBufferCapacities[slot] * 2, 256UL * (ulong)sizeof(VulkanUIMsdfPass.GpuUIQuad)));
            _quadBufferCapacities[slot] = 0;
            host.CreateBuffer(
                newCapacity,
                BufferUsageFlags.VertexBufferBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
                ref _quadBuffers[slot]);
            _quadBufferCapacities[slot] = newCapacity;
        }

        host.WriteHostBuffer(_quadBuffers[slot].Memory, byteSpan);
        return (uint)totalQuads;
    }

    public void CreatePipelines(Format colorFormat, Format depthFormat, SampleCountFlags msaaSamples)
    {
        if (IsPipelineCreated || _pipelineLayout.Handle == 0)
            return;

        var vk = host.Vk;
        var device = host.Device;
        var vert = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.msdf_ui_world.vert.spv");
        ShaderModule frag = default;
        try
        {
            frag = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.msdf_ui.frag.spv");
            byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var stages = stackalloc PipelineShaderStageCreateInfo[2];
            stages[0] = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.VertexBit,
                Module = vert,
                PName = entry
            };
            stages[1] = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.FragmentBit,
                Module = frag,
                PName = entry
            };

            var binding = new VertexInputBindingDescription
            {
                Binding = 0,
                Stride = (uint)sizeof(VulkanUIMsdfPass.GpuUIQuad),
                InputRate = VertexInputRate.Instance
            };
            var attributes = stackalloc VertexInputAttributeDescription[5];
            for (uint a = 0; a < 5; a++)
            {
                attributes[a] = new VertexInputAttributeDescription
                {
                    Location = a,
                    Binding = 0,
                    Format = Format.R32G32B32A32Sfloat,
                    Offset = a * (uint)sizeof(Vector4)
                };
            }

            var vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
                VertexBindingDescriptionCount = 1,
                PVertexBindingDescriptions = &binding,
                VertexAttributeDescriptionCount = 5,
                PVertexAttributeDescriptions = attributes
            };
            var assembly = new PipelineInputAssemblyStateCreateInfo
            {
                SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                Topology = PrimitiveTopology.TriangleList
            };
            var viewportState = new PipelineViewportStateCreateInfo
            {
                SType = StructureType.PipelineViewportStateCreateInfo,
                ViewportCount = 1,
                ScissorCount = 1
            };
            var rasterization = new PipelineRasterizationStateCreateInfo
            {
                SType = StructureType.PipelineRasterizationStateCreateInfo,
                PolygonMode = PolygonMode.Fill,
                CullMode = CullModeFlags.None,
                FrontFace = FrontFace.CounterClockwise,
                LineWidth = 1f
            };
            var multisampling = new PipelineMultisampleStateCreateInfo
            {
                SType = StructureType.PipelineMultisampleStateCreateInfo,
                RasterizationSamples = msaaSamples
            };
            var blendAttachment = new PipelineColorBlendAttachmentState
            {
                BlendEnable = true,
                SrcColorBlendFactor = BlendFactor.SrcAlpha,
                DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha,
                ColorBlendOp = BlendOp.Add,
                SrcAlphaBlendFactor = BlendFactor.One,
                DstAlphaBlendFactor = BlendFactor.OneMinusSrcAlpha,
                AlphaBlendOp = BlendOp.Add,
                ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit
            };
            var blend = new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = 1,
                PAttachments = &blendAttachment
            };
            var dynamicStates = stackalloc DynamicState[3]
            {
                DynamicState.Viewport,
                DynamicState.Scissor,
                DynamicState.CullMode
            };
            var dynamicState = new PipelineDynamicStateCreateInfo
            {
                SType = StructureType.PipelineDynamicStateCreateInfo,
                DynamicStateCount = 3,
                PDynamicStates = dynamicStates
            };
            var renderingInfo = new PipelineRenderingCreateInfo
            {
                SType = StructureType.PipelineRenderingCreateInfo,
                ColorAttachmentCount = 1,
                PColorAttachmentFormats = &colorFormat,
                DepthAttachmentFormat = depthFormat,
                StencilAttachmentFormat = VulkanDynamicRendering.GetStencilFormat(depthFormat)
            };

            var depthTested = new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = true,
                DepthWriteEnable = false,
                DepthCompareOp = CompareOp.LessOrEqual
            };
            var overlayDepth = new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = false,
                DepthWriteEnable = false
            };

            var info = new GraphicsPipelineCreateInfo
            {
                SType = StructureType.GraphicsPipelineCreateInfo,
                PNext = &renderingInfo,
                StageCount = 2,
                PStages = stages,
                PVertexInputState = &vertexInput,
                PInputAssemblyState = &assembly,
                PViewportState = &viewportState,
                PRasterizationState = &rasterization,
                PMultisampleState = &multisampling,
                PColorBlendState = &blend,
                PDynamicState = &dynamicState,
                Layout = _pipelineLayout,
                RenderPass = default,
                Subpass = 0
            };

            info.PDepthStencilState = &depthTested;
            VulkanResult.EnsureSuccess(
                vk.CreateGraphicsPipelines(device, host.PipelineCache, 1, &info, null, out _depthTestedPipeline),
                "vkCreateGraphicsPipelines(world space ui depth)");

            info.PDepthStencilState = &overlayDepth;
            VulkanResult.EnsureSuccess(
                vk.CreateGraphicsPipelines(device, host.PipelineCache, 1, &info, null, out _overlayPipeline),
                "vkCreateGraphicsPipelines(world space ui overlay)");
        }
        finally
        {
            vk.DestroyShaderModule(device, vert, null);
            if (frag.Handle != 0)
                vk.DestroyShaderModule(device, frag, null);
        }
    }

    public void Record(in Matrix4x4 worldToClip, Vector3 cameraEye, Vector3 cameraUp)
    {
        if (_drawCount == 0 || !IsPipelineCreated)
            return;

        var vk = host.Vk;
        var cmd = host.CommandBuffer;
        var renderExtent = host.RenderExtent;
        var viewport = new Viewport(0f, 0f, renderExtent.Width, renderExtent.Height, 0f, 1f);
        var scissor = new Rect2D(default, renderExtent);
        vk.CmdSetViewport(cmd, 0, 1, &viewport);
        vk.CmdSetScissor(cmd, 0, 1, &scissor);

        var descriptorSet = _descriptorSet;
        vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, _pipelineLayout, 0, 1, &descriptorSet, 0, null);

        var buffer = _quadBuffers[host.FrameIndex].Handle;
        ulong offset = 0;
        vk.CmdBindVertexBuffers(cmd, 0, 1, &buffer, &offset);

        Pipeline boundPipeline = default;
        var hasBoundCull = false;
        CullModeFlags boundCull = CullModeFlags.None;

        for (var i = 0; i < _drawCount; i++)
        {
            var draw = _draws[i];
            ref readonly var surface = ref _surfaces[draw.SurfaceIndex];

            var desiredPipeline = surface.DepthTestEnabled ? _depthTestedPipeline : _overlayPipeline;
            if (desiredPipeline.Handle != boundPipeline.Handle)
            {
                vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, desiredPipeline);
                boundPipeline = desiredPipeline;
            }

            var desiredCull = surface.DoubleSided ? CullModeFlags.None : CullModeFlags.BackBit;
            if (!hasBoundCull || desiredCull != boundCull)
            {
                vk.CmdSetCullMode(cmd, desiredCull);
                boundCull = desiredCull;
                hasBoundCull = true;
            }

            var push = new WorldUIPushConstants
            {
                PixelToClip = surface.CreatePixelToWorldMatrix(cameraEye, cameraUp) * worldToClip,
                ColorScale = new Vector4(surface.EmissiveIntensity, surface.EmissiveIntensity, surface.EmissiveIntensity, 1f)
            };
            vk.CmdPushConstants(
                cmd,
                _pipelineLayout,
                ShaderStageFlags.VertexBit,
                0,
                (uint)sizeof(WorldUIPushConstants),
                &push);
            vk.CmdDraw(cmd, 6, draw.InstanceCount, 0, draw.FirstInstance);
        }
    }

    public void DestroyPipelines()
    {
        if (_depthTestedPipeline.Handle != 0)
        {
            host.Vk.DestroyPipeline(host.Device, _depthTestedPipeline, null);
            _depthTestedPipeline = default;
        }

        if (_overlayPipeline.Handle != 0)
        {
            host.Vk.DestroyPipeline(host.Device, _overlayPipeline, null);
            _overlayPipeline = default;
        }
    }

    public void DestroyResources()
    {
        DestroyPipelines();
        for (var i = 0; i < _quadBuffers.Length; i++)
        {
            host.DestroyBuffer(in _quadBuffers[i]);
            _quadBuffers[i] = default;
            _quadBufferCapacities[i] = 0;
        }

        if (_pipelineLayout.Handle != 0)
        {
            host.Vk.DestroyPipelineLayout(host.Device, _pipelineLayout, null);
            _pipelineLayout = default;
        }
        _descriptorSet = default;
    }

    private void EnsurePipelineLayout(DescriptorSetLayout setLayout)
    {
        if (_pipelineLayout.Handle != 0)
            return;

        var pushRange = new PushConstantRange
        {
            StageFlags = ShaderStageFlags.VertexBit,
            Offset = 0,
            Size = (uint)sizeof(WorldUIPushConstants)
        };
        var layoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushRange
        };
        VulkanResult.EnsureSuccess(
            host.Vk.CreatePipelineLayout(host.Device, &layoutInfo, null, out _pipelineLayout),
            "vkCreatePipelineLayout(world space ui)");
    }
}
