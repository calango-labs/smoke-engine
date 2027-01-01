using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class RendererFailureTests
{
    [Fact]
    public void DeviceLossHasItsOwnException()
    {
        VulkanResult.EnsureSuccess(Result.Success, "vkQueueSubmit");

        var lost = Assert.Throws<GraphicsDeviceLostException>(() => VulkanResult.EnsureSuccess(Result.ErrorDeviceLost, "vkQueueSubmit"));
        Assert.Contains("vkQueueSubmit", lost.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => VulkanResult.EnsureSuccess(Result.ErrorOutOfDeviceMemory, "vkAllocateMemory"));
    }
}
