using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Builds and destroys the skinned color, depth-prepass, shadow, and alpha-masked shadow pipelines and pipeline layout.
/// </summary>
internal static unsafe class VulkanSkinnedPipelines
{
    public static void Create(
        Vk vk,
        Device device,
        PipelineCache pipelineCache,
        VulkanAsyncPipelineCompiler? asyncCompiler,
        int generation,
        DescriptorSetLayout baseColorLayout,
        DescriptorSetLayout shadowSetLayout,
        DescriptorSetLayout paletteLayout,
        DescriptorSetLayout bindlessSetLayout,
        Format hdrFormat,
        Format depthFormat,
        SampleCountFlags msaaSamples,
        ShaderModule fragmentShader,
        ShaderModule simpleFragmentShader,
        ShaderModule prelimFragmentShader,
        ShaderModule depthMaskFragmentShader,
        PushConstantRange pushRange,
        uint skinnedInstanceStride,
        ref PipelineLayout skinnedPipelineLayout,
        out Pipeline prelimSkinnedPipeline,
        out Pipeline skinnedPipeline,
        out Pipeline skinnedBlendPipeline,
        out Pipeline skinnedDepthEqualPipeline,
        out Pipeline skinnedSimpleOpaquePipeline,
        out Pipeline skinnedSimpleDepthEqualPipeline,
        out Pipeline skinnedDepthOnlyPipeline,
        out Pipeline skinnedDepthMaskPipeline,
        ref Pipeline skinnedShadowPipeline,
        ref Pipeline skinnedMaskedShadowPipeline,
        ShadowPipelineFactory createShadowPipeline,
        string? shaderOverrideDirectory = null)
    {
        // Set 1 is the shadow set shared with the static and instanced layouts; set 2 is the palette; set 3 is bindless.
        var setLayouts = stackalloc DescriptorSetLayout[4] { baseColorLayout, shadowSetLayout, paletteLayout, bindlessSetLayout };
        if (skinnedPipelineLayout.Handle == 0)
        {
            var layoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 4,
                PSetLayouts = setLayouts,
                PushConstantRangeCount = 1,
                PPushConstantRanges = &pushRange
            };
            VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(device, &layoutInfo, null, out skinnedPipelineLayout), "vkCreatePipelineLayout(skinned)");
        }

        var skinnedShader = VulkanShaderLoader.CreateModule(vk, device, "Smoke.Graphics.Vulkan.Shaders.viewport.skinned.vert.spv", overrideDirectory: shaderOverrideDirectory);
        try
        {
            var skinnedOpaque = new AsyncPipelineRecipe(
                AsyncPipelineSlot.SkinnedOpaque, PipelineVertexMode.Skinned, PipelineColorMode.Opaque,
                hdrFormat, depthFormat, skinnedPipelineLayout, msaaSamples, skinnedInstanceStride);
            var skinnedBlend = skinnedOpaque with
            {
                Slot = AsyncPipelineSlot.SkinnedBlend,
                ColorMode = PipelineColorMode.Blend
            };
            var skinnedDepthEqual = skinnedOpaque with
            {
                Slot = AsyncPipelineSlot.SkinnedDepthEqual,
                ColorMode = PipelineColorMode.DepthEqual
            };
            var skinnedSimpleOpaque = skinnedOpaque with
            {
                Slot = AsyncPipelineSlot.SkinnedSimpleOpaque,
                SimpleFragment = true
            };
            var skinnedSimpleDepthEqual = skinnedDepthEqual with
            {
                Slot = AsyncPipelineSlot.SkinnedSimpleDepthEqual,
                SimpleFragment = true
            };
            var skinnedDepthOnly = skinnedOpaque with
            {
                Slot = AsyncPipelineSlot.SkinnedDepthOnly,
                ColorMode = PipelineColorMode.DepthOnly,
                ColorFormat = Format.Undefined
            };
            var skinnedDepthMask = skinnedOpaque with
            {
                Slot = AsyncPipelineSlot.SkinnedDepthMask,
                ColorMode = PipelineColorMode.DepthMask,
                ColorFormat = Format.Undefined
            };

            if (asyncCompiler is not null)
            {
                var prelimSkinned = skinnedOpaque with { ColorMode = PipelineColorMode.Preliminary };
                VulkanResult.EnsureSuccess(
                    VulkanAsyncPipelineCompiler.TryCreateGraphicsPipeline(
                        vk, device, pipelineCache, in prelimSkinned, skinnedShader, prelimFragmentShader,
                        PipelineCreateFlags.None, out prelimSkinnedPipeline),
                    "vkCreateGraphicsPipelines(prelim skinned)");
            }
            else
            {
                prelimSkinnedPipeline = default;
            }

            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in skinnedOpaque, skinnedShader, fragmentShader, "vkCreateGraphicsPipelines(skinned)", out skinnedPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in skinnedBlend, skinnedShader, fragmentShader, "vkCreateGraphicsPipelines(skinned blend)", out skinnedBlendPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in skinnedDepthEqual, skinnedShader, fragmentShader, "vkCreateGraphicsPipelines(skinned depth equal)", out skinnedDepthEqualPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in skinnedSimpleOpaque, skinnedShader, simpleFragmentShader, "vkCreateGraphicsPipelines(skinned simple)", out skinnedSimpleOpaquePipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in skinnedSimpleDepthEqual, skinnedShader, simpleFragmentShader, "vkCreateGraphicsPipelines(skinned simple depth equal)", out skinnedSimpleDepthEqualPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in skinnedDepthOnly, skinnedShader, default, "vkCreateGraphicsPipelines(skinned depth pre-pass)", out skinnedDepthOnlyPipeline);
            VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, pipelineCache, asyncCompiler, generation,
                in skinnedDepthMask, skinnedShader, depthMaskFragmentShader, "vkCreateGraphicsPipelines(skinned depth pre-pass mask)", out skinnedDepthMaskPipeline);

            var bindings = stackalloc VertexInputBindingDescription[3];
            var attributes = stackalloc VertexInputAttributeDescription[12];
            VulkanAsyncPipelineCompiler.PopulateVertexInput(PipelineVertexMode.Skinned, skinnedInstanceStride, bindings, attributes, out var vertexInput);

            if (skinnedShadowPipeline.Handle == 0)
            {
                skinnedShadowPipeline = createShadowPipeline("Smoke.Graphics.Vulkan.Shaders.viewport.shadow.skinned.vert.spv",
                    &vertexInput, skinnedPipelineLayout, "skinned");
            }
            if (skinnedMaskedShadowPipeline.Handle == 0)
            {
                skinnedMaskedShadowPipeline = createShadowPipeline("Smoke.Graphics.Vulkan.Shaders.viewport.shadow.mask.skinned.vert.spv",
                    &vertexInput, skinnedPipelineLayout, "skinned masked shadow",
                    "Smoke.Graphics.Vulkan.Shaders.viewport.shadow.mask.frag.spv");
            }
        }
        finally
        {
            vk.DestroyShaderModule(device, skinnedShader, null);
        }
    }

    public static void DestroyAll(
        Vk vk,
        Device device,
        ref Pipeline prelimSkinnedPipeline,
        ref Pipeline skinnedPipeline,
        ref Pipeline skinnedBlendPipeline,
        ref Pipeline skinnedDepthEqualPipeline,
        ref Pipeline skinnedSimpleOpaquePipeline,
        ref Pipeline skinnedSimpleDepthEqualPipeline,
        ref Pipeline skinnedDepthOnlyPipeline,
        ref Pipeline skinnedDepthMaskPipeline,
        ref Pipeline skinnedShadowPipeline,
        ref Pipeline skinnedMaskedShadowPipeline,
        ref PipelineLayout skinnedPipelineLayout)
    {
        VulkanShadowPipelines.Destroy(vk, device, ref prelimSkinnedPipeline);
        VulkanShadowPipelines.Destroy(vk, device, ref skinnedPipeline);
        VulkanShadowPipelines.Destroy(vk, device, ref skinnedBlendPipeline);
        VulkanShadowPipelines.Destroy(vk, device, ref skinnedDepthEqualPipeline);
        VulkanShadowPipelines.Destroy(vk, device, ref skinnedSimpleOpaquePipeline);
        VulkanShadowPipelines.Destroy(vk, device, ref skinnedSimpleDepthEqualPipeline);
        VulkanShadowPipelines.Destroy(vk, device, ref skinnedDepthOnlyPipeline);
        VulkanShadowPipelines.Destroy(vk, device, ref skinnedDepthMaskPipeline);
        VulkanShadowPipelines.Destroy(vk, device, ref skinnedShadowPipeline);
        VulkanShadowPipelines.Destroy(vk, device, ref skinnedMaskedShadowPipeline);
        if (skinnedPipelineLayout.Handle != 0)
            vk.DestroyPipelineLayout(device, skinnedPipelineLayout, null);
        skinnedPipelineLayout = default;
    }
}
