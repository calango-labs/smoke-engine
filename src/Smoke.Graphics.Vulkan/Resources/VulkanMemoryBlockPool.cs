using System.Numerics;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// One large device memory allocation that small buffers are bound into using a coalescing free-list
/// plus bump tail, reusing space from destroyed streamed chunk buffers without allocating a new
/// <c>VkDeviceMemory</c> block on every chunk transition.
/// </summary>
internal sealed class VulkanMemoryBlock(
    VulkanMemoryBlockPool pool,
    DeviceMemory memory,
    ulong size,
    uint memoryTypeIndex,
    ulong sizeLimit,
    bool isImage = false)
{
    public readonly VulkanMemoryBlockPool Pool = pool;
    public readonly DeviceMemory Memory = memory;
    public readonly ulong Size = size;
    public readonly uint MemoryTypeIndex = memoryTypeIndex;
    public readonly ulong SizeLimit = sizeLimit;
    public readonly bool IsImage = isImage;
    public readonly List<(ulong Offset, ulong Size)> FreeRanges = [];
    public ulong Offset;
    public int Live;

    public bool TryAllocate(ulong size, ulong alignment, out ulong allocatedOffset)
    {
        for (var i = 0; i < FreeRanges.Count; i++)
        {
            var range = FreeRanges[i];
            var aligned = AlignUp(range.Offset, alignment);
            var end = aligned + size;
            if (end > range.Offset + range.Size)
                continue;

            var prefix = aligned - range.Offset;
            var suffix = (range.Offset + range.Size) - end;
            if (prefix > 0 && suffix > 0)
            {
                FreeRanges[i] = (range.Offset, prefix);
                FreeRanges.Insert(i + 1, (end, suffix));
            }
            else if (prefix > 0)
            {
                FreeRanges[i] = (range.Offset, prefix);
            }
            else if (suffix > 0)
            {
                FreeRanges[i] = (end, suffix);
            }
            else
            {
                FreeRanges.RemoveAt(i);
            }

            Live++;
            allocatedOffset = aligned;
            return true;
        }

        var tail = AlignUp(Offset, alignment);
        if (tail + size <= Size)
        {
            if (tail > Offset)
                InsertCoalescedFreeRange(Offset, tail - Offset);
            Offset = tail + size;
            Live++;
            allocatedOffset = tail;
            return true;
        }

        allocatedOffset = 0;
        return false;
    }

    public void ReturnRange(ulong offset, ulong size)
    {
        Live--;
        if (Live <= 0)
        {
            Live = 0;
            Offset = 0;
            FreeRanges.Clear();
            return;
        }

        if (size == 0)
            return;

        InsertCoalescedFreeRange(offset, size);
        // Reclaim tail free range back into the bump pointer when possible.
        if (FreeRanges.Count > 0)
        {
            var last = FreeRanges[^1];
            if (last.Offset + last.Size == Offset)
            {
                Offset = last.Offset;
                FreeRanges.RemoveAt(FreeRanges.Count - 1);
            }
        }
    }

    private void InsertCoalescedFreeRange(ulong offset, ulong size)
    {
        var insertAt = 0;
        while (insertAt < FreeRanges.Count && FreeRanges[insertAt].Offset < offset)
            insertAt++;

        if (insertAt > 0)
        {
            var prev = FreeRanges[insertAt - 1];
            if (prev.Offset + prev.Size == offset)
            {
                offset = prev.Offset;
                size += prev.Size;
                FreeRanges.RemoveAt(--insertAt);
            }
        }

        if (insertAt < FreeRanges.Count)
        {
            var next = FreeRanges[insertAt];
            if (offset + size == next.Offset)
            {
                size += next.Size;
                FreeRanges[insertAt] = (offset, size);
                return;
            }
        }

        FreeRanges.Insert(insertAt, (offset, size));
    }

    private static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;
}

/// <summary>The shared memory blocks of one device (see <see cref="VulkanMemoryBlock"/>).</summary>
internal sealed unsafe class VulkanMemoryBlockPool(Vk vk, Device device)
{
    internal const ulong MinBlockSize = 1UL * 1024 * 1024;
    private const ulong BlockSize = 32UL * 1024 * 1024;
    private const ulong MaxPooledBufferBytes = BlockSize / 8;
    // Small directly mapped meshes otherwise retain a mostly empty 32 MiB block on integrated GPUs.
    private const ulong DirectGeometryBlockSize = 2 * MaxPooledBufferBytes;
    private const ulong MaxPooledImageBytes = BlockSize / 2;
    // Separate buffer and optimal-tiling image pools by key so linear/optimal resources never violate bufferImageGranularity.
    // The size limit separates directly mapped buffers from staging, so one small resident buffer never retains a staging block.
    private readonly Dictionary<(uint MemoryTypeIndex, bool IsImage, ulong SizeLimit), VulkanMemoryBlock> _open = [];
    private readonly List<VulkanMemoryBlock> _blocks = [];

    /// <summary>Binds <paramref name="handle"/> into a shared block, or returns false when the buffer is too large for one.</summary>
    public bool TryBind(VkBuffer handle, in MemoryRequirements requirements, uint memoryTypeIndex, bool directGeometry, ref GpuBuffer buffer)
    {
        if (requirements.Size > MaxPooledBufferBytes)
            return false;
        var sizeLimit = directGeometry ? DirectGeometryBlockSize : BlockSize;
        if (!TryAllocateFromPool(requirements.Size, requirements.Alignment, memoryTypeIndex, sizeLimit, isImage: false, out var block, out var offset))
            return false;

        VulkanResult.EnsureSuccess(vk.BindBufferMemory(device, handle, block.Memory, offset), "vkBindBufferMemory(block)");
        buffer.Memory = block.Memory;
        buffer.MemoryOffset = offset;
        buffer.Block = block;
        return true;
    }

