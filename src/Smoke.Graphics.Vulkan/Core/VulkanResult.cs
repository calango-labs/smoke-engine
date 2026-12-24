using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

internal static class VulkanResult
{
    public static void EnsureSuccess(Result result, string operation)
    {
        if (result != Result.Success)
            throw new InvalidOperationException($"{operation} failed with Vulkan result {result}.");
    }
}
