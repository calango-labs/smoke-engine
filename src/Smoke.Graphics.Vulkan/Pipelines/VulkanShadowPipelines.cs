using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Builds and destroys depth-only and alpha-masked directional shadow caster pipelines.
/// </summary>
internal static unsafe class VulkanShadowPipelines
{
    public static Pipeline Create(
        Vk vk,
        Device device,
        PipelineCache pipelineCache,
        Format depthFormat,
        string vertexShaderResource,
        PipelineVertexInputStateCreateInfo* vertexInput,
        PipelineLayout layout,
        float depthBiasConstant,
        float depthBiasSlope,
        string operationName,
        string? fragmentShaderResource = null,
        string? shaderOverrideDirectory = null)
    {
        var vertexShader = VulkanShaderLoader.CreateModule(vk, device, vertexShaderResource, overrideDirectory: shaderOverrideDirectory);
        ShaderModule fragmentShader = default;
        try
        {
            byte* entryPoint = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var stages = stackalloc PipelineShaderStageCreateInfo[2];
            stages[0] = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.VertexBit,
                Module = vertexShader,
                PName = entryPoint
            };
            var stageCount = 1u;
            if (fragmentShaderResource is not null)
            {
                fragmentShader = VulkanShaderLoader.CreateModule(vk, device, fragmentShaderResource, overrideDirectory: shaderOverrideDirectory);
                stages[1] = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.FragmentBit,
                    Module = fragmentShader,
                    PName = entryPoint
                };
                stageCount = 2u;
            }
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
                DepthBiasEnable = true,
                DepthBiasConstantFactor = depthBiasConstant,
                DepthBiasSlopeFactor = depthBiasSlope,
                DepthBiasClamp = 0f,
                LineWidth = 1f
            };
            var multisampling = new PipelineMultisampleStateCreateInfo
            {
                SType = StructureType.PipelineMultisampleStateCreateInfo,
                RasterizationSamples = SampleCountFlags.Count1Bit
            };
            var depthState = new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = true,
                DepthWriteEnable = true,
                DepthCompareOp = CompareOp.LessOrEqual
            };
            var blend = new PipelineColorBlendStateCreateInfo { SType = StructureType.PipelineColorBlendStateCreateInfo };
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
                DepthAttachmentFormat = depthFormat,
                StencilAttachmentFormat = VulkanDynamicRendering.GetStencilFormat(depthFormat)
            };
            var pipelineInfo = new GraphicsPipelineCreateInfo
            {
                SType = StructureType.GraphicsPipelineCreateInfo,
                PNext = &renderingInfo,
                StageCount = stageCount,
                PStages = stages,
                PVertexInputState = vertexInput,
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
            VulkanResult.EnsureSuccess(vk.CreateGraphicsPipelines(device, pipelineCache, 1, &pipelineInfo, null, out var pipeline), operationName);
            return pipeline;
        }
        finally
        {
            vk.DestroyShaderModule(device, vertexShader, null);
            if (fragmentShader.Handle != 0)
                vk.DestroyShaderModule(device, fragmentShader, null);
        }
    }

    public static void Destroy(Vk vk, Device device, ref Pipeline pipeline)
    {
        if (pipeline.Handle != 0)
            vk.DestroyPipeline(device, pipeline, null);
        pipeline = default;
    }
}
