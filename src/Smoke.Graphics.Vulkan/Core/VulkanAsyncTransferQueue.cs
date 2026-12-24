using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Dedicated Vulkan 1.3 async transfer queue backed by a timeline semaphore for non-blocking GPU buffer uploads.
/// </summary>
internal sealed unsafe class VulkanAsyncTransferQueue
{
    private readonly Vk _vk;
    private readonly Device _device;
    private readonly Queue _queue;
    private readonly uint _queueFamily;
    private CommandPool _commandPool;
    private CommandBuffer _commandBuffer;
    private VkSemaphore _timelineSemaphore;
    private ulong _nextSignalValue = 1;
    private ulong _lastSubmittedValue;

    public VulkanAsyncTransferQueue(
        Vk vk,
        Device device,
        Queue transferQueue,
        uint transferQueueFamily,
        bool isDedicated)
    {
        _vk = vk;
        _device = device;
        _queue = transferQueue;
        _queueFamily = transferQueueFamily;
        IsDedicated = isDedicated;

        var poolInfo = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo,
            Flags = CommandPoolCreateFlags.TransientBit | CommandPoolCreateFlags.ResetCommandBufferBit,
            QueueFamilyIndex = _queueFamily
        };
        VulkanResult.EnsureSuccess(_vk.CreateCommandPool(_device, &poolInfo, null, out _commandPool), "vkCreateCommandPool(transfer)");

        var allocInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _commandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1
        };
        VulkanResult.EnsureSuccess(_vk.AllocateCommandBuffers(_device, &allocInfo, out _commandBuffer), "vkAllocateCommandBuffers(transfer)");

        var typeInfo = new SemaphoreTypeCreateInfo
        {
            SType = StructureType.SemaphoreTypeCreateInfo,
            SemaphoreType = SemaphoreType.Timeline,
            InitialValue = 0
        };
        var semInfo = new SemaphoreCreateInfo
        {
            SType = StructureType.SemaphoreCreateInfo,
            PNext = &typeInfo
        };
        VulkanResult.EnsureSuccess(_vk.CreateSemaphore(_device, &semInfo, null, out _timelineSemaphore), "vkCreateSemaphore(timeline transfer)");
    }

    public bool IsDedicated { get; }
    public ulong LastSubmittedValue => _lastSubmittedValue;

    public ulong SubmitBufferCopy(VkBuffer src, VkBuffer dst, ulong size, ulong srcOffset = 0, ulong dstOffset = 0)
    {
        if (size == 0)
            return _lastSubmittedValue;

        WaitIdle();
        VulkanResult.EnsureSuccess(_vk.ResetCommandBuffer(_commandBuffer, 0), "vkResetCommandBuffer(transfer)");

        var beginInfo = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit
        };
        VulkanResult.EnsureSuccess(_vk.BeginCommandBuffer(_commandBuffer, &beginInfo), "vkBeginCommandBuffer(transfer)");
        var region = new BufferCopy { SrcOffset = srcOffset, DstOffset = dstOffset, Size = size };
        _vk.CmdCopyBuffer(_commandBuffer, src, dst, 1, &region);
        VulkanResult.EnsureSuccess(_vk.EndCommandBuffer(_commandBuffer), "vkEndCommandBuffer(transfer)");

        var cmd = _commandBuffer;
        var signalValue = _nextSignalValue++;
        var sem = _timelineSemaphore;
        var timelineInfo = new TimelineSemaphoreSubmitInfo
        {
            SType = StructureType.TimelineSemaphoreSubmitInfo,
            SignalSemaphoreValueCount = 1,
            PSignalSemaphoreValues = &signalValue
        };
        var submitInfo = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            PNext = &timelineInfo,
            CommandBufferCount = 1,
            PCommandBuffers = &cmd,
            SignalSemaphoreCount = 1,
            PSignalSemaphores = &sem
        };
        VulkanResult.EnsureSuccess(_vk.QueueSubmit(_queue, 1, &submitInfo, default), "vkQueueSubmit(transfer timeline)");

        _lastSubmittedValue = signalValue;
        return signalValue;
    }

    public bool IsComplete(ulong timelineValue)
    {
        if (timelineValue == 0)
            return true;
        ulong counter = 0;
        VulkanResult.EnsureSuccess(_vk.GetSemaphoreCounterValue(_device, _timelineSemaphore, &counter), "vkGetSemaphoreCounterValue(transfer)");
        return counter >= timelineValue;
    }

    public void Wait(ulong timelineValue)
    {
        if (timelineValue == 0)
            return;
        var sem = _timelineSemaphore;
        var waitInfo = new SemaphoreWaitInfo
        {
            SType = StructureType.SemaphoreWaitInfo,
            SemaphoreCount = 1,
            PSemaphores = &sem,
            PValues = &timelineValue
        };
        VulkanResult.EnsureSuccess(_vk.WaitSemaphores(_device, &waitInfo, ulong.MaxValue), "vkWaitSemaphores(transfer)");
    }

    public void WaitIdle()
    {
        if (_lastSubmittedValue != 0)
            Wait(_lastSubmittedValue);
    }

    public void Destroy()
    {
        if (_device.Handle == 0)
            return;
        if (_commandPool.Handle != 0)
        {
            WaitIdle();
            if (_timelineSemaphore.Handle != 0)
                _vk.DestroySemaphore(_device, _timelineSemaphore, null);
            _vk.DestroyCommandPool(_device, _commandPool, null);
        }
        _timelineSemaphore = default;
        _commandPool = default;
        _commandBuffer = default;
    }
}
