using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>Loads embedded SPIR-V shader modules from the <c>Smoke.Graphics.Vulkan</c> assembly or an optional disk override directory.</summary>
internal static unsafe class VulkanShaderLoader
{
    private const string EmbeddedPrefix = "Smoke.Graphics.Vulkan.Shaders.";

    public static ShaderModule CreateModule(
        Vk vk,
        Device device,
        string resourceName,
        System.Reflection.Assembly? assembly = null,
        string? overrideDirectory = null)
    {
        byte[] code;
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
        {
            var fileName = resourceName.StartsWith(EmbeddedPrefix, StringComparison.Ordinal)
                ? resourceName[EmbeddedPrefix.Length..]
                : resourceName;
            var diskPath = Path.Combine(overrideDirectory, fileName);
            if (File.Exists(diskPath))
            {
                code = File.ReadAllBytes(diskPath);
                if (code.Length < 4 || (code.Length % 4) != 0)
                    throw new InvalidDataException($"Invalid SPIR-V shader size ({code.Length} bytes) in '{diskPath}'.");
                return CreateModuleFromBytes(vk, device, code);
            }
        }

        using var stream = (assembly ?? typeof(VulkanShaderLoader).Assembly).GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded shader resource '{resourceName}' was not found.");
        code = new byte[stream.Length];
        stream.ReadExactly(code);
        return CreateModuleFromBytes(vk, device, code);
    }

    private static ShaderModule CreateModuleFromBytes(Vk vk, Device device, byte[] code)
    {
        fixed (byte* codePointer = code)
        {
            var createInfo = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)code.Length,
                PCode = (uint*)codePointer
            };
            VulkanResult.EnsureSuccess(vk.CreateShaderModule(device, &createInfo, null, out var module), "vkCreateShaderModule");
            return module;
        }
    }
}
