using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    /// <inheritdoc />
    public MaterialShaderHandle RegisterLakeWaterShader()
    {
        const string resource = "Smoke.Graphics.Vulkan.Shaders.lake_water.frag.spv";
        using var stream = typeof(VulkanViewportRenderer).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Embedded shader resource '{resource}' was not found.");
        var spirv = new byte[stream.Length];
        stream.ReadExactly(spirv);
        return RegisterMaterialShader(new MaterialShaderDescription
        {
            Name = "LakeWater",
            FragmentSpirv = spirv,
            ReadsOpaqueScene = true
        });
    }
}
