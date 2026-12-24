using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns the per-frame-in-flight storage-buffer descriptor sets (set 2) used by GPU skinning passes
/// to read joint palette matrices.
/// </summary>
internal sealed unsafe class VulkanJointPaletteDescriptors(IVulkanPassHost host, int maxFramesInFlight)
{
    private DescriptorSetLayout _layout;
    private DescriptorPool _pool;
    private readonly DescriptorSet[] _sets = new DescriptorSet[maxFramesInFlight];

    public DescriptorSetLayout Layout => _layout;
    public DescriptorSet CurrentSet => _sets[host.FrameIndex];

    public void Create()
    {
        var vk = host.Vk;
        var device = host.Device;
        var binding = new DescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = DescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.VertexBit
        };
        var layoutInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 1,
            PBindings = &binding
        };
        VulkanResult.EnsureSuccess(
            vk.CreateDescriptorSetLayout(device, &layoutInfo, null, out _layout),
            "vkCreateDescriptorSetLayout(joint palette)");

        var size = new DescriptorPoolSize
        {
            Type = DescriptorType.StorageBuffer,
            DescriptorCount = (uint)maxFramesInFlight
        };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = (uint)maxFramesInFlight,
            PoolSizeCount = 1,
            PPoolSizes = &size
        };
        VulkanResult.EnsureSuccess(
            vk.CreateDescriptorPool(device, &poolInfo, null, out _pool),
            "vkCreateDescriptorPool(joint palette)");

        var paletteLayouts = stackalloc DescriptorSetLayout[maxFramesInFlight];
        for (var i = 0; i < maxFramesInFlight; i++)
            paletteLayouts[i] = _layout;
        var allocation = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = (uint)maxFramesInFlight,
            PSetLayouts = paletteLayouts
        };
        fixed (DescriptorSet* sets = _sets)
            VulkanResult.EnsureSuccess(
                vk.AllocateDescriptorSets(device, &allocation, sets),
                "vkAllocateDescriptorSets(joint palette)");
    }

    public void UpdateBuffer(int slot, VkBuffer buffer)
    {
        var bufferInfo = new DescriptorBufferInfo
        {
            Buffer = buffer,
            Offset = 0,
            Range = Vk.WholeSize
        };
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _sets[slot],
            DstBinding = 0,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageBuffer,
            PBufferInfo = &bufferInfo
        };
        host.Vk.UpdateDescriptorSets(host.Device, 1, &write, 0, null);
    }

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        for (var i = 0; i < _sets.Length; i++)
            _sets[i] = default;
        if (_pool.Handle != 0)
            vk.DestroyDescriptorPool(device, _pool, null);
        _pool = default;
        if (_layout.Handle != 0)
            vk.DestroyDescriptorSetLayout(device, _layout, null);
        _layout = default;
    }
}
