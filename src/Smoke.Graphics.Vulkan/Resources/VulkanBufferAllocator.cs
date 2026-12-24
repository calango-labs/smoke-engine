using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Stateless Vulkan buffer and host-memory allocation helpers shared across scene geometry,
/// staging uploads, and pass resources.
/// </summary>
internal static unsafe class VulkanBufferAllocator
{
    public static VkBuffer CreateStagingBuffer(
        Vk vk,
        Device device,
        in PhysicalDeviceMemoryProperties memoryProperties,
        VulkanMeshUsageTracker meshUsage,
        ReadOnlySpan<byte> data,
        List<GpuBuffer> staging,
        VulkanMemoryBlockPool? blocks = null)
    {
        var buffer = new GpuBuffer();
        try
        {
            CreateBuffer(
                vk,
                device,
                in memoryProperties,
                meshUsage,
                (ulong)data.Length,
                BufferUsageFlags.TransferSrcBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
                ref buffer,
                blocks);
            WriteHostBuffer(vk, device, buffer.Memory, data, buffer.MemoryOffset);
            staging.Add(buffer);
            return buffer.Handle;
        }
        catch
        {
            DestroyBuffer(vk, device, meshUsage, buffer);
            throw;
        }
    }

    public static void CreateBuffer(
        Vk vk,
        Device device,
        in PhysicalDeviceMemoryProperties memoryProperties,
        VulkanMeshUsageTracker meshUsage,
        ulong size,
        BufferUsageFlags usage,
        MemoryPropertyFlags memoryPropertiesFlags,
        ref GpuBuffer buffer,
        VulkanMemoryBlockPool? blocks = null)
    {
        var bufferInfo = new BufferCreateInfo
        {
            SType = StructureType.BufferCreateInfo,
            Size = size,
            Usage = usage,
            SharingMode = SharingMode.Exclusive
        };
        VulkanResult.EnsureSuccess(vk.CreateBuffer(device, &bufferInfo, null, out var handle), "vkCreateBuffer(scene geometry)");
        buffer.Handle = handle;
        buffer.RequestedBytes = size;
        buffer.Staging = usage == BufferUsageFlags.TransferSrcBit;
        if (!buffer.ExcludeFromMeshUsage)
            meshUsage.TrackBufferCreated();
        MemoryRequirements requirements = default;
        vk.GetBufferMemoryRequirements(device, handle, &requirements);
        // Small buffers share memory blocks when a pool is given (staging and device-local geometry); see VulkanMemoryBlock.
        var directGeometry = !buffer.Staging && (memoryPropertiesFlags & MemoryPropertyFlags.HostVisibleBit) != 0;
        if (blocks is not null &&
            blocks.TryBind(handle, in requirements, FindMemoryType(in memoryProperties, requirements.MemoryTypeBits, memoryPropertiesFlags),
                directGeometry, ref buffer))
        {
            buffer.AllocatedBytes = requirements.Size;
            if (!buffer.ExcludeFromMeshUsage)
                meshUsage.RecordAllocation(buffer.AllocatedBytes, buffer.Staging);
            return;
        }
        var allocateInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = FindMemoryType(in memoryProperties, requirements.MemoryTypeBits, memoryPropertiesFlags)
        };
        VulkanResult.EnsureSuccess(vk.AllocateMemory(device, &allocateInfo, null, out var memory), "vkAllocateMemory(buffer)");
        buffer.Memory = memory;
        buffer.AllocatedBytes = allocateInfo.AllocationSize;
        if (!buffer.ExcludeFromMeshUsage)
            meshUsage.RecordAllocation(buffer.AllocatedBytes, buffer.Staging);
        VulkanResult.EnsureSuccess(vk.BindBufferMemory(device, handle, memory, 0), "vkBindBufferMemory(buffer)");
    }

    public static void WriteHostBuffer(Vk vk, Device device, DeviceMemory memory, ReadOnlySpan<byte> data, ulong offset = 0)
    {
        void* mapped = null;
        VulkanResult.EnsureSuccess(vk.MapMemory(device, memory, offset, (ulong)data.Length, 0, &mapped), "vkMapMemory(staging)");
        fixed (byte* source = data)
            System.Buffer.MemoryCopy(source, mapped, data.Length, data.Length);
        vk.UnmapMemory(device, memory);
    }

    public static void DestroyBuffer(Vk vk, Device device, VulkanMeshUsageTracker meshUsage, in GpuBuffer buffer)
    {
        if (buffer.Handle.Handle != 0)
        {
            vk.DestroyBuffer(device, buffer.Handle, null);
            if (!buffer.ExcludeFromMeshUsage)
                meshUsage.TrackBufferDestroyed();
        }
        if (buffer.Block is { } block)
        {
            block.Pool.Release(block, buffer.MemoryOffset, buffer.AllocatedBytes);
            if (!buffer.ExcludeFromMeshUsage)
                meshUsage.RecordFree(buffer.AllocatedBytes, buffer.Staging);
        }
        else if (buffer.Memory.Handle != 0)
        {
            vk.FreeMemory(device, buffer.Memory, null);
            if (!buffer.ExcludeFromMeshUsage)
                meshUsage.RecordFree(buffer.AllocatedBytes, buffer.Staging);
        }
    }

    public static bool HasMemoryType(in PhysicalDeviceMemoryProperties memoryProperties, MemoryPropertyFlags requiredProperties)
    {
        for (var index = 0; index < memoryProperties.MemoryTypeCount; index++)
        {
            if ((memoryProperties.MemoryTypes[index].PropertyFlags & requiredProperties) == requiredProperties)
                return true;
        }
        return false;
    }

    public static uint FindMemoryType(
        in PhysicalDeviceMemoryProperties memoryProperties,
        uint typeFilter,
        MemoryPropertyFlags requiredProperties)
    {
        for (uint index = 0; index < memoryProperties.MemoryTypeCount; index++)
        {
            if ((typeFilter & (1u << (int)index)) != 0 &&
                (memoryProperties.MemoryTypes[(int)index].PropertyFlags & requiredProperties) == requiredProperties)
                return index;
        }
        throw new InvalidOperationException($"No Vulkan memory type supports {requiredProperties}.");
    }
}
