using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Renders 3D wireframe debug lines from a <see cref="DebugDrawList"/> inside the HDR scene pass,
/// supporting both depth-tested world lines and always-on-top X-ray overlay lines.
/// </summary>
internal sealed unsafe class VulkanDebugDrawPass(IVulkanPassHost host, int maxFramesInFlight)
{
    private readonly GpuBuffer[] _depthBuffers = new GpuBuffer[maxFramesInFlight];
    private readonly ulong[] _depthCapacities = new ulong[maxFramesInFlight];
    private readonly GpuBuffer[] _overlayBuffers = new GpuBuffer[maxFramesInFlight];
    private readonly ulong[] _overlayCapacities = new ulong[maxFramesInFlight];

    private DebugDrawList? _debugDrawList;
    private Pipeline _depthTestedPipeline;
    private Pipeline _overlayPipeline;

    public bool IsPipelineCreated => _depthTestedPipeline.Handle != 0 && _overlayPipeline.Handle != 0;

    public void SetDebugDrawList(DebugDrawList? debugDrawList) => _debugDrawList = debugDrawList;

    public void CreatePipelines(GraphicsPipelineCreateInfo basePipelineInfo, Format colorFormat, Format depthFormat, byte* entryPoint)
    {
        var vk = host.Vk;
        var device = host.Device;
        var vertex = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.debug_line.vert.spv");
        ShaderModule fragment = default;
        try
        {
            fragment = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.debug_line.frag.spv");
            var stages = stackalloc PipelineShaderStageCreateInfo[2];
            stages[0] = new()
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.VertexBit,
                Module = vertex,
                PName = entryPoint
            };
            stages[1] = new()
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.FragmentBit,
                Module = fragment,
                PName = entryPoint
            };

            var binding = new VertexInputBindingDescription
            {
                Binding = 0,
                Stride = (uint)sizeof(DebugLineVertex),
                InputRate = VertexInputRate.Vertex
            };
            var attributes = stackalloc VertexInputAttributeDescription[2];
            attributes[0] = new() { Location = 0, Binding = 0, Format = Format.R32G32B32Sfloat, Offset = 0 };
            attributes[1] = new() { Location = 1, Binding = 0, Format = Format.R8G8B8A8Unorm, Offset = 12 };

