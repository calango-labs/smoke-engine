using Silk.NET.Vulkan;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns per-frame-in-flight image-available semaphores and in-flight fences, with wait and status helpers.
/// </summary>
internal sealed unsafe class VulkanFrameSync(int maxFramesInFlight)
{
    private readonly VkSemaphore[] _imageAvailableSemaphores = new VkSemaphore[maxFramesInFlight];
    private readonly Fence[] _inFlightFences = new Fence[maxFramesInFlight];

    public VkSemaphore GetImageAvailableSemaphore(int frameIndex) => _imageAvailableSemaphores[frameIndex];
    public Fence GetInFlightFence(int frameIndex) => _inFlightFences[frameIndex];

    public void Create(Vk vk, Device device)
    {
        var semaphoreInfo = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        var fenceInfo = new FenceCreateInfo { SType = StructureType.FenceCreateInfo, Flags = FenceCreateFlags.SignaledBit };
        for (var i = 0; i < maxFramesInFlight; i++)
        {
            VulkanResult.EnsureSuccess(vk.CreateSemaphore(device, &semaphoreInfo, null, out _imageAvailableSemaphores[i]),
                "vkCreateSemaphore(image available)");
            VulkanResult.EnsureSuccess(vk.CreateFence(device, &fenceInfo, null, out _inFlightFences[i]), "vkCreateFence");
        }
    }

    public bool IsInFlightFenceSignaled(Vk vk, Device device, int frameIndex) =>
        _inFlightFences[frameIndex].Handle != 0 &&
        vk.GetFenceStatus(device, _inFlightFences[frameIndex]) == Result.Success;

    public bool WaitForInFlightFence(Vk vk, Device device, int frameIndex, ulong timeoutNanoseconds, string operation)
    {
        var fence = _inFlightFences[frameIndex];
        if (fence.Handle == 0)
            return false;

        var result = vk.WaitForFences(device, 1, &fence, true, timeoutNanoseconds);
        if (result == Result.Success)
            return true;
        if (result == Result.Timeout)
            return false;

        VulkanResult.EnsureSuccess(result, operation);
        return false;
    }

    public bool AreAllInFlightFencesSignaled(Vk vk, Device device)
    {
        for (var i = 0; i < maxFramesInFlight; i++)
        {
            if (_inFlightFences[i].Handle != 0 && vk.GetFenceStatus(device, _inFlightFences[i]) != Result.Success)
                return false;
        }
        return true;
    }

    public void WaitAllInFlightFences(Vk vk, Device device, string operation = "vkWaitForFences(all)")
    {
        var fences = stackalloc Fence[maxFramesInFlight];
        uint count = 0;
        for (var i = 0; i < maxFramesInFlight; i++)
        {
            if (_inFlightFences[i].Handle != 0)
                fences[count++] = _inFlightFences[i];
        }
        if (count > 0)
            VulkanResult.EnsureSuccess(vk.WaitForFences(device, count, fences, true, ulong.MaxValue), operation);
    }

    public void Destroy(Vk vk, Device device)
    {
        for (var i = 0; i < maxFramesInFlight; i++)
        {
            if (_inFlightFences[i].Handle != 0) vk.DestroyFence(device, _inFlightFences[i], null);
            if (_imageAvailableSemaphores[i].Handle != 0) vk.DestroySemaphore(device, _imageAvailableSemaphores[i], null);
            _inFlightFences[i] = default;
            _imageAvailableSemaphores[i] = default;
        }
    }
}
