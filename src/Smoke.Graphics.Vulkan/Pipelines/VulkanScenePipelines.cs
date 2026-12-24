using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

internal unsafe delegate Pipeline ShadowPipelineFactory(
    string vertexShaderResource,
    PipelineVertexInputStateCreateInfo* vertexInput,
    PipelineLayout layout,
    string operation,
    string? fragmentShaderResource = null);

internal delegate void SkinnedPipelineFactory(
    ShaderModule fragmentShader,
    ShaderModule prelimFragmentShader,
    ShaderModule depthMaskFragmentShader,
    PushConstantRange pushRange,
    VulkanAsyncPipelineCompiler? asyncCompiler,
    int generation);

/// <summary>
/// Builds the main scene pipeline layout and opaque/instanced/depth-prepass dynamic-rendering pipelines, and forwards
/// the shared graphics pipeline template to shadow, skinned, and sky sub-pipelines.
/// </summary>
internal static unsafe class VulkanScenePipelines
{
    public static void Create(
        Vk vk,
        Device device,
        PipelineCache pipelineCache,
        VulkanAsyncPipelineCompiler? asyncCompiler,
        Format hdrFormat,
        Format depthFormat,
        SampleCountFlags msaaSamples,
        DescriptorSetLayout baseColorLayout,
        DescriptorSetLayout shadowSetLayout,
        DescriptorSetLayout paletteLayout,
        DescriptorSetLayout bindlessSetLayout,
        uint sceneConstantsSize,
        ref PipelineLayout pipelineLayout,
        out Pipeline prelimPipeline,
        out Pipeline prelimInstancedPipeline,
        out Pipeline simplePointOpaquePipeline,
        out Pipeline simplePointDepthEqualPipeline,
        ref ScenePipelineSet pipelines,
        ref Pipeline shadowPipeline,
        ref Pipeline maskedShadowPipeline,
        ref Pipeline instancedShadowPipeline,
        ref Pipeline instancedMaskedShadowPipeline,
        ShadowPipelineFactory createShadowPipeline,
        SkinnedPipelineFactory createSkinnedPipeline,
        VulkanSkyPass skyPass,
        VulkanDebugDrawPass debugDrawPass,
        string? shaderOverrideDirectory = null)
    {
        var vertexShader = VulkanShaderLoader.CreateModule(vk, device, "Smoke.Graphics.Vulkan.Shaders.viewport.vert.spv", overrideDirectory: shaderOverrideDirectory);
        ShaderModule simpleFragmentShader = default;
        ShaderModule fragmentShader = default;
        ShaderModule prelimFragmentShader = default;
        ShaderModule instancedShader = default;
        ShaderModule depthMaskFragmentShader = default;
        try
        {
            simpleFragmentShader = VulkanShaderLoader.CreateModule(vk, device, VulkanAsyncPipelineCompiler.SimpleFragmentResource, overrideDirectory: shaderOverrideDirectory);
            fragmentShader = VulkanShaderLoader.CreateModule(vk, device, "Smoke.Graphics.Vulkan.Shaders.viewport.frag.spv", overrideDirectory: shaderOverrideDirectory);
            instancedShader = VulkanShaderLoader.CreateModule(vk, device, "Smoke.Graphics.Vulkan.Shaders.viewport.instanced.vert.spv", overrideDirectory: shaderOverrideDirectory);
            depthMaskFragmentShader = VulkanShaderLoader.CreateModule(vk, device, "Smoke.Graphics.Vulkan.Shaders.viewport.depth.mask.frag.spv", overrideDirectory: shaderOverrideDirectory);
            if (asyncCompiler is not null)
                prelimFragmentShader = VulkanShaderLoader.CreateModule(vk, device, "Smoke.Graphics.Vulkan.Shaders.viewport.prelim.frag.spv", overrideDirectory: shaderOverrideDirectory);

            var pushRange = new PushConstantRange
            {
                StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
                Offset = 0,
                Size = sceneConstantsSize
            };
            if (pipelineLayout.Handle == 0)
            {
                var setLayouts = stackalloc DescriptorSetLayout[4] { baseColorLayout, shadowSetLayout, paletteLayout, bindlessSetLayout };
                var layoutInfo = new PipelineLayoutCreateInfo
                {
                    SType = StructureType.PipelineLayoutCreateInfo,
                    SetLayoutCount = 4,
                    PSetLayouts = setLayouts,
                    PushConstantRangeCount = 1,
                    PPushConstantRanges = &pushRange
                };
                VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(device, &layoutInfo, null, out pipelineLayout), "vkCreatePipelineLayout");
            }

            var generation = asyncCompiler is not null ? asyncCompiler.BeginGeneration(vk, device, shaderOverrideDirectory) : 0;

            var staticOpaque = new AsyncPipelineRecipe(
                AsyncPipelineSlot.SceneOpaque, PipelineVertexMode.Static, PipelineColorMode.Opaque,
                hdrFormat, depthFormat, pipelineLayout, msaaSamples);
            if (asyncCompiler is not null)
            {
                var prelimStatic = staticOpaque with { ColorMode = PipelineColorMode.Preliminary };
                VulkanResult.EnsureSuccess(
                    VulkanAsyncPipelineCompiler.TryCreateGraphicsPipeline(
                        vk, device, pipelineCache, in prelimStatic, vertexShader, prelimFragmentShader,
                        PipelineCreateFlags.None, out prelimPipeline),
                    "vkCreateGraphicsPipelines(prelim)");
            }
            else
            {
                prelimPipeline = default;
            }

            pipelines.CreateVariants(new SceneVariantFactory(vk, device, pipelineCache, asyncCompiler, generation,
                staticOpaque, vertexShader, instancedShader, fragmentShader, simpleFragmentShader, depthMaskFragmentShader));

            var simplePointOpaqueRecipe = staticOpaque with
            {
                Slot = AsyncPipelineSlot.SceneInstancedSimpleOpaque,
                VertexMode = PipelineVertexMode.Instanced,
                ColorMode = PipelineColorMode.Opaque,
                SimpleFragment = true
            };
            VulkanResult.EnsureSuccess(
                VulkanAsyncPipelineCompiler.TryCreateGraphicsPipeline(
                    vk, device, pipelineCache, in simplePointOpaqueRecipe, instancedShader, simpleFragmentShader,
                    PipelineCreateFlags.None, out simplePointOpaquePipeline, fragmentSpecializationMode: 1),
                "vkCreateGraphicsPipelines(simple point opaque)");

            var simplePointDepthEqualRecipe = simplePointOpaqueRecipe with
            {
                Slot = AsyncPipelineSlot.SceneInstancedSimpleDepthEqual,
                ColorMode = PipelineColorMode.DepthEqual
            };
            VulkanResult.EnsureSuccess(
                VulkanAsyncPipelineCompiler.TryCreateGraphicsPipeline(
                    vk, device, pipelineCache, in simplePointDepthEqualRecipe, instancedShader, simpleFragmentShader,
                    PipelineCreateFlags.None, out simplePointDepthEqualPipeline, fragmentSpecializationMode: 1),
                "vkCreateGraphicsPipelines(simple point depth-equal)");

            var vertexBindings = stackalloc VertexInputBindingDescription[3];
            var vertexAttributes = stackalloc VertexInputAttributeDescription[12];
            VulkanAsyncPipelineCompiler.PopulateVertexInput(PipelineVertexMode.Static, 0, vertexBindings, vertexAttributes, out var staticVertexInput);
            if (shadowPipeline.Handle == 0)
            {
                shadowPipeline = createShadowPipeline("Smoke.Graphics.Vulkan.Shaders.viewport.shadow.vert.spv", &staticVertexInput,
                    pipelineLayout, "vkCreateGraphicsPipelines(shadow)");
            }
            if (maskedShadowPipeline.Handle == 0)
            {
                maskedShadowPipeline = createShadowPipeline("Smoke.Graphics.Vulkan.Shaders.viewport.shadow.mask.vert.spv", &staticVertexInput,
                    pipelineLayout, "vkCreateGraphicsPipelines(masked shadow)",
                    "Smoke.Graphics.Vulkan.Shaders.viewport.shadow.mask.frag.spv");
            }

            var instancedOpaque = staticOpaque with
            {
                Slot = AsyncPipelineSlot.SceneInstancedOpaque,
                VertexMode = PipelineVertexMode.Instanced
            };
            if (asyncCompiler is not null)
            {
                var prelimInstanced = instancedOpaque with { ColorMode = PipelineColorMode.Preliminary };
                VulkanResult.EnsureSuccess(
                    VulkanAsyncPipelineCompiler.TryCreateGraphicsPipeline(
                        vk, device, pipelineCache, in prelimInstanced, instancedShader, prelimFragmentShader,
                        PipelineCreateFlags.None, out prelimInstancedPipeline),
                    "vkCreateGraphicsPipelines(prelim instanced)");
            }
            else
            {
                prelimInstancedPipeline = default;
            }

            VulkanAsyncPipelineCompiler.PopulateVertexInput(PipelineVertexMode.Instanced, 0, vertexBindings, vertexAttributes, out var instancedVertexInput);
            if (instancedShadowPipeline.Handle == 0)
            {
                instancedShadowPipeline = createShadowPipeline("Smoke.Graphics.Vulkan.Shaders.viewport.shadow.instanced.vert.spv",
                    &instancedVertexInput, pipelineLayout, "vkCreateGraphicsPipelines(instanced shadow)");
            }
            if (instancedMaskedShadowPipeline.Handle == 0)
            {
                instancedMaskedShadowPipeline = createShadowPipeline("Smoke.Graphics.Vulkan.Shaders.viewport.shadow.mask.instanced.vert.spv",
                    &instancedVertexInput, pipelineLayout, "vkCreateGraphicsPipelines(instanced masked shadow)",
                    "Smoke.Graphics.Vulkan.Shaders.viewport.shadow.mask.frag.spv");
            }

            createSkinnedPipeline(fragmentShader, prelimFragmentShader, depthMaskFragmentShader, pushRange, asyncCompiler, generation);

            byte* entryPoint = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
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
                RasterizationSamples = msaaSamples
            };
            var blendAttachment = new PipelineColorBlendAttachmentState
            {
                ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit
            };
            var blend = new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = 1,
                PAttachments = &blendAttachment
            };
            var dynamicStates = stackalloc DynamicState[3] { DynamicState.Viewport, DynamicState.Scissor, DynamicState.CullMode };
            var dynamicState = new PipelineDynamicStateCreateInfo
            {
                SType = StructureType.PipelineDynamicStateCreateInfo,
                DynamicStateCount = 3,
                PDynamicStates = dynamicStates
            };
            var skyTemplate = new GraphicsPipelineCreateInfo
            {
                SType = StructureType.GraphicsPipelineCreateInfo,
                StageCount = 2,
                PInputAssemblyState = &inputAssembly,
                PViewportState = &viewportState,
                PRasterizationState = &rasterization,
                PMultisampleState = &multisampling,
                PColorBlendState = &blend,
                PDynamicState = &dynamicState,
                Layout = pipelineLayout
            };
            skyPass.CreatePipeline(skyTemplate, hdrFormat, depthFormat, entryPoint);
            debugDrawPass.CreatePipelines(skyTemplate, hdrFormat, depthFormat, entryPoint);
        }
        finally
        {
            vk.DestroyShaderModule(device, vertexShader, null);
            if (simpleFragmentShader.Handle != 0)
                vk.DestroyShaderModule(device, simpleFragmentShader, null);
            if (fragmentShader.Handle != 0)
                vk.DestroyShaderModule(device, fragmentShader, null);
            if (prelimFragmentShader.Handle != 0)
                vk.DestroyShaderModule(device, prelimFragmentShader, null);
            if (instancedShader.Handle != 0)
                vk.DestroyShaderModule(device, instancedShader, null);
            if (depthMaskFragmentShader.Handle != 0)
                vk.DestroyShaderModule(device, depthMaskFragmentShader, null);
        }
    }
}
