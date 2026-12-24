using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Persistently mapped, alignment-padded per-frame uniform buffer ring backed by a single host-coherent
/// Vulkan buffer. Excluded from mesh memory usage tracking.
/// </summary>
internal sealed unsafe class VulkanUniformBufferRing<T>(IVulkanPassHost host, int maxFramesInFlight, string debugLabel)
    where T : unmanaged
{
    private GpuBuffer _buffer;
    private ulong _stride;
    private byte* _mapped;

    public void Create()
    {
        var vk = host.Vk;
        var device = host.Device;
        _buffer.ExcludeFromMeshUsage = true;
        vk.GetPhysicalDeviceProperties(host.PhysicalDevice, out var deviceProps);
        var uboAlign = Math.Max(1UL, deviceProps.Limits.MinUniformBufferOffsetAlignment);
        var uboSize = (ulong)sizeof(T);
        _stride = (uboSize + uboAlign - 1) & ~(uboAlign - 1);
        var totalSize = _stride * (ulong)maxFramesInFlight;
        host.CreateBuffer(
            totalSize,
            BufferUsageFlags.UniformBufferBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
            ref _buffer);

        void* mapped = null;
        VulkanResult.EnsureSuccess(
            vk.MapMemory(device, _buffer.Memory, 0, totalSize, 0, &mapped),
            $"vkMapMemory({debugLabel})");
        _mapped = (byte*)mapped;
        for (var slot = 0; slot < maxFramesInFlight; slot++)
            *(T*)(_mapped + (nuint)((ulong)slot * _stride)) = default;
    }

    public DescriptorBufferInfo GetBufferInfo(int slot) => new()
    {
        Buffer = _buffer.Handle,
        Offset = (ulong)slot * _stride,
        Range = (ulong)sizeof(T)
    };

    public void Write(int slot, in T value) =>
        *(T*)(_mapped + (nuint)((ulong)slot * _stride)) = value;

    public void Destroy()
    {
        if (_mapped != null)
            host.Vk.UnmapMemory(host.Device, _buffer.Memory);
        _mapped = null;
        host.DestroyBuffer(in _buffer);
        _buffer = default;
        _stride = 0;
    }
}
