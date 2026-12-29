using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Stateless Vulkan texture image upload, mipmap generation, PBR material uniform upload,
/// and material descriptor set writer.
/// </summary>
internal static unsafe class VulkanTextureUploader
{
    // Sampled image slots of a material descriptor set: bindings 0-4 PBR maps, 6-7 splat arrays, 8 splat control map.
    // Binding 5 is the material uniform buffer.
    public const int MaterialImageBindingCount = 8;

    public static void DestroySampledImage(Vk vk, Device device, VulkanMeshUsageTracker meshUsage, in SampledImage image)
    {
        if (image.View.Handle != 0) vk.DestroyImageView(device, image.View, null);
        if (image.Handle.Handle != 0)
        {
            vk.DestroyImage(device, image.Handle, null);
            if (!image.ExcludeFromMeshUsage)
                meshUsage.TrackImageDestroyed();
        }
        if (image.Block is { } block)
        {
            block.Pool.Release(block, image.MemoryOffset, image.AllocatedBytes);
            if (!image.ExcludeFromMeshUsage)
                meshUsage.RecordFree(image.AllocatedBytes, staging: false);
        }
        else if (image.Memory.Handle != 0)
        {
            vk.FreeMemory(device, image.Memory, null);
            if (!image.ExcludeFromMeshUsage)
                meshUsage.RecordFree(image.AllocatedBytes, staging: false);
        }
    }