            var vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
                VertexBindingDescriptionCount = 1,
                PVertexBindingDescriptions = &binding,
                VertexAttributeDescriptionCount = 2,
                PVertexAttributeDescriptions = attributes
            };
            var inputAssembly = new PipelineInputAssemblyStateCreateInfo
            {
                SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                Topology = PrimitiveTopology.LineList
            };
            var dynamicStates = stackalloc DynamicState[2] { DynamicState.Viewport, DynamicState.Scissor };
            var dynamicState = new PipelineDynamicStateCreateInfo
            {
                SType = StructureType.PipelineDynamicStateCreateInfo,
                DynamicStateCount = 2,
                PDynamicStates = dynamicStates
            };
            var blendAttachment = new PipelineColorBlendAttachmentState
            {
                BlendEnable = true,
                SrcColorBlendFactor = BlendFactor.SrcAlpha,
                DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha,
                SrcAlphaBlendFactor = BlendFactor.One,
                DstAlphaBlendFactor = BlendFactor.OneMinusSrcAlpha,
                ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit
            };
            var blend = new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = 1,
                PAttachments = &blendAttachment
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

            var info = basePipelineInfo;
            info.PNext = &renderingInfo;
            info.RenderPass = default;
            info.Subpass = 0;
            info.StageCount = 2;
            info.PStages = stages;
            info.PVertexInputState = &vertexInput;
            info.PInputAssemblyState = &inputAssembly;
            info.PDynamicState = &dynamicState;
            info.PColorBlendState = &blend;

            info.PDepthStencilState = &depthTested;
            VulkanResult.EnsureSuccess(
                vk.CreateGraphicsPipelines(device, host.PipelineCache, 1, &info, null, out _depthTestedPipeline),
                "vkCreateGraphicsPipelines(debug lines depth)");

            info.PDepthStencilState = &overlayDepth;
            VulkanResult.EnsureSuccess(
                vk.CreateGraphicsPipelines(device, host.PipelineCache, 1, &info, null, out _overlayPipeline),
                "vkCreateGraphicsPipelines(debug lines overlay)");
        }
        finally
        {
            vk.DestroyShaderModule(device, vertex, null);
            if (fragment.Handle != 0)
                vk.DestroyShaderModule(device, fragment, null);
        }
    }

    public void Prepare(out uint depthVertexCount, out uint overlayVertexCount)
    {
        if (_debugDrawList is not { } list)
        {
            depthVertexCount = 0;
            overlayVertexCount = 0;
            return;
        }

        var frameSlot = host.FrameIndex;
        depthVertexCount = UploadVertices(list.DepthTestedVertices, _depthBuffers, _depthCapacities, frameSlot);
        overlayVertexCount = UploadVertices(list.OverlayVertices, _overlayBuffers, _overlayCapacities, frameSlot);
    }

    public void Record(Matrix4x4 worldToClip, uint depthVertexCount, uint overlayVertexCount)
    {
        if (depthVertexCount == 0 && overlayVertexCount == 0)
            return;

        var vk = host.Vk;
        var cmd = host.CommandBuffer;
        var layout = host.ScenePipelineLayout;
        var frameSlot = host.FrameIndex;

        vk.CmdPushConstants(
            cmd,
            layout,
            ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
            0,
            (uint)sizeof(Matrix4x4),
            &worldToClip);

        ulong offset = 0;
        if (depthVertexCount > 0 && _depthTestedPipeline.Handle != 0)
        {
            var vb = _depthBuffers[frameSlot].Handle;
            vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, _depthTestedPipeline);
            vk.CmdBindVertexBuffers(cmd, 0, 1, &vb, &offset);
            vk.CmdDraw(cmd, depthVertexCount, 1, 0, 0);
        }

        if (overlayVertexCount > 0 && _overlayPipeline.Handle != 0)
        {
            var vb = _overlayBuffers[frameSlot].Handle;
            vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, _overlayPipeline);
            vk.CmdBindVertexBuffers(cmd, 0, 1, &vb, &offset);
            vk.CmdDraw(cmd, overlayVertexCount, 1, 0, 0);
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

    public void DestroyBuffers()
    {
        for (var i = 0; i < _depthBuffers.Length; i++)
        {
            host.DestroyBuffer(in _depthBuffers[i]);
            _depthBuffers[i] = default;
            _depthCapacities[i] = 0;

            host.DestroyBuffer(in _overlayBuffers[i]);
            _overlayBuffers[i] = default;
            _overlayCapacities[i] = 0;
        }
    }

    private uint UploadVertices(
        ReadOnlySpan<DebugLineVertex> vertices,
        GpuBuffer[] buffers,
        ulong[] capacities,
        int frameSlot)
    {
        if (vertices.IsEmpty)
            return 0;

        var bytes = MemoryMarshal.AsBytes(vertices);
        var required = (ulong)bytes.Length;
        if (required > capacities[frameSlot])
        {
            host.DestroyBuffer(in buffers[frameSlot]);
            buffers[frameSlot] = new GpuBuffer { ExcludeFromMeshUsage = true };
            var nextCapacity = Math.Max(required, capacities[frameSlot] * 2);
            capacities[frameSlot] = 0;
            host.CreateBuffer(
                nextCapacity,
                BufferUsageFlags.VertexBufferBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
                ref buffers[frameSlot]);
            capacities[frameSlot] = nextCapacity;
        }

        host.WriteHostBuffer(buffers[frameSlot].Memory, bytes);
        return (uint)vertices.Length;
    }
}
