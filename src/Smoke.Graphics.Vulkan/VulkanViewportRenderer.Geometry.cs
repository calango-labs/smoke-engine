using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(mesh);
        ValidateTextureBindings(mesh, images.Span, textures.Span);
        if (_device.Handle == 0)
            _pendingMesh = (mesh, images, textures);
        else
            UploadMesh(mesh, images.Span, textures.Span);

        _primaryMeshEnabled = true;
        _meshInstances = null;
        _followCamera = null;
        _meshBounds = GetMeshBounds(mesh);
        FitBounds(_meshBounds.Min, _meshBounds.Max);
        _shadowCascadeCache.InvalidateAll();
    }

    private void UploadMesh(MeshData mesh, ReadOnlySpan<RgbaTextureImage> images, ReadOnlySpan<MeshTexture> textures)
    {
        var start = Stopwatch.GetTimestamp();
        var nextGeometry = UploadGeometry(mesh.Vertices.Span, MemoryMarshal.AsBytes(mesh.Indices.Span),
            mesh.Materials.Span, images, textures, bounds: GetMeshBounds(mesh));
        PrepareMeshMetadata(nextGeometry, mesh);
        LastMeshUploadTicks = Stopwatch.GetTimestamp() - start;
        RetireGeometry(_geometry);
        _geometry = nextGeometry;
        _meshPrimitives = mesh.Primitives;
        _meshMaterials = mesh.Materials;
        _primaryHasSoftParticles = MeshBatch.HasSoftParticle(_meshMaterials.Span);
        _primaryIsPureTranslucent = MeshBatch.IsOnlyBlend(_meshMaterials.Span);
        MeshName = mesh.Name;
        _uploadedMesh = new(mesh.Name, mesh.Vertices.Length, mesh.Indices.Length);
    }

    private void FlushDeferredDisposals(bool forceAll = false)
    {
        if (_deferredDisposals.Flush(_submittedFrameCounter, forceAll) > 0)
            _memoryBlocks?.TrimEmptyBlocks();
    }

    private bool AreAllInFlightFencesSignaled() =>
        !_uploadedSinceLastFrame && _frameSync.AreAllInFlightFencesSignaled(_vk!, _device);

    private void WaitAllInFlightFences(string operation = "vkWaitForFences(all)")
    {
        _frameSync.WaitAllInFlightFences(_vk!, _device, operation);
        WaitForUploadsSinceLastFrame();
    }

    /// <summary>Releases geometry that no longer needs to be drawn, without waiting for frames in flight.</summary>
    /// <remarks>Frames submitted earlier may still read the geometry. When all in-flight fences are signalled nothing
    /// references it and it is destroyed now; otherwise it joins the deferred queue, which DrawFrame flushes once
    /// every frame that could reference it has completed.</remarks>
    private void RetireGeometry(MeshResources? geometry, bool defer = false)
    {
        if (geometry is null)
            return;
        geometry.ReleaseStreamingSlots();
        if (!defer && AreAllInFlightFencesSignaled())
        {
            geometry.Dispose();
            _memoryBlocks?.TrimEmptyBlocks();
        }
        else
        {
            RetireAfterFramesInFlight(geometry);
        }
    }

    /// <summary>Disposes a GPU resource once the frames submitted so far have completed. Nothing waits for them.</summary>
    private void RetireAfterFramesInFlight(IDisposable resource) =>
        _deferredDisposals.Enqueue(resource, _submittedFrameCounter + MaxFramesInFlight);

    /// <summary>Releases a replaced pass at once when the GPU is idle, such as while nothing is drawn, and otherwise defers it.</summary>
    private void RetirePass(IDisposable pass)
    {
        if (_device.Handle == 0 || AreAllInFlightFencesSignaled())
            pass.Dispose();
        else
            RetireAfterFramesInFlight(pass);
    }

    private void CreateSceneGeometry()
    {
        if (!_primaryMeshEnabled)
            return;
        if (_pendingMesh is { } pendingMesh)
        {
            UploadMesh(pendingMesh.Mesh, pendingMesh.Images.Span, pendingMesh.Textures.Span);
            _pendingMesh = null;
            return;
        }

        var mesh = new MeshData(MeshName, CubeVertices, CubeIndices);
        UploadMesh(mesh, default, default);
        _meshBounds = GetMeshBounds(mesh);
        if (_meshInstances is null)
            FitBounds(_meshBounds.Min, _meshBounds.Max);
        else
            PrepareInstanceBounds(in _meshBounds, _meshInstances, _primaryInstanceBounds);
    }

    private MeshResources UploadGeometry(ReadOnlySpan<MeshVertex> vertices, ReadOnlySpan<byte> indexData,
        ReadOnlySpan<MeshMaterial> materials, ReadOnlySpan<RgbaTextureImage> images, ReadOnlySpan<MeshTexture> textures,
        ReadOnlySpan<byte> skinData = default, MeshResources? sharedMaterials = null,
        BoundingBox3? bounds = null, MeshBatch? ownerBatch = null, SkinnedBatch? ownerSkinnedBatch = null)
    {
        var packed = ArrayPool<CompressedMeshVertex>.Shared.Rent(vertices.Length);
        try
        {
            var slice = packed.AsSpan(0, vertices.Length);
            CompressedMeshVertex.Pack(vertices, slice);
            return UploadGeometry(MemoryMarshal.AsBytes(slice), indexData, materials, images, textures, skinData, sharedMaterials,
                bounds, ownerBatch, ownerSkinnedBatch);
        }
        finally
        {
            ArrayPool<CompressedMeshVertex>.Shared.Return(packed);
        }
    }

    private MeshResources UploadGeometry(ReadOnlySpan<byte> vertexData, ReadOnlySpan<byte> indexData,
        ReadOnlySpan<MeshMaterial> materials, ReadOnlySpan<RgbaTextureImage> images, ReadOnlySpan<MeshTexture> textures,
        ReadOnlySpan<byte> skinData = default, MeshResources? sharedMaterials = null,
        BoundingBox3? bounds = null, MeshBatch? ownerBatch = null, SkinnedBatch? ownerSkinnedBatch = null)
    {
        var resources = sharedMaterials is not null
            ? new MeshResources(this, 0, sharedMaterials.MaterialDescriptors.Length) { OwnsMaterials = false }
            : new MeshResources(this, images.Length, materials.Length);
        if (sharedMaterials is not null)
        {
            sharedMaterials.MaterialDescriptors.CopyTo(resources.MaterialDescriptors, 0);
            resources.BindlessMaterialSlots = sharedMaterials.BindlessMaterialSlots;
            resources.AllOpaqueBindlessReady = sharedMaterials.AllOpaqueBindlessReady;
            resources.OpaqueCullMode = sharedMaterials.OpaqueCullMode;
            resources.OpaqueHasVertexNormals = sharedMaterials.OpaqueHasVertexNormals;
        }
        var staging = new List<GpuBuffer>(images.Length + 4);
        CommandBuffer uploadCommand = default;
        var uploaded = false;
        try
        {
            // Without textures, or when every texture uploads via Host Image Copy, unified memory needs no GPU copy command buffer.
            var allImagesHostCopy = sharedMaterials is null && AllImagesSupportHostCopy(images);
            var direct = _hostWritableDeviceMemory && (sharedMaterials is not null || images.IsEmpty || allImagesHostCopy);
            var bufferMemory = direct
                ? MemoryPropertyFlags.DeviceLocalBit | MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit
                : MemoryPropertyFlags.DeviceLocalBit;
            // Immutable host-written geometry can share blocks too. Map only the bound range of each buffer.
            CreateBuffer((ulong)vertexData.Length, BufferUsageFlags.VertexBufferBit | BufferUsageFlags.TransferDstBit,
                bufferMemory, ref resources.Vertices, suballocate: true);
            CreateBuffer((ulong)indexData.Length, BufferUsageFlags.IndexBufferBit | BufferUsageFlags.TransferDstBit,
                bufferMemory, ref resources.Indices, suballocate: true);
            if (!skinData.IsEmpty)
                CreateBuffer((ulong)skinData.Length, BufferUsageFlags.VertexBufferBit | BufferUsageFlags.TransferDstBit,
                    bufferMemory, ref resources.SkinWeights, suballocate: true);
            if (direct)
            {
                WriteGeometryBuffer(in resources.Vertices, vertexData);
                WriteGeometryBuffer(in resources.Indices, indexData);
                if (!skinData.IsEmpty)
                    WriteGeometryBuffer(in resources.SkinWeights, skinData);
                if (sharedMaterials is null)
                    RecordTextureUploads(default, resources, materials, images, textures, staging, bounds, ownerBatch, ownerSkinnedBatch);
                GeometryUploadCount++;
                uploaded = true;
                return resources;
            }

            if (_groupUploads)
            {
                var bytes = (ulong)vertexData.Length + (ulong)indexData.Length + (ulong)skinData.Length;
                if (sharedMaterials is null)
                    foreach (ref readonly var image in images)
                        bytes += TryGetSharedImage(in image, out _) ? 0 : ImageStride(InitialImage(in image).Pixels.Length);
                ReserveMeshStaging(bytes);
            }
            var vertexStaging = CreateStagingBuffer(vertexData, staging);
            var indexStaging = CreateStagingBuffer(indexData, staging);
            VkBuffer skinStaging = default;
            if (!skinData.IsEmpty)
                skinStaging = CreateStagingBuffer(skinData, staging);

            var allocateInfo = new CommandBufferAllocateInfo
            {
                SType = StructureType.CommandBufferAllocateInfo,
                CommandPool = _commandPool,
                Level = CommandBufferLevel.Primary,
                CommandBufferCount = 1
            };
            EnsureSuccess(_vk!.AllocateCommandBuffers(_device, &allocateInfo, out uploadCommand), "vkAllocateCommandBuffers(scene upload)");
            var beginInfo = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit
            };
            EnsureSuccess(_vk.BeginCommandBuffer(uploadCommand, &beginInfo), "vkBeginCommandBuffer(scene upload)");
            var vertexCopy = new BufferCopy { Size = (ulong)vertexData.Length };
            var indexCopy = new BufferCopy { Size = (ulong)indexData.Length };
            _vk.CmdCopyBuffer(uploadCommand, vertexStaging, resources.Vertices.Handle, 1, &vertexCopy);
            _vk.CmdCopyBuffer(uploadCommand, indexStaging, resources.Indices.Handle, 1, &indexCopy);
            if (!skinData.IsEmpty)
            {
                var skinCopy = new BufferCopy { Size = (ulong)skinData.Length };
                _vk.CmdCopyBuffer(uploadCommand, skinStaging, resources.SkinWeights.Handle, 1, &skinCopy);
            }
            VulkanDynamicRendering.MemoryBarrier2(
                _vk,
                uploadCommand,
                PipelineStageFlags2.TransferBit,
                AccessFlags2.TransferWriteBit,
                PipelineStageFlags2.VertexInputBit,
                AccessFlags2.VertexAttributeReadBit | AccessFlags2.IndexReadBit);
            if (sharedMaterials is null)
                RecordTextureUploads(uploadCommand, resources, materials, images, textures, staging, bounds, ownerBatch, ownerSkinnedBatch);
            EnsureSuccess(_vk.EndCommandBuffer(uploadCommand), "vkEndCommandBuffer(scene upload)");
            if (_groupUploads)
            {
                QueueMeshUpload(uploadCommand, staging);
                uploadCommand = default;
                staging.Clear();
            }
            else if (TrySubmitWithoutWaiting(uploadCommand, staging))
            {
                uploadCommand = default;
                staging = [];
            }
            else
            {
                SubmitMeshUploads(&uploadCommand, 1, ref _uploadFence);
                WaitForMeshUploads(ref _uploadFence);
            }
            GeometryUploadCount++;
            uploaded = true;
            return resources;
        }
        finally
        {
            if (uploadCommand.Handle != 0)
                _vk!.FreeCommandBuffers(_device, _commandPool, 1, &uploadCommand);
            ReturnOrDestroyStagingBuffers(staging);
            if (!_groupUploads)
                _memoryBlocks?.TrimEmptyBlocks();
            if (!uploaded)
                resources.Dispose();
        }
    }

    private VkBuffer CreateStagingBuffer(ReadOnlySpan<byte> data, List<GpuBuffer> staging)
    {
        var size = (ulong)data.Length;
        if (_stagingPool.TryRent(size, out var pooled))
        {
            VulkanBufferAllocator.WriteHostBuffer(_vk!, _device, pooled.Memory, data, pooled.MemoryOffset);
            staging.Add(pooled);
            return pooled.Handle;
        }
        return VulkanBufferAllocator.CreateStagingBuffer(_vk!, _device, in _memoryProperties, _meshUsage, data, staging, _memoryBlocks);
    }

    internal static BoundingBox3 GetMeshBounds(MeshData mesh)
    {
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        var sways = false;
        foreach (ref readonly var vertex in mesh.Vertices.Span)
        {
            var position = new Vector3(vertex.X, vertex.Y, vertex.Z);
            minimum = Vector3.Min(minimum, position);
            maximum = Vector3.Max(maximum, position);
            sways |= LimbSway.IsCoded(in vertex);
        }
        // Without the margin a plant at the edge of the screen would vanish with a swaying limb still in view.
        var margin = new Vector3(sways ? LimbSway.Reach : 0f);
        return new BoundingBox3(minimum - margin, maximum + margin);
    }

    private void FitBounds(Vector3 minimum, Vector3 maximum)
    {
        _previewCamera.FitBounds(minimum, maximum);
        _shadowBounds = new(minimum, maximum);
    }

    private void CreateBuffer(ulong size, BufferUsageFlags usage, MemoryPropertyFlags memoryProperties, ref GpuBuffer buffer,
        bool suballocate = false) =>
        VulkanBufferAllocator.CreateBuffer(_vk!, _device, in _memoryProperties, _meshUsage, size, usage, memoryProperties, ref buffer,
            suballocate ? _memoryBlocks : null);

    private void WriteGeometryBuffer(in GpuBuffer buffer, ReadOnlySpan<byte> data) =>
        VulkanBufferAllocator.WriteHostBuffer(_vk!, _device, buffer.Memory, data, buffer.MemoryOffset);

    private void WriteHostBuffer(DeviceMemory memory, ReadOnlySpan<byte> data) =>
        VulkanBufferAllocator.WriteHostBuffer(_vk!, _device, memory, data);

    private void DestroyBuffer(in GpuBuffer buffer) =>
        VulkanBufferAllocator.DestroyBuffer(_vk!, _device, _meshUsage, in buffer);

    private bool HasMemoryType(MemoryPropertyFlags requiredProperties) =>
        VulkanBufferAllocator.HasMemoryType(in _memoryProperties, requiredProperties);

    private uint FindMemoryType(uint typeFilter, MemoryPropertyFlags requiredProperties) =>
        VulkanBufferAllocator.FindMemoryType(in _memoryProperties, typeFilter, requiredProperties);

    private ShaderModule CreateShaderModule(string resourceName) =>
        VulkanShaderLoader.CreateModule(_vk!, _device, resourceName, overrideDirectory: _shaderOverrideDirectory);
}
