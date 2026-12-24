using Silk.NET.Core.Contexts;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Direct host-to-GPU optimal-tiling image upload path via Vulkan 1.4 core or
/// <c>VK_EXT_host_image_copy</c>, bypassing staging buffers and transfer command submissions.
/// </summary>
internal sealed unsafe class VulkanHostImageCopy : IDisposable
{
    private const int MaximumDirectMipLevels = 16;

    private readonly Vk _vk;
    private readonly PhysicalDevice _physicalDevice;
    private readonly Device _device;
    private readonly bool _useCore14;
    private readonly ExtHostImageCopy? _ext;
    private uint _queriedFormatsMask;
    private uint _supportedFormatsMask;

    public VulkanHostImageCopy(
        Vk vk,
        PhysicalDevice physicalDevice,
        Device device,
        bool supported,
        bool useCore14,
        ImageLayout copyDstLayout)
    {
        _vk = vk;
        _physicalDevice = physicalDevice;
        _device = device;
        IsSupported = supported && copyDstLayout != ImageLayout.Undefined;
        _useCore14 = useCore14;
        CopyDstLayout = copyDstLayout;

        if (IsSupported && !useCore14)
        {
            var deviceContext = new LamdaNativeContext(name => (nint)vk.GetDeviceProcAddr(device, name).Handle);
            _ext = new ExtHostImageCopy(deviceContext);
        }
    }

    public bool IsSupported { get; }
    public ImageLayout CopyDstLayout { get; }
    public long HostImageCopyUploads { get; private set; }
    public ulong HostImageCopyBytes { get; private set; }
    public long StagingFallbackUploads { get; private set; }
    public ulong StagingFallbackBytes { get; private set; }

    public void RecordStagingFallback(ulong bytes)
    {
        StagingFallbackUploads++;
        StagingFallbackBytes += bytes;
    }

    public bool CanUpload(in RgbaTextureImage source, bool bcCompressionEnabled)
    {
        if (!IsSupported || source.MipCount <= 0 || source.MipCount > MaximumDirectMipLevels)
            return false;

        var isCompressed = source.PixelFormat != TexturePixelFormat.Rgba8;
        if (isCompressed && !bcCompressionEnabled)
            return false;

        // GPU mipmap blitting requires TransferSrc/TransferDst command recording; defer single-mip uncompressed textures to staging.
        if (!isCompressed && source.MipCount == 1 && (source.Width > 1 || source.Height > 1))
            return false;

        return IsFormatSupported(source.PixelFormat, source.ColorSpace);
    }

    public void UploadImage(
        in PhysicalDeviceMemoryProperties memoryProperties,
        VulkanMeshUsageTracker meshUsage,
        in RgbaTextureImage source,
        ref SampledImage image,
        bool arrayView = false,
        VulkanMemoryBlockPool? memoryBlocks = null)
    {
        var width = (uint)source.Width;
        var height = (uint)source.Height;
        var mipLevels = (uint)source.MipCount;
        var layers = (uint)source.LayerCount;
        var format = VulkanTextureValidation.ToVulkanFormat(source.PixelFormat, source.ColorSpace);
        var allMips = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, mipLevels, 0, layers);