    /// <summary>
    /// Binds an optimal-tiling <paramref name="handle"/> into a dedicated image-only memory block so texture streaming
    /// does not exhaust <c>maxMemoryAllocationCount</c> or violate <c>bufferImageGranularity</c>.
    /// </summary>
    public bool TryBindImage(Image handle, in MemoryRequirements requirements, uint memoryTypeIndex, ref SampledImage image)
    {
        if (requirements.Size > MaxPooledImageBytes)
            return false;
        if (!TryAllocateFromPool(requirements.Size, requirements.Alignment, memoryTypeIndex, BlockSize, isImage: true, out var block, out var offset))
            return false;

        VulkanResult.EnsureSuccess(vk.BindImageMemory(device, handle, block.Memory, offset), "vkBindImageMemory(block)");
        image.Memory = block.Memory;
        image.MemoryOffset = offset;
        image.AllocatedBytes = requirements.Size;
        image.Block = block;
        return true;
    }

    /// <summary>
    /// Size of the next block: as much as the pool already reserves for the same kind of resource, so small scenes stay small and
    /// large ones reach <paramref name="sizeLimit"/> after a few blocks.
    /// </summary>
    internal static ulong NextBlockSize(ulong reserved, ulong requested, ulong sizeLimit) =>
        Math.Min(sizeLimit, BitOperations.RoundUpToPowerOf2(Math.Max(MinBlockSize, Math.Max(reserved, requested))));

    private bool TryAllocateFromPool(
        ulong size,
        ulong rawAlignment,
        uint memoryTypeIndex,
        ulong sizeLimit,
        bool isImage,
        out VulkanMemoryBlock block,
        out ulong offset)
    {
        var alignment = Math.Max(rawAlignment, 1UL);
        var key = (memoryTypeIndex, isImage, sizeLimit);

        VulkanMemoryBlock? found = null;
        offset = 0;
        ulong reserved = 0;

        // 1. Try the open block for this memory type + resource kind first (fast path).
        if (_open.TryGetValue(key, out var openBlock) &&
            openBlock.TryAllocate(size, alignment, out offset))
        {
            found = openBlock;
        }
        else
        {
            // 2. Scan compatible blocks for coalesced free space before allocating another block.
            for (var i = 0; i < _blocks.Count; i++)
            {
                var candidate = _blocks[i];
                if (candidate.MemoryTypeIndex != memoryTypeIndex || candidate.IsImage != isImage || candidate.SizeLimit != sizeLimit)
                    continue;
                reserved += candidate.Size;
                if (!ReferenceEquals(candidate, openBlock) &&
                    candidate.TryAllocate(size, alignment, out offset))
                {
                    found = candidate;
                    break;
                }
            }
        }

        if (found is null)
        {
            var blockSize = NextBlockSize(reserved, size, sizeLimit);
            var allocateInfo = new MemoryAllocateInfo
            {
                SType = StructureType.MemoryAllocateInfo,
                AllocationSize = blockSize,
                MemoryTypeIndex = memoryTypeIndex
            };
            if (vk.AllocateMemory(device, &allocateInfo, null, out var memory) != Result.Success)
            {
                block = null!;
                return false;
            }
            if (openBlock is { Live: 0 })
                Free(openBlock);
            found = new VulkanMemoryBlock(this, memory, blockSize, memoryTypeIndex, sizeLimit, isImage);
            _blocks.Add(found);
            _open[key] = found;
            if (!found.TryAllocate(size, alignment, out offset))
            {
                block = null!;
                return false;
            }
        }

        block = found;
        return true;
    }

    public void Release(VulkanMemoryBlock block, ulong offset, ulong size)
    {
        block.ReturnRange(offset, size);
        if (block.Live > 0)
            return;
        var key = (block.MemoryTypeIndex, block.IsImage, block.SizeLimit);
        if (_open.TryGetValue(key, out var open) && ReferenceEquals(open, block))
        {
            // The open block keeps its allocation and starts over once it is empty.
            return;
        }
        Free(block);
    }

    /// <summary>Total bytes currently reserved across all live Vulkan device-memory blocks.</summary>
    public ulong TotalAllocatedBytes
    {
        get
        {
            ulong total = 0;
            for (var i = 0; i < _blocks.Count; i++)
                total += _blocks[i].Size;
            return total;
        }
    }

    /// <summary>Frees any block whose live suballocation count has reached zero, including idle open blocks.</summary>
    public int TrimEmptyBlocks()
    {
        var freed = 0;
        for (var i = _blocks.Count - 1; i >= 0; i--)
        {
            var block = _blocks[i];
            if (block.Live <= 0)
            {
                Free(block);
                freed++;
            }
        }
        return freed;
    }

    /// <summary>Frees every block; call before the device is destroyed.</summary>
    public void Destroy()
    {
        foreach (var block in _blocks)
            vk.FreeMemory(device, block.Memory, null);
        _blocks.Clear();
        _open.Clear();
    }

    private void Free(VulkanMemoryBlock block)
    {
        vk.FreeMemory(device, block.Memory, null);
        _blocks.Remove(block);
        var key = (block.MemoryTypeIndex, block.IsImage, block.SizeLimit);
        if (_open.TryGetValue(key, out var open) && ReferenceEquals(open, block))
            _open.Remove(key);
    }
}
