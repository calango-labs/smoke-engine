using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Self-contained 2D screen-space overlay rectangle pass owning its pipeline and per-frame instance buffers.
/// </summary>
internal sealed unsafe class VulkanOverlayPass(IVulkanPassHost host, int maxFramesInFlight)
{
    private ReadOnlyMemory<ViewportOverlayRectangle> _rectangles;
    private readonly GpuBuffer[] _buffers = new GpuBuffer[maxFramesInFlight];
    private readonly ulong[] _capacities = new ulong[maxFramesInFlight];
    private readonly ulong[] _uploadedRevisions = new ulong[maxFramesInFlight];
    private Pipeline _pipeline;
    private ulong _revision;

    /// <summary>The rectangles drawn now (the scene loader swaps in its progress bar and puts these back).</summary>
    public ReadOnlyMemory<ViewportOverlayRectangle> Rectangles => _rectangles;

    public void SetRectangles(ReadOnlyMemory<ViewportOverlayRectangle> rectangles)
    {
        _rectangles = rectangles;
        _revision++;
    }

    public uint Prepare()
    {
        if (_rectangles.IsEmpty)
            return 0;

        if (_pipeline.Handle == 0)
            CreatePipeline();

        var frameSlot = host.FrameIndex;
        if (_uploadedRevisions[frameSlot] != _revision)
        {
            var data = MemoryMarshal.AsBytes(_rectangles.Span);
            if ((ulong)data.Length > _capacities[frameSlot])
            {
                host.DestroyBuffer(in _buffers[frameSlot]);
                _buffers[frameSlot] = new GpuBuffer { ExcludeFromMeshUsage = true };
                var capacity = Math.Max((ulong)data.Length, _capacities[frameSlot] * 2);
                _capacities[frameSlot] = 0;
                host.CreateBuffer(capacity, BufferUsageFlags.VertexBufferBit,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, ref _buffers[frameSlot]);
                _capacities[frameSlot] = capacity;
            }

            host.WriteHostBuffer(_buffers[frameSlot].Memory, data);
            _uploadedRevisions[frameSlot] = _revision;
        }

        return (uint)_rectangles.Length;
    }

    public void Record(uint count)
    {
        var vk = host.Vk;
        var extent = host.Extent;
        var commandBuffer = host.CommandBuffer;
        var pipelineLayout = host.ScenePipelineLayout;
        var buffer = _buffers[host.FrameIndex].Handle;
        ulong offset = 0;
        var pixelToClip = new Vector2(2f / extent.Width, 2f / extent.Height);
        vk.CmdBindPipeline(commandBuffer, PipelineBindPoint.Graphics, _pipeline);
        vk.CmdBindVertexBuffers(commandBuffer, 0, 1, &buffer, &offset);
        vk.CmdPushConstants(commandBuffer, pipelineLayout, ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
            0, (uint)sizeof(Vector2), &pixelToClip);
        vk.CmdDraw(commandBuffer, 6, count, 0, 0);
    }

    public void DestroyPipeline()
    {
        if (_pipeline.Handle != 0)
        {
            host.Vk.DestroyPipeline(host.Device, _pipeline, null);
            _pipeline = default;
        }
    }

    public void DestroyBuffers()
    {
        for (var i = 0; i < _buffers.Length; i++)
        {
            host.DestroyBuffer(in _buffers[i]);
            _buffers[i] = default;
            _capacities[i] = 0;
            _uploadedRevisions[i] = 0;
        }
    }

    private void CreatePipeline()
    {
        var vk = host.Vk;
        var device = host.Device;
        var extent = host.Extent;
        var vertex = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.overlay.vert.spv");
        ShaderModule fragment = default;
        try
        {
            fragment = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.overlay.frag.spv");
            byte* entry = stackalloc byte[] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var stages = stackalloc PipelineShaderStageCreateInfo[]
            {
                new() { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.VertexBit, Module = vertex, PName = entry },
                new() { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.FragmentBit, Module = fragment, PName = entry }
            };
            var binding = new VertexInputBindingDescription { Stride = (uint)sizeof(ViewportOverlayRectangle), InputRate = VertexInputRate.Instance };
            var attributes = stackalloc VertexInputAttributeDescription[]
            {
                new() { Location = 0, Format = Format.R32G32B32A32Sfloat },
                new() { Location = 1, Format = Format.R32G32B32A32Sfloat, Offset = (uint)sizeof(Vector4) }
            };
            var vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
                VertexBindingDescriptionCount = 1,
                PVertexBindingDescriptions = &binding,
                VertexAttributeDescriptionCount = 2,
                PVertexAttributeDescriptions = attributes
            };
            var assembly = new PipelineInputAssemblyStateCreateInfo
            {
                SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                Topology = PrimitiveTopology.TriangleList
            };
            var viewport = new Viewport(0, 0, extent.Width, extent.Height, 0, 1);
            var scissor = new Rect2D(default, extent);
            var viewportState = new PipelineViewportStateCreateInfo
            {
                SType = StructureType.PipelineViewportStateCreateInfo,
                ViewportCount = 1,
                PViewports = &viewport,
                ScissorCount = 1,
                PScissors = &scissor
            };
            var rasterization = new PipelineRasterizationStateCreateInfo
            {
                SType = StructureType.PipelineRasterizationStateCreateInfo,
                PolygonMode = PolygonMode.Fill,
                LineWidth = 1
            };
            var multisampling = new PipelineMultisampleStateCreateInfo
            {
                SType = StructureType.PipelineMultisampleStateCreateInfo,
                RasterizationSamples = SampleCountFlags.Count1Bit
            };
            var depth = new PipelineDepthStencilStateCreateInfo { SType = StructureType.PipelineDepthStencilStateCreateInfo };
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
            var colorFormat = host.SurfaceFormat;
            var renderingInfo = new PipelineRenderingCreateInfo
            {
                SType = StructureType.PipelineRenderingCreateInfo,
                ColorAttachmentCount = 1,
                PColorAttachmentFormats = &colorFormat
            };
            var pipeline = new GraphicsPipelineCreateInfo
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
                PDepthStencilState = &depth,
                PColorBlendState = &blend,
                Layout = host.ScenePipelineLayout,
                RenderPass = default
            };
            VulkanResult.EnsureSuccess(
                vk.CreateGraphicsPipelines(device, host.PipelineCache, 1, &pipeline, null, out _pipeline),
                "vkCreateGraphicsPipelines(overlay rectangles)");
        }
        finally
        {
            vk.DestroyShaderModule(device, vertex, null);
            if (fragment.Handle != 0)
                vk.DestroyShaderModule(device, fragment, null);
        }
    }
}
