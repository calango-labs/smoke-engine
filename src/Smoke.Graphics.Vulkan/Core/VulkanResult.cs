using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

internal static class VulkanResult
{
    public static void EnsureSuccess(Result result, string operation)
    {
        if (result == Result.ErrorDeviceLost)
            throw new GraphicsDeviceLostException(operation);
        if (result != Result.Success)
            throw new InvalidOperationException($"{operation} failed with Vulkan result {result}.");
    }
}
