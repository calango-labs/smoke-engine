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
        out Pipeline pipeline,
        out Pipeline instancedPipeline,
        out Pipeline depthEqualPipeline,
        out Pipeline instancedDepthEqualPipeline,
        out Pipeline depthOnlyPipeline,
        out Pipeline instancedDepthOnlyPipeline,
        out Pipeline depthMaskPipeline,
        out Pipeline instancedDepthMaskPipeline,
        out Pipeline blendPipeline,
        out Pipeline instancedBlendPipeline,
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
        ShaderModule fragmentShader = default;
        ShaderModule prelimFragmentShader = default;
        ShaderModule instancedShader = default;
        ShaderModule depthMaskFragmentShader = default;
        try
        {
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
            var staticDepthEqual = staticOpaque with
            {
                Slot = AsyncPipelineSlot.SceneDepthEqual,
                ColorMode = PipelineColorMode.DepthEqual
            };
            var staticDepthOnly = staticOpaque with
            {
                Slot = AsyncPipelineSlot.SceneDepthOnly,
                ColorMode = PipelineColorMode.DepthOnly,
                ColorFormat = Format.Undefined
            };
            var staticDepthMask = staticOpaque with
            {
                Slot = AsyncPipelineSlot.SceneDepthMask,
                ColorMode = PipelineColorMode.DepthMask,
                ColorFormat = Format.Undefined
            };
            var staticBlend = staticOpaque with
            {
                Slot = AsyncPipelineSlot.SceneBlend,
                ColorMode = PipelineColorMode.Blend
            };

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

            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in staticOpaque, vertexShader, fragmentShader, "vkCreateGraphicsPipelines", out pipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in staticDepthEqual, vertexShader, fragmentShader, "vkCreateGraphicsPipelines(depth equal)", out depthEqualPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in staticDepthOnly, vertexShader, default, "vkCreateGraphicsPipelines(depth pre-pass)", out depthOnlyPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in staticDepthMask, vertexShader, depthMaskFragmentShader, "vkCreateGraphicsPipelines(depth pre-pass mask)", out depthMaskPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in staticBlend, vertexShader, fragmentShader, "vkCreateGraphicsPipelines(blend)", out blendPipeline);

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
            var instancedDepthEqual = staticDepthEqual with
            {
                Slot = AsyncPipelineSlot.SceneInstancedDepthEqual,
                VertexMode = PipelineVertexMode.Instanced
            };
            var instancedDepthOnly = staticDepthOnly with
            {
                Slot = AsyncPipelineSlot.SceneInstancedDepthOnly,
                VertexMode = PipelineVertexMode.Instanced
            };
            var instancedDepthMask = staticDepthMask with
            {
                Slot = AsyncPipelineSlot.SceneInstancedDepthMask,
                VertexMode = PipelineVertexMode.Instanced
            };
            var instancedBlend = staticBlend with
            {
                Slot = AsyncPipelineSlot.SceneInstancedBlend,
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

            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in instancedOpaque, instancedShader, fragmentShader, "vkCreateGraphicsPipelines(instanced)", out instancedPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in instancedDepthEqual, instancedShader, fragmentShader, "vkCreateGraphicsPipelines(instanced depth equal)", out instancedDepthEqualPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in instancedDepthOnly, instancedShader, default, "vkCreateGraphicsPipelines(instanced depth pre-pass)", out instancedDepthOnlyPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in instancedDepthMask, instancedShader, depthMaskFragmentShader, "vkCreateGraphicsPipelines(instanced depth pre-pass mask)", out instancedDepthMaskPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in instancedBlend, instancedShader, fragmentShader, "vkCreateGraphicsPipelines(instanced blend)", out instancedBlendPipeline);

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
