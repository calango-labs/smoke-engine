using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns the fullscreen graphics pipeline for the final post-process composite pass.
/// </summary>
internal sealed unsafe class VulkanPostProcessPipelines(IVulkanPassHost host)
{
    private Pipeline _post;

    public Pipeline Post => _post;

    public void Create(VulkanPostProcessLayouts layouts, Format swapchainFormat)
    {
        var vk = host.Vk;
        var device = host.Device;
        var fullscreenVert = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.fullscreen.vert.spv");
        ShaderModule postFrag = default;
        try
        {
            postFrag = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.post.frag.spv");
            _post = CreateFullscreenPipeline(host, fullscreenVert, postFrag, layouts.PostPipelineLayout, swapchainFormat, "post",
                SampleCountFlags.Count1Bit, new PipelineColorBlendAttachmentState
                {
                    ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit
                });
        }
        finally
        {
            vk.DestroyShaderModule(device, fullscreenVert, null);
            if (postFrag.Handle != 0) vk.DestroyShaderModule(device, postFrag, null);
        }
    }

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        if (_post.Handle != 0) vk.DestroyPipeline(device, _post, null);
        _post = default;
    }

    internal static Pipeline CreateFullscreenPipeline(
        IVulkanPassHost host, ShaderModule vert, ShaderModule frag, PipelineLayout layout, Format colorFormat, string name,
        SampleCountFlags samples, PipelineColorBlendAttachmentState blendAttachment)
    {
        byte* entryPoint = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
        var stages = stackalloc PipelineShaderStageCreateInfo[2];
        stages[0] = new PipelineShaderStageCreateInfo
        {
            SType = StructureType.PipelineShaderStageCreateInfo,
            Stage = ShaderStageFlags.VertexBit,
            Module = vert,
            PName = entryPoint
        };
        stages[1] = new PipelineShaderStageCreateInfo
        {
            SType = StructureType.PipelineShaderStageCreateInfo,
            Stage = ShaderStageFlags.FragmentBit,
            Module = frag,
            PName = entryPoint
        };
        var vertexInput = new PipelineVertexInputStateCreateInfo { SType = StructureType.PipelineVertexInputStateCreateInfo };
        var inputAssembly = new PipelineInputAssemblyStateCreateInfo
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
            RasterizationSamples = samples
        };
        var depthState = new PipelineDepthStencilStateCreateInfo
        {
            SType = StructureType.PipelineDepthStencilStateCreateInfo,
            DepthTestEnable = false,
            DepthWriteEnable = false
        };
        var blend = new PipelineColorBlendStateCreateInfo
        {
            SType = StructureType.PipelineColorBlendStateCreateInfo,
            AttachmentCount = 1,
            PAttachments = &blendAttachment
        };
        var dynamicStates = stackalloc DynamicState[2] { DynamicState.Viewport, DynamicState.Scissor };
        var dynamicState = new PipelineDynamicStateCreateInfo
        {
            SType = StructureType.PipelineDynamicStateCreateInfo,
            DynamicStateCount = 2,
            PDynamicStates = dynamicStates
        };
        var renderingInfo = new PipelineRenderingCreateInfo
        {
            SType = StructureType.PipelineRenderingCreateInfo,
            ColorAttachmentCount = 1,
            PColorAttachmentFormats = &colorFormat
        };
        var info = new GraphicsPipelineCreateInfo
        {
            SType = StructureType.GraphicsPipelineCreateInfo,
            PNext = &renderingInfo,
            StageCount = 2,
            PStages = stages,
            PVertexInputState = &vertexInput,
            PInputAssemblyState = &inputAssembly,
            PViewportState = &viewportState,
            PRasterizationState = &rasterization,
            PMultisampleState = &multisampling,
            PDepthStencilState = &depthState,
            PColorBlendState = &blend,
            PDynamicState = &dynamicState,
            Layout = layout,
            RenderPass = default,
            Subpass = 0
        };
        VulkanResult.EnsureSuccess(
            host.Vk.CreateGraphicsPipelines(host.Device, host.PipelineCache, 1, &info, null, out var pipeline),
            $"vkCreateGraphicsPipelines({name})");
        return pipeline;
    }
}
