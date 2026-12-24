using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

// The generator expands AsyncPipelineSlot into calls here. Both cache probes and
// background compilation use the same recipe for vertex, fragment and depth state.
internal readonly struct SceneVariantFactory(
    Vk vk, Device device, PipelineCache cache, VulkanAsyncPipelineCompiler? compiler, int generation,
    AsyncPipelineRecipe template, ShaderModule vertex, ShaderModule instancedVertex,
    ShaderModule fragment, ShaderModule simpleFragment, ShaderModule depthMask)
{
    internal void Create(AsyncPipelineSlot slot, PipelineVertexMode vertices, PipelineColorMode mode,
        bool simple, out Pipeline pipeline)
    {
        var recipe = template with
        {
            Slot = slot,
            VertexMode = vertices,
            ColorMode = mode,
            SimpleFragment = simple,
            ColorFormat = mode is PipelineColorMode.DepthOnly or PipelineColorMode.DepthMask
                ? Format.Undefined : template.ColorFormat
        };
        var shader = mode switch
        {
            PipelineColorMode.DepthOnly => default,
            PipelineColorMode.DepthMask => depthMask,
            _ => simple ? simpleFragment : fragment
        };
        VulkanAsyncPipelineCompiler.CreateOrDispatch(vk, device, cache, compiler, generation, in recipe,
            vertices == PipelineVertexMode.Instanced ? instancedVertex : vertex, shader,
            "vkCreateGraphicsPipelines(scene)", out pipeline);
    }
}
