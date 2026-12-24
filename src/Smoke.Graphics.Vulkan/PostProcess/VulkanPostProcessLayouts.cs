using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns device-lifetime post-processing samplers (linear/nearest clamp), descriptor set layout,
/// and pipeline layout for the final HDR composite pass.
/// </summary>
internal sealed unsafe class VulkanPostProcessLayouts(IVulkanPassHost host)
{
    private Sampler _linearClampSampler;
    private Sampler _nearestClampSampler;
    private DescriptorSetLayout _postSetLayout;
    private PipelineLayout _postPipelineLayout;

    public Sampler LinearClampSampler => _linearClampSampler;
    public Sampler NearestClampSampler => _nearestClampSampler;
    public DescriptorSetLayout PostSetLayout => _postSetLayout;
    public PipelineLayout PostPipelineLayout => _postPipelineLayout;

    public void Create(uint postPushBytes)
    {
        var vk = host.Vk;
        var device = host.Device;

        var linearInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Linear,
            MinFilter = Filter.Linear,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MinLod = 0f,
            MaxLod = 16f
        };
        VulkanResult.EnsureSuccess(vk.CreateSampler(device, &linearInfo, null, out _linearClampSampler), "vkCreateSampler(post linear)");

        var nearestInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Nearest,
            MinFilter = Filter.Nearest,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MinLod = 0f,
            MaxLod = 1f
        };
        VulkanResult.EnsureSuccess(vk.CreateSampler(device, &nearestInfo, null, out _nearestClampSampler), "vkCreateSampler(post nearest)");

        _postSetLayout = CreatePostDescriptorSetLayout();
        _postPipelineLayout = CreatePipelineLayout(_postSetLayout, postPushBytes, "post");
    }

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        if (_postPipelineLayout.Handle != 0) vk.DestroyPipelineLayout(device, _postPipelineLayout, null);
        if (_postSetLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _postSetLayout, null);
        if (_nearestClampSampler.Handle != 0) vk.DestroySampler(device, _nearestClampSampler, null);
        if (_linearClampSampler.Handle != 0) vk.DestroySampler(device, _linearClampSampler, null);
        _postPipelineLayout = default;
        _postSetLayout = default;
        _nearestClampSampler = default;
        _linearClampSampler = default;
    }

    private DescriptorSetLayout CreatePostDescriptorSetLayout()
    {
        var bindings = stackalloc DescriptorSetLayoutBinding[7];
        for (uint i = 0; i < 5u; i++)
        {
            bindings[i] = new DescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = DescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.FragmentBit
            };
        }
        bindings[5] = new DescriptorSetLayoutBinding
        {
            Binding = 5,
            DescriptorType = DescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit
        };
        bindings[6] = new DescriptorSetLayoutBinding
        {
            Binding = 6,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit
        };
        var info = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 7,
            PBindings = bindings
        };
        VulkanResult.EnsureSuccess(host.Vk.CreateDescriptorSetLayout(host.Device, &info, null, out var layout), "vkCreateDescriptorSetLayout(post)");
        return layout;
    }

    private PipelineLayout CreatePipelineLayout(DescriptorSetLayout setLayout, uint pushBytes, string name)
    {
        var push = new PushConstantRange
        {
            StageFlags = ShaderStageFlags.FragmentBit,
            Offset = 0,
            Size = pushBytes
        };
        var info = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &push
        };
        VulkanResult.EnsureSuccess(host.Vk.CreatePipelineLayout(host.Device, &info, null, out var pipelineLayout), $"vkCreatePipelineLayout({name})");
        return pipelineLayout;
    }
}