        try
        {
            var info = new ImageCreateInfo
            {
                SType = StructureType.ImageCreateInfo,
                ImageType = ImageType.Type2D,
                Format = format,
                Extent = new Extent3D(width, height, 1),
                MipLevels = mipLevels,
                ArrayLayers = layers,
                Samples = SampleCountFlags.Count1Bit,
                Tiling = ImageTiling.Optimal,
                Usage = ImageUsageFlags.SampledBit | ImageUsageFlags.HostTransferBit,
                SharingMode = SharingMode.Exclusive,
                InitialLayout = ImageLayout.Undefined
            };
            VulkanResult.EnsureSuccess(_vk.CreateImage(_device, &info, null, out var handle), "vkCreateImage(host copy)");
            image.Handle = handle;
            if (!image.ExcludeFromMeshUsage)
                meshUsage.TrackImageCreated();

            _vk.GetImageMemoryRequirements(_device, image.Handle, out var requirements);
            var memoryTypeIndex = VulkanBufferAllocator.FindMemoryType(in memoryProperties, requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit);
            if (memoryBlocks is null || !memoryBlocks.TryBindImage(image.Handle, in requirements, memoryTypeIndex, ref image))
            {
                var allocate = new MemoryAllocateInfo
                {
                    SType = StructureType.MemoryAllocateInfo,
                    AllocationSize = requirements.Size,
                    MemoryTypeIndex = memoryTypeIndex
                };
                VulkanResult.EnsureSuccess(_vk.AllocateMemory(_device, &allocate, null, out var memory), "vkAllocateMemory(host copy)");
                image.Memory = memory;
                image.AllocatedBytes = allocate.AllocationSize;
                VulkanResult.EnsureSuccess(_vk.BindImageMemory(_device, image.Handle, image.Memory, 0), "vkBindImageMemory(host copy)");
            }
            if (!image.ExcludeFromMeshUsage)
                meshUsage.RecordAllocation(image.AllocatedBytes, staging: false);

            var view = new ImageViewCreateInfo
            {
                SType = StructureType.ImageViewCreateInfo,
                Image = image.Handle,
                ViewType = layers > 1 || arrayView ? ImageViewType.Type2DArray : ImageViewType.Type2D,
                Format = format,
                SubresourceRange = allMips
            };
            VulkanResult.EnsureSuccess(_vk.CreateImageView(_device, &view, null, out image.View), "vkCreateImageView(host copy)");

            TransitionLayout(image.Handle, allMips, ImageLayout.Undefined, CopyDstLayout);

            var regions = stackalloc MemoryToImageCopy[(int)mipLevels];
            fixed (byte* basePtr = source.Pixels.Span)
            {
                var byteOffset = 0;
                var curW = source.Width;
                var curH = source.Height;
                for (uint level = 0; level < mipLevels; level++)
                {
                    regions[level] = new MemoryToImageCopy
                    {
                        SType = StructureType.MemoryToImageCopy,
                        PHostPointer = basePtr + byteOffset,
                        MemoryRowLength = 0,
                        MemoryImageHeight = 0,
                        ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, level, 0, layers),
                        ImageOffset = new Offset3D(0, 0, 0),
                        ImageExtent = new Extent3D((uint)curW, (uint)curH, 1)
                    };
                    byteOffset += RgbaTextureImage.GetMipByteSize(curW, curH, source.PixelFormat) * source.LayerCount;
                    curW = Math.Max(1, curW >> 1);
                    curH = Math.Max(1, curH >> 1);
                }

                var copyInfo = new CopyMemoryToImageInfo
                {
                    SType = StructureType.CopyMemoryToImageInfo,
                    Flags = HostImageCopyFlags.None,
                    DstImage = image.Handle,
                    DstImageLayout = CopyDstLayout,
                    RegionCount = mipLevels,
                    PRegions = regions
                };
                var copyResult = _useCore14
                    ? _vk.CopyMemoryToImage(_device, &copyInfo)
                    : _ext!.CopyMemoryToImage(_device, &copyInfo);
                VulkanResult.EnsureSuccess(copyResult, "vkCopyMemoryToImage");
            }

            if (CopyDstLayout != ImageLayout.ShaderReadOnlyOptimal)
                TransitionLayout(image.Handle, allMips, CopyDstLayout, ImageLayout.ShaderReadOnlyOptimal);

            HostImageCopyUploads++;
            HostImageCopyBytes += (ulong)source.Pixels.Length;
        }
        catch
        {
            VulkanTextureUploader.DestroySampledImage(_vk, _device, meshUsage, in image);
            image = default;
            throw;
        }
    }

    public void Dispose() => _ext?.Dispose();

    private void TransitionLayout(Image image, ImageSubresourceRange range, ImageLayout oldLayout, ImageLayout newLayout)
    {
        var transition = new HostImageLayoutTransitionInfo
        {
            SType = StructureType.HostImageLayoutTransitionInfo,
            Image = image,
            OldLayout = oldLayout,
            NewLayout = newLayout,
            SubresourceRange = range
        };
        var result = _useCore14
            ? _vk.TransitionImageLayout(_device, 1, &transition)
            : _ext!.TransitionImageLayout(_device, 1, &transition);
        VulkanResult.EnsureSuccess(result, "vkTransitionImageLayout");
    }

    private bool IsFormatSupported(TexturePixelFormat pixelFormat, TextureColorSpace colorSpace)
    {
        var bitIndex = ((int)pixelFormat << 1) | (int)colorSpace;
        if ((uint)bitIndex >= 32u)
            return false;

        var bit = 1u << bitIndex;
        if ((_queriedFormatsMask & bit) != 0u)
            return (_supportedFormatsMask & bit) != 0u;

        var format = VulkanTextureValidation.ToVulkanFormat(pixelFormat, colorSpace);
        var props3 = new FormatProperties3
        {
            SType = StructureType.FormatProperties3
        };
        var props2 = new FormatProperties2
        {
            SType = StructureType.FormatProperties2,
            PNext = &props3
        };
        _vk.GetPhysicalDeviceFormatProperties2(_physicalDevice, format, &props2);

        const FormatFeatureFlags2 required =
            FormatFeatureFlags2.SampledImageBit | FormatFeatureFlags2.HostImageTransferBit;
        var supported = (props3.OptimalTilingFeatures & required) == required;
        _queriedFormatsMask |= bit;
        if (supported)
            _supportedFormatsMask |= bit;
        return supported;
    }
}