    public static DescriptorSetLayout CreateBaseColorLayout(Vk vk, Device device)
    {
        // Bindings 0-4: PBR maps, 5: material uniforms, 6-7: splat albedo/normal arrays, 8: splat control map.
        var bindings = stackalloc DescriptorSetLayoutBinding[9];
        for (uint b = 0; b < 9; b++)
        {
            bindings[b] = new DescriptorSetLayoutBinding
            {
                Binding = b,
                DescriptorType = b == 5 ? DescriptorType.UniformBuffer : DescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.FragmentBit
            };
        }
        var layoutInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 9,
            PBindings = bindings
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &layoutInfo, null, out var layout), "vkCreateDescriptorSetLayout(material PBR)");
        return layout;
    }

    public static void RecordImageUpload(
        Vk vk,
        PhysicalDevice physicalDevice,
        Device device,
        in PhysicalDeviceMemoryProperties memoryProperties,
        VulkanMeshUsageTracker meshUsage,
        bool bcCompressionEnabled,
        CommandBuffer command,
        in RgbaTextureImage source,
        ref SampledImage image,
        List<GpuBuffer> staging,
        bool arrayView = false,
        VulkanHostImageCopy? hostImageCopy = null,
        bool preferHostImageCopy = false,
        VulkanMemoryBlockPool? memoryBlocks = null,
        Silk.NET.Vulkan.Buffer packedBuffer = default, ulong packedOffset = 0)
    {
        if (preferHostImageCopy && hostImageCopy is { IsSupported: true } && hostImageCopy.CanUpload(in source, bcCompressionEnabled))
        {
            hostImageCopy.UploadImage(in memoryProperties, meshUsage, in source, ref image, arrayView, memoryBlocks);
            return;
        }

        if (preferHostImageCopy)
            hostImageCopy?.RecordStagingFallback((ulong)source.Pixels.Length);

        var width = (uint)source.Width;
        var height = (uint)source.Height;
        var layers = (uint)source.LayerCount;
        var format = VulkanTextureValidation.ToVulkanFormat(source.PixelFormat, source.ColorSpace);
        var formatProperties = vk.GetPhysicalDeviceFormatProperties(physicalDevice, format);

        var isCompressed = source.PixelFormat != TexturePixelFormat.Rgba8;
        if (isCompressed && (!bcCompressionEnabled || (formatProperties.OptimalTilingFeatures & FormatFeatureFlags.SampledImageBit) == 0))
            throw new NotSupportedException($"GPU does not support block-compressed texture format {source.PixelFormat} ({format}).");

        var generateMipsOnGpu = !isCompressed && source.MipCount == 1 && (width > 1 || height > 1) &&
            (formatProperties.OptimalTilingFeatures & FormatFeatureFlags.SampledImageFilterLinearBit) != 0 &&
            (formatProperties.OptimalTilingFeatures & FormatFeatureFlags.BlitSrcBit) != 0 &&
            (formatProperties.OptimalTilingFeatures & FormatFeatureFlags.BlitDstBit) != 0;
        var mipLevels = generateMipsOnGpu ? 1u + (uint)BitOperations.Log2(Math.Max(width, height)) : (uint)source.MipCount;

        var extent = new Extent3D(width, height, 1);
        var usage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit;
        if (generateMipsOnGpu && mipLevels > 1)
            usage |= ImageUsageFlags.TransferSrcBit;
        var info = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = format,
            Extent = extent,
            MipLevels = mipLevels,
            ArrayLayers = layers,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        VulkanResult.EnsureSuccess(vk.CreateImage(device, &info, null, out var handle), "vkCreateImage(texture)");
        image.Handle = handle;
        if (!image.ExcludeFromMeshUsage)
            meshUsage.TrackImageCreated();
        vk.GetImageMemoryRequirements(device, image.Handle, out var requirements);
        var memoryTypeIndex = VulkanBufferAllocator.FindMemoryType(in memoryProperties, requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit);
        if (memoryBlocks is null || !memoryBlocks.TryBindImage(image.Handle, in requirements, memoryTypeIndex, ref image))
        {
            var allocate = new MemoryAllocateInfo
            {
                SType = StructureType.MemoryAllocateInfo,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = memoryTypeIndex
            };
            VulkanResult.EnsureSuccess(vk.AllocateMemory(device, &allocate, null, out var memory), "vkAllocateMemory(texture)");
            image.Memory = memory;
            image.AllocatedBytes = allocate.AllocationSize;
            VulkanResult.EnsureSuccess(vk.BindImageMemory(device, image.Handle, image.Memory, 0), "vkBindImageMemory(texture)");
        }
        if (!image.ExcludeFromMeshUsage)
            meshUsage.RecordAllocation(image.AllocatedBytes, staging: false);

        var allMips = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, mipLevels, 0, layers);
        var view = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = image.Handle,
            ViewType = layers > 1 || arrayView ? ImageViewType.Type2DArray : ImageViewType.Type2D,
            Format = format,
            SubresourceRange = allMips
        };
        VulkanResult.EnsureSuccess(vk.CreateImageView(device, &view, null, out image.View), "vkCreateImageView(texture)");

        var stagingBuffer = packedBuffer.Handle != 0 ? packedBuffer :
            VulkanBufferAllocator.CreateStagingBuffer(vk, device, in memoryProperties, meshUsage, source.Pixels.Span, staging, memoryBlocks);
        var barrier = new ImageMemoryBarrier2
        {
            SType = StructureType.ImageMemoryBarrier2,
            SrcStageMask = PipelineStageFlags2.TopOfPipeBit,
            SrcAccessMask = AccessFlags2.None,
            DstStageMask = PipelineStageFlags2.TransferBit,
            DstAccessMask = AccessFlags2.TransferWriteBit,
            OldLayout = ImageLayout.Undefined,
            NewLayout = ImageLayout.TransferDstOptimal,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = image.Handle,
            SubresourceRange = allMips
        };
        var dep = new DependencyInfo
        {
            SType = StructureType.DependencyInfo,
            ImageMemoryBarrierCount = 1,
            PImageMemoryBarriers = &barrier
        };
        vk.CmdPipelineBarrier2(command, &dep);

        if (!generateMipsOnGpu)
        {
            var regions = stackalloc BufferImageCopy[(int)mipLevels];
            var bufferOffset = packedOffset;
            var curW = source.Width;
            var curH = source.Height;
            for (uint level = 0; level < mipLevels; level++)
            {
                // One copy per level covers every layer: the pixels are mip-major with the layers contiguous in a level.
                regions[level] = new BufferImageCopy
                {
                    BufferOffset = bufferOffset,
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, level, 0, layers),
                    ImageExtent = new Extent3D((uint)curW, (uint)curH, 1)
                };
                bufferOffset += (ulong)RgbaTextureImage.GetMipByteSize(curW, curH, source.PixelFormat) * layers;
                curW = Math.Max(1, curW >> 1);
                curH = Math.Max(1, curH >> 1);
            }
            vk.CmdCopyBufferToImage(command, stagingBuffer, image.Handle, ImageLayout.TransferDstOptimal, mipLevels, regions);
            barrier.SrcStageMask = PipelineStageFlags2.TransferBit;
            barrier.SrcAccessMask = AccessFlags2.TransferWriteBit;
            barrier.DstStageMask = PipelineStageFlags2.FragmentShaderBit;
            barrier.DstAccessMask = AccessFlags2.ShaderReadBit;
            barrier.OldLayout = ImageLayout.TransferDstOptimal;
            barrier.NewLayout = ImageLayout.ShaderReadOnlyOptimal;
            vk.CmdPipelineBarrier2(command, &dep);
            return;
        }

        var copy = new BufferImageCopy
        {
            BufferOffset = packedOffset,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, layers),
            ImageExtent = extent
        };
        vk.CmdCopyBufferToImage(command, stagingBuffer, image.Handle, ImageLayout.TransferDstOptimal, 1, &copy);

        if (mipLevels == 1)
        {
            barrier.SrcStageMask = PipelineStageFlags2.TransferBit;
            barrier.SrcAccessMask = AccessFlags2.TransferWriteBit;
            barrier.DstStageMask = PipelineStageFlags2.FragmentShaderBit;
            barrier.DstAccessMask = AccessFlags2.ShaderReadBit;
            barrier.OldLayout = ImageLayout.TransferDstOptimal;
            barrier.NewLayout = ImageLayout.ShaderReadOnlyOptimal;
            vk.CmdPipelineBarrier2(command, &dep);
            return;
        }

        var mipWidth = (int)width;
        var mipHeight = (int)height;
        barrier.SubresourceRange.LevelCount = 1;
        for (uint level = 1; level < mipLevels; level++)
        {
            barrier.SubresourceRange.BaseMipLevel = level - 1;
            barrier.OldLayout = ImageLayout.TransferDstOptimal;
            barrier.NewLayout = ImageLayout.TransferSrcOptimal;
            barrier.SrcStageMask = PipelineStageFlags2.TransferBit;
            barrier.SrcAccessMask = AccessFlags2.TransferWriteBit;
            barrier.DstStageMask = PipelineStageFlags2.TransferBit;
            barrier.DstAccessMask = AccessFlags2.TransferReadBit;
            vk.CmdPipelineBarrier2(command, &dep);

            var nextWidth = Math.Max(1, mipWidth >> 1);
            var nextHeight = Math.Max(1, mipHeight >> 1);
            var blit = new ImageBlit
            {
                SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, level - 1, 0, layers),
                DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, level, 0, layers)
            };
            blit.SrcOffsets[0] = new Offset3D(0, 0, 0);
            blit.SrcOffsets[1] = new Offset3D(mipWidth, mipHeight, 1);
            blit.DstOffsets[0] = new Offset3D(0, 0, 0);
            blit.DstOffsets[1] = new Offset3D(nextWidth, nextHeight, 1);
            vk.CmdBlitImage(command, image.Handle, ImageLayout.TransferSrcOptimal,
                image.Handle, ImageLayout.TransferDstOptimal, 1, &blit, Filter.Linear);

            barrier.OldLayout = ImageLayout.TransferSrcOptimal;
            barrier.NewLayout = ImageLayout.ShaderReadOnlyOptimal;
            barrier.SrcStageMask = PipelineStageFlags2.TransferBit;
            barrier.SrcAccessMask = AccessFlags2.TransferReadBit;
            barrier.DstStageMask = PipelineStageFlags2.FragmentShaderBit;
            barrier.DstAccessMask = AccessFlags2.ShaderReadBit;
            vk.CmdPipelineBarrier2(command, &dep);

            mipWidth = nextWidth;
            mipHeight = nextHeight;
        }

        barrier.SubresourceRange.BaseMipLevel = mipLevels - 1;
        barrier.OldLayout = ImageLayout.TransferDstOptimal;
        barrier.NewLayout = ImageLayout.ShaderReadOnlyOptimal;
        barrier.SrcStageMask = PipelineStageFlags2.TransferBit;
        barrier.SrcAccessMask = AccessFlags2.TransferWriteBit;
        barrier.DstStageMask = PipelineStageFlags2.FragmentShaderBit;
        barrier.DstAccessMask = AccessFlags2.ShaderReadBit;
        vk.CmdPipelineBarrier2(command, &dep);
    }

    public static void WriteMaterialDescriptor(
        Vk vk,
        Device device,
        DescriptorSetLayout baseColorLayout,
        VulkanSamplerCache samplerCache,
        VulkanDefaultTextures defaultTextures,
        SampledImage[] images,
        DescriptorPool descriptorPool,
        in GpuBuffer materialUniforms,
        DescriptorSet[] materialDescriptors,
        int materialIndex,
        in MeshMaterial material,
        ReadOnlySpan<MeshTexture> textures,
        ulong uniformOffset,
        ulong materialUniformStructSize)
    {
        var layout = baseColorLayout;
        var allocation = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = descriptorPool,
            DescriptorSetCount = 1,
            PSetLayouts = &layout
        };
        VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(device, &allocation, out materialDescriptors[materialIndex]),
            "vkAllocateDescriptorSets(material PBR)");
        var set = materialDescriptors[materialIndex];

        // imageInfos[0..4] feed bindings 0-4; imageInfos[5..7] feed the splat bindings 6-8.
        var imageInfos = stackalloc DescriptorImageInfo[MaterialImageBindingCount];
        imageInfos[0] = ResolveTexture(samplerCache, images, textures, material.BaseColorTextureIndex, defaultTextures.WhiteSrgbView);
        imageInfos[1] = ResolveTexture(samplerCache, images, textures, material.NormalTextureIndex, defaultTextures.FlatNormalView);
        imageInfos[2] = ResolveTexture(samplerCache, images, textures, material.MetallicRoughnessTextureIndex, defaultTextures.WhiteLinearView);
        imageInfos[3] = ResolveTexture(samplerCache, images, textures, material.OcclusionTextureIndex, defaultTextures.WhiteLinearView);
        imageInfos[4] = ResolveTexture(samplerCache, images, textures, material.EmissiveTextureIndex, defaultTextures.BlackView);
        imageInfos[5] = ResolveTexture(samplerCache, images, textures, material.SplatAlbedoTextureIndex, defaultTextures.ArrayView);
        imageInfos[6] = ResolveTexture(samplerCache, images, textures, material.SplatNormalTextureIndex, defaultTextures.ArrayView);
        imageInfos[7] = ResolveTexture(samplerCache, images, textures, material.SplatControlTextureIndex, defaultTextures.BlackView);

        var bufferInfo = new DescriptorBufferInfo
        {
            Buffer = materialUniforms.Handle,
            Offset = uniformOffset,
            Range = materialUniformStructSize
        };

        var writes = stackalloc WriteDescriptorSet[9];
        for (uint slot = 0; slot < MaterialImageBindingCount; slot++)
        {
            // Binding 5 is the uniform buffer, so image slots 5-7 land on bindings 6-8.
            var binding = slot < 5 ? slot : slot + 1;
            writes[binding] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = set,
                DstBinding = binding,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &imageInfos[slot]
            };
        }
        writes[5] = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = set,
            DstBinding = 5,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.UniformBuffer,
            PBufferInfo = &bufferInfo
        };
        vk.UpdateDescriptorSets(device, 9, writes, 0, null);

        static DescriptorImageInfo ResolveTexture(
            VulkanSamplerCache samplerCache,
            SampledImage[] images,
            ReadOnlySpan<MeshTexture> textures,
            int? textureIndex,
            ImageView fallback)
        {
            if (textureIndex is int index)
            {
                var tex = textures[index];
                return new DescriptorImageInfo
                {
                    Sampler = samplerCache.GetOrCreate(tex.Sampler),
                    ImageView = images[tex.ImageIndex].View,
                    ImageLayout = ImageLayout.ShaderReadOnlyOptimal
                };
            }
            return new DescriptorImageInfo
            {
                Sampler = samplerCache.GetOrCreate(default),
                ImageView = fallback,
                ImageLayout = ImageLayout.ShaderReadOnlyOptimal
            };
        }
    }

    public static void UploadSingleImageStandalone(
        Vk vk,
        PhysicalDevice physicalDevice,
        Device device,
        in PhysicalDeviceMemoryProperties memoryProperties,
        VulkanMeshUsageTracker meshUsage,
        bool bcCompressionEnabled,
        CommandPool commandPool,
        Queue graphicsQueue,
        ref Fence uploadFence,
        VulkanHostImageCopy? hostImageCopy,
        bool preferHostImageCopy,
        in RgbaTextureImage source,
        ref SampledImage image,
        bool arrayView = false,
        VulkanMemoryBlockPool? memoryBlocks = null)
    {
        if (preferHostImageCopy && hostImageCopy is { IsSupported: true } && hostImageCopy.CanUpload(in source, bcCompressionEnabled))
        {
            hostImageCopy.UploadImage(in memoryProperties, meshUsage, in source, ref image, arrayView, memoryBlocks);
            return;
        }

        var staging = new List<GpuBuffer>(1);
        CommandBuffer command = default;
        var succeeded = false;
        try
        {
            var allocateInfo = new CommandBufferAllocateInfo
            {
                SType = StructureType.CommandBufferAllocateInfo,
                CommandPool = commandPool,
                Level = CommandBufferLevel.Primary,
                CommandBufferCount = 1
            };
            VulkanResult.EnsureSuccess(vk.AllocateCommandBuffers(device, &allocateInfo, out command), "vkAllocateCommandBuffers(mip upload)");
            var beginInfo = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit
            };
            VulkanResult.EnsureSuccess(vk.BeginCommandBuffer(command, &beginInfo), "vkBeginCommandBuffer(mip upload)");

            // RecordImageUpload records staging uploads into command; pass memoryBlocks via CreateStagingBuffer helper if needed,
            // or let RecordImageUpload allocate staging directly.
            RecordImageUpload(
                vk, physicalDevice, device, in memoryProperties, meshUsage, bcCompressionEnabled,
                command, in source, ref image, staging, arrayView, hostImageCopy, preferHostImageCopy: false, memoryBlocks);
            hostImageCopy?.RecordStagingFallback((ulong)source.Pixels.Length);

            VulkanResult.EnsureSuccess(vk.EndCommandBuffer(command), "vkEndCommandBuffer(mip upload)");
            if (uploadFence.Handle == 0)
            {
                var fenceInfo = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
                VulkanResult.EnsureSuccess(vk.CreateFence(device, &fenceInfo, null, out uploadFence), "vkCreateFence(mip upload)");
            }
            VulkanResult.EnsureSuccess(vk.ResetFences(device, 1, ref uploadFence), "vkResetFences(mip upload)");
            var submitInfo = new SubmitInfo
            {
                SType = StructureType.SubmitInfo,
                CommandBufferCount = 1,
                PCommandBuffers = &command
            };
            VulkanResult.EnsureSuccess(vk.QueueSubmit(graphicsQueue, 1, &submitInfo, uploadFence), "vkQueueSubmit(mip upload)");
            VulkanResult.EnsureSuccess(vk.WaitForFences(device, 1, ref uploadFence, true, ulong.MaxValue), "vkWaitForFences(mip upload)");
            succeeded = true;
        }
        finally
        {
            if (command.Handle != 0)
                vk.FreeCommandBuffers(device, commandPool, 1, &command);
            foreach (var buffer in staging)
                VulkanBufferAllocator.DestroyBuffer(vk, device, meshUsage, in buffer);
            if (!succeeded)
            {
                DestroySampledImage(vk, device, meshUsage, in image);
                image = default;
            }
        }
    }

    public static void UpdateMaterialImageBindings(
        Vk vk,
        Device device,
        VulkanSamplerCache samplerCache,
        SampledImage[] images,
        DescriptorSet[] materialDescriptors,
        ReadOnlySpan<MeshMaterial> materials,
        ReadOnlySpan<MeshTexture> textures,
        int updatedImageIndex,
        float minLod = 0f)
    {
        var newView = images[updatedImageIndex].View;
        var imageInfos = stackalloc DescriptorImageInfo[MaterialImageBindingCount];
        var writes = stackalloc WriteDescriptorSet[MaterialImageBindingCount];

        for (var m = 0; m < materials.Length; m++)
        {
            var set = materialDescriptors[m];
            if (set.Handle == 0)
                continue;

            ref readonly var mat = ref materials[m];
            var writeCount = 0;

            TryAppendWrite(mat.BaseColorTextureIndex, 0u, textures, updatedImageIndex, newView, samplerCache, minLod, set, imageInfos, writes, ref writeCount);
            TryAppendWrite(mat.NormalTextureIndex, 1u, textures, updatedImageIndex, newView, samplerCache, minLod, set, imageInfos, writes, ref writeCount);
            TryAppendWrite(mat.MetallicRoughnessTextureIndex, 2u, textures, updatedImageIndex, newView, samplerCache, minLod, set, imageInfos, writes, ref writeCount);
            TryAppendWrite(mat.OcclusionTextureIndex, 3u, textures, updatedImageIndex, newView, samplerCache, minLod, set, imageInfos, writes, ref writeCount);
            TryAppendWrite(mat.EmissiveTextureIndex, 4u, textures, updatedImageIndex, newView, samplerCache, minLod, set, imageInfos, writes, ref writeCount);
            TryAppendWrite(mat.SplatAlbedoTextureIndex, 6u, textures, updatedImageIndex, newView, samplerCache, minLod, set, imageInfos, writes, ref writeCount);
            TryAppendWrite(mat.SplatNormalTextureIndex, 7u, textures, updatedImageIndex, newView, samplerCache, minLod, set, imageInfos, writes, ref writeCount);
            TryAppendWrite(mat.SplatControlTextureIndex, 8u, textures, updatedImageIndex, newView, samplerCache, minLod, set, imageInfos, writes, ref writeCount);

            if (writeCount > 0)
                vk.UpdateDescriptorSets(device, (uint)writeCount, writes, 0, null);
        }

        static void TryAppendWrite(
            int? textureIndex,
            uint binding,
            ReadOnlySpan<MeshTexture> textures,
            int targetImageIndex,
            ImageView newView,
            VulkanSamplerCache samplerCache,
            float minLod,
            DescriptorSet set,
            DescriptorImageInfo* imageInfos,
            WriteDescriptorSet* writes,
            ref int writeCount)
        {
            if (textureIndex is not int idx)
                return;
            var tex = textures[idx];
            if (tex.ImageIndex != targetImageIndex)
                return;

            imageInfos[writeCount] = new DescriptorImageInfo
            {
                Sampler = samplerCache.GetOrCreate(tex.Sampler, minLod),
                ImageView = newView,
                ImageLayout = ImageLayout.ShaderReadOnlyOptimal
            };
            writes[writeCount] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = set,
                DstBinding = binding,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &imageInfos[writeCount]
            };
            writeCount++;
        }
    }
}
