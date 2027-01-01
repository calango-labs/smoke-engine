using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Owns the swapchain-lifetime descriptor pool and descriptor sets for the final post-process composite pass.
/// </summary>
internal sealed unsafe class VulkanPostProcessDescriptors(IVulkanPassHost host) : IDisposable
{
    private DescriptorPool _pool;
    private DescriptorSet _postSet;
    private DescriptorSet _postFsrSet;
    private DescriptorSet _postDofSet;
    // The TAA-resolved post sets read the resolved history image k, or its motion-blurred copy.
    private readonly DescriptorSet[] _postTaaSets = new DescriptorSet[VulkanTaaTargets.Count];

    public DescriptorSet PostSet => _postSet;
    public DescriptorSet PostFsrSet => _postFsrSet;
    public DescriptorSet PostDofSet => _postDofSet;
    public DescriptorSet GetPostTaaSet(int resolved) => _postTaaSets[resolved];

    public void Create(
        VulkanPostProcessLayouts layouts,
        VulkanSsaoTargets ssaoTargets,
        VulkanBloomPyramid bloomPyramid,
        VulkanTaaTargets taaTargets,
        ImageView hdrColorView,
        ImageView sceneDepthSampledView,
        ImageView colorLut3DView,
        Sampler colorLut3DSampler,
        VkBuffer exposureBuffer,
        ulong exposureBufferBytes,
        ImageView fsrEasuView = default,
        ImageView dofView = default)
    {
        var vk = host.Vk;
        var device = host.Device;
        var hasFsr = fsrEasuView.Handle != 0;
        var hasDof = dofView.Handle != 0;
        var setCount = 1u + VulkanTaaTargets.Count + (hasFsr ? 1u : 0u) + (hasDof ? 1u : 0u);
        var samplerCount = setCount * 6u;
        var poolSizes = stackalloc DescriptorPoolSize[2]
        {
            new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = samplerCount },
            new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = setCount }
        };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = setCount,
            PoolSizeCount = 2,
            PPoolSizes = poolSizes
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorPool(device, &poolInfo, null, out _pool), "vkCreateDescriptorPool(post)");

        var linear = layouts.LinearClampSampler;
        var nearest = layouts.NearestClampSampler;

        _postSet = AllocateSet(layouts.PostSetLayout);
        WritePostSet(_postSet,
            [hdrColorView, bloomPyramid.GetMipView(0), ssaoTargets.ViewA, sceneDepthSampledView, colorLut3DView],
            [linear, linear, linear, nearest, colorLut3DSampler],
            exposureBuffer, exposureBufferBytes, ssaoTargets.ViewB, linear);

        for (var k = 0; k < VulkanTaaTargets.Count; k++)
        {
            _postTaaSets[k] = AllocateSet(layouts.PostSetLayout);
            WritePostSet(_postTaaSets[k],
                [taaTargets.GetView(k), bloomPyramid.GetMipView(0), ssaoTargets.ViewA, sceneDepthSampledView, colorLut3DView],
                [linear, linear, linear, nearest, colorLut3DSampler],
                exposureBuffer, exposureBufferBytes, ssaoTargets.ViewB, linear);
        }

        if (hasFsr)
        {
            _postFsrSet = AllocateSet(layouts.PostSetLayout);
            WritePostSet(_postFsrSet,
                [fsrEasuView, bloomPyramid.GetMipView(0), ssaoTargets.ViewA, sceneDepthSampledView, colorLut3DView],
                [nearest, linear, linear, nearest, colorLut3DSampler],
                exposureBuffer, exposureBufferBytes, ssaoTargets.ViewB, linear);
        }

        if (hasDof)
        {
            _postDofSet = AllocateSet(layouts.PostSetLayout);
            WritePostSet(_postDofSet,
                [dofView, bloomPyramid.GetMipView(0), ssaoTargets.ViewA, sceneDepthSampledView, colorLut3DView],
                [linear, linear, linear, nearest, colorLut3DSampler],
                exposureBuffer, exposureBufferBytes, ssaoTargets.ViewB, linear);
        }
    }

    public void Dispose() => Destroy();

    public void Destroy()
    {
        if (_pool.Handle != 0)
            host.Vk.DestroyDescriptorPool(host.Device, _pool, null);
        _pool = default;
        _postSet = default;
        _postFsrSet = default;
        _postDofSet = default;
        _postTaaSets.AsSpan().Clear();
    }

    private DescriptorSet AllocateSet(DescriptorSetLayout layout)
    {
        var allocInfo = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = 1,
            PSetLayouts = &layout
        };
        VulkanResult.EnsureSuccess(host.Vk.AllocateDescriptorSets(host.Device, &allocInfo, out var set), "vkAllocateDescriptorSets(post)");
        return set;
    }

    private void WritePostSet(
        DescriptorSet dstSet,
        ReadOnlySpan<ImageView> views,
        ReadOnlySpan<Sampler> samplers,
        VkBuffer exposureBuffer,
        ulong exposureBufferBytes,
        ImageView ssilView,
        Sampler ssilSampler)
    {
        var imageInfos = stackalloc DescriptorImageInfo[views.Length + 1];
        var writes = stackalloc WriteDescriptorSet[views.Length + 2];
        for (var i = 0; i < views.Length; i++)
        {
            imageInfos[i] = new DescriptorImageInfo
            {
                Sampler = samplers[i],
                ImageView = views[i],
                ImageLayout = ImageLayout.ShaderReadOnlyOptimal
            };
            writes[i] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = dstSet,
                DstBinding = (uint)i,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &imageInfos[i]
            };
        }
        var bufferInfo = new DescriptorBufferInfo
        {
            Buffer = exposureBuffer,
            Offset = 0,
            Range = exposureBufferBytes
        };
        writes[views.Length] = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = dstSet,
            DstBinding = (uint)views.Length,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageBuffer,
            PBufferInfo = &bufferInfo
        };
        imageInfos[views.Length] = new DescriptorImageInfo
        {
            Sampler = ssilSampler,
            ImageView = ssilView,
            ImageLayout = ImageLayout.ShaderReadOnlyOptimal
        };
        writes[views.Length + 1] = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = dstSet,
            DstBinding = (uint)(views.Length + 1),
            DescriptorCount = 1,
            DescriptorType = DescriptorType.CombinedImageSampler,
            PImageInfo = &imageInfos[views.Length]
        };
        host.Vk.UpdateDescriptorSets(host.Device, (uint)(views.Length + 2), writes, 0, null);
    }
}
