using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Reusable per-frame-in-flight ring of persistently mapped, host-visible GPU buffers.
/// Eliminates duplicated exponential growth, mapping, unmapping, and peak-byte tracking across
/// static instancing, skinned instancing, and joint palette storage buffers.
/// </summary>
internal sealed unsafe class VulkanMappedBufferRing<T>(
    IVulkanPassHost host,
    int maxFramesInFlight,
    BufferUsageFlags usage,
    string debugName)
    where T : unmanaged
{
    private readonly int[] _capacities = new int[maxFramesInFlight];
    private readonly GpuBuffer[] _buffers = new GpuBuffer[maxFramesInFlight];
    private readonly nint[] _mappedBySlot = new nint[maxFramesInFlight];
    private ulong _peakBytes;

    public GpuBuffer CurrentBuffer => _buffers[host.FrameIndex];

    public GpuBuffer GetBuffer(int slot) => _buffers[slot];

    public ulong GetByteLength(int slot) => (ulong)_capacities[slot] * (uint)sizeof(T);

    public VulkanInstanceResources Usage
    {
        get
        {
            var count = 0;
            ulong bytes = 0;
            for (var i = 0; i < _buffers.Length; i++)
            {
                if (_buffers[i].Memory.Handle != 0)
                {
                    count++;
                    bytes += _buffers[i].AllocatedBytes;
                }
            }
            return new(count, bytes, _peakBytes);
        }
    }

    public Span<T> AcquireMappedSpan(int slot, int requiredCount, out bool grew)
    {
        if (_capacities[slot] < requiredCount)
        {
            var capacity = Math.Max(requiredCount, _capacities[slot] * 2);
            GrowSlot(slot, capacity);
            _capacities[slot] = capacity;
            grew = true;
        }
        else
        {
            grew = false;
        }

        return new Span<T>((T*)_mappedBySlot[slot], requiredCount);
    }

    public T* AcquireMappedPointer(int slot, int requiredCount, out bool grew)
    {
        if (_capacities[slot] < requiredCount)
        {
            var capacity = Math.Max(requiredCount, _capacities[slot] * 2);
            GrowSlot(slot, capacity);
            _capacities[slot] = capacity;
            grew = true;
        }
        else
        {
            grew = false;
        }

        return (T*)_mappedBySlot[slot];
    }

    public void DestroyAll()
    {
        for (var i = 0; i < _buffers.Length; i++)
            DestroySlot(i);
    }

    private void GrowSlot(int slot, int capacity)
    {
        var replacement = new GpuBuffer { ExcludeFromMeshUsage = true };
        void* mapped = null;
        var size = (ulong)capacity * (uint)sizeof(T);
        var hostFlags = MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit;
        var preferredFlags = host.HasMemoryType(MemoryPropertyFlags.DeviceLocalBit | hostFlags)
            ? MemoryPropertyFlags.DeviceLocalBit | hostFlags
            : hostFlags;
        try
        {
            try
            {
                host.CreateBuffer(size, usage, preferredFlags, ref replacement);
            }
            catch when (preferredFlags != hostFlags)
            {
                host.DestroyBuffer(in replacement);
                replacement = new GpuBuffer { ExcludeFromMeshUsage = true };
                host.CreateBuffer(size, usage, hostFlags, ref replacement);
            }
            ulong liveBytes = replacement.AllocatedBytes;
            for (var i = 0; i < _buffers.Length; i++)
                liveBytes += _buffers[i].AllocatedBytes;
            _peakBytes = Math.Max(_peakBytes, liveBytes);
            var result = host.Vk.MapMemory(host.Device, replacement.Memory, 0, size, 0, &mapped);
            if (result != Result.Success)
                VulkanResult.EnsureSuccess(result, $"vkMapMemory({debugName})");
        }
        catch
        {
            host.DestroyBuffer(in replacement);
            throw;
        }

        // This frame slot's fence has completed before any write, growth, or retirement.
        DestroySlot(slot);
        _buffers[slot] = replacement;
        _mappedBySlot[slot] = (nint)mapped;
    }

    private void DestroySlot(int slot)
    {
        if (_mappedBySlot[slot] != 0)
            host.Vk.UnmapMemory(host.Device, _buffers[slot].Memory);
        host.DestroyBuffer(in _buffers[slot]);
        _buffers[slot] = default;
        _mappedBySlot[slot] = 0;
        _capacities[slot] = 0;
    }
}
