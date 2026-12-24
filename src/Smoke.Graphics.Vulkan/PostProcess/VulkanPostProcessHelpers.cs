using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Shared Vulkan helper routines for offscreen post-process images and HDR format selection.
/// </summary>
internal static unsafe class VulkanPostProcessHelpers
{
    public static void CreateImage2D(
        IVulkanPassHost host,
        Extent2D extent,
        Format format,
        uint mipLevels,
        ImageUsageFlags usage,
        ImageAspectFlags viewAspect,
        out Image image,
        out DeviceMemory memory,
        out ImageView view,
        string name,
        bool createDefaultView = true) =>
        CreateImage(host, ImageType.Type2D, new Extent3D(extent.Width, extent.Height, 1), format, mipLevels, usage, viewAspect,
            out image, out memory, out view, name, createDefaultView);

    public static void CreateImage(
        IVulkanPassHost host,
        ImageType type,
        Extent3D extent,
        Format format,
        uint mipLevels,
        ImageUsageFlags usage,
        ImageAspectFlags viewAspect,
        out Image image,
        out DeviceMemory memory,
        out ImageView view,
        string name,
        bool createDefaultView = true)
    {
        var vk = host.Vk;
        var device = host.Device;
        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = type,
            Format = format,
            Extent = extent,
            MipLevels = mipLevels,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        VulkanResult.EnsureSuccess(vk.CreateImage(device, &imageInfo, null, out image), $"vkCreateImage({name})");
        MemoryRequirements requirements = default;
        vk.GetImageMemoryRequirements(device, image, &requirements);
        var allocateInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = host.FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        VulkanResult.EnsureSuccess(vk.AllocateMemory(device, &allocateInfo, null, out memory), $"vkAllocateMemory({name})");
        VulkanResult.EnsureSuccess(vk.BindImageMemory(device, image, memory, 0), $"vkBindImageMemory({name})");
        view = default;
        if (createDefaultView)
        {
            var viewInfo = new ImageViewCreateInfo
            {
                SType = StructureType.ImageViewCreateInfo,
                Image = image,
                ViewType = type == ImageType.Type3D ? ImageViewType.Type3D : ImageViewType.Type2D,
                Format = format,
                SubresourceRange = new ImageSubresourceRange(viewAspect, 0, mipLevels, 0, 1)
            };
            VulkanResult.EnsureSuccess(vk.CreateImageView(device, &viewInfo, null, out view), $"vkCreateImageView({name})");
        }
    }

    public static Pipeline CreateComputePipeline(IVulkanPassHost host, PipelineLayout layout, string shaderResource, string name)
    {
        var module = host.CreateShaderModule(shaderResource);
        try
        {
            byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var info = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entry
                },
                Layout = layout
            };
            VulkanResult.EnsureSuccess(host.Vk.CreateComputePipelines(host.Device, host.PipelineCache, 1, &info, null, out var pipeline),
                $"vkCreateComputePipelines({name})");
            return pipeline;
        }
        finally
        {
            host.Vk.DestroyShaderModule(host.Device, module, null);
        }
    }
}
