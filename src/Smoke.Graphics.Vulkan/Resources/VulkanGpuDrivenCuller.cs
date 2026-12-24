using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DrawIndirectCmd = Smoke.Graphics.Abstractions.DrawIndexedIndirectCommand;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// GPU-driven compute culling and compaction system (<c>gpu_cull.comp</c>) outputting compacted <see cref="GpuInstance"/>
/// vertex data and <see cref="DrawIndexedIndirectCommand"/> buffers consumed by <c>vkCmdDrawIndexedIndirect</c>.
/// </summary>
internal sealed unsafe class VulkanGpuDrivenCuller(IVulkanPassHost host, int maxFramesInFlight)
{
    public const int MaxBatches = 512;

    [InlineArray(6)]
    private struct FrustumPlaneArray
    {
        private Vector4 _first;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GpuCullFrameUniforms
    {
        public Matrix4x4 HiZWorldToClip;
        public FrustumPlaneArray FrustumPlanes;
        public Vector4 HiZParams;
        public Vector4 HiZExtent;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GpuCullPushConstants
    {
        public uint SrcOffset;
        public uint InstanceCount;
        public uint DstOffset;
        public uint CmdCountAndStart;
        public uint BatchIndex;
    }

    internal struct BatchDispatch
    {
        public uint SrcOffset;
        public uint InstanceCount;
        public uint DstOffset;
        public uint CmdStart;
        public uint CmdCount;
    }

    private readonly VulkanMappedBufferRing<GpuInstance> _srcInstanceRing =
        new(host, maxFramesInFlight, BufferUsageFlags.StorageBufferBit, "gpu cull src instances");
    private readonly VulkanMappedBufferRing<Vector4> _srcBoundsRing =
        new(host, maxFramesInFlight, BufferUsageFlags.StorageBufferBit, "gpu cull bounds");
    private readonly VulkanMappedBufferRing<GpuInstance> _culledInstanceRing =
        new(host, maxFramesInFlight, BufferUsageFlags.StorageBufferBit | BufferUsageFlags.VertexBufferBit, "gpu cull dst instances");
    private readonly VulkanMappedBufferRing<DrawIndirectCmd> _indirectCmdRing =
        new(host, maxFramesInFlight, BufferUsageFlags.StorageBufferBit | BufferUsageFlags.IndirectBufferBit, "gpu cull indirect cmds");
    private readonly VulkanMappedBufferRing<uint> _drawCountRing =
        new(host, maxFramesInFlight, BufferUsageFlags.StorageBufferBit | BufferUsageFlags.IndirectBufferBit, "gpu cull draw counts");
    private readonly VulkanUniformBufferRing<GpuCullFrameUniforms> _frameUniformRing =
        new(host, maxFramesInFlight, "gpu cull uniforms");

    private DescriptorSetLayout _setLayout;
    private PipelineLayout _pipelineLayout;
    private Pipeline _pipeline;
    private DescriptorPool _pool;
    private readonly DescriptorSet[] _sets = new DescriptorSet[maxFramesInFlight];
    private readonly bool[] _descriptorsBound = new bool[maxFramesInFlight];

    private Matrix4x4 _prevHiZWorldToClip = Matrix4x4.Identity;
    private Extent2D _prevRenderExtent;
    private bool _hasPrevCamera;

    private BatchDispatch[] _batches = new BatchDispatch[MaxBatches];
    private int _batchCount;
    private int _srcCursor;
    private int _cmdCursor;
    private int _lastRecordedSlot;

    private GpuInstance* _frameSrcPtr;
    private int _frameSrcCapacity;
    private Vector4* _frameSrcBoundsPtr;
    private DrawIndirectCmd* _frameIndirectCmdsPtr;
    private uint* _frameDrawCountsPtr;
    private int _frameIndirectCmdCapacity;

    public VkBuffer CurrentCulledInstanceBuffer => _culledInstanceRing.CurrentBuffer.Handle;
    public VkBuffer CurrentIndirectBuffer => _indirectCmdRing.CurrentBuffer.Handle;
    public int ActiveBatchCount => _batchCount;

    public void Create(PipelineCache pipelineCache, string? shaderOverrideDirectory = null)
    {
        var vk = host.Vk;
        var device = host.Device;

        var bindings = stackalloc DescriptorSetLayoutBinding[7]
        {
            new DescriptorSetLayoutBinding { Binding = 0, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 1, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 2, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 3, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 4, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 5, DescriptorType = DescriptorType.UniformBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new DescriptorSetLayoutBinding { Binding = 6, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }
        };
        var setInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 7,
            PBindings = bindings
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &setInfo, null, out _setLayout), "vkCreateDescriptorSetLayout(gpu cull)");

        var pushRange = new PushConstantRange { StageFlags = ShaderStageFlags.ComputeBit, Offset = 0, Size = (uint)sizeof(GpuCullPushConstants) };
        var setLayout = _setLayout;
        var pipeInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushRange
        };
        VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(device, &pipeInfo, null, out _pipelineLayout), "vkCreatePipelineLayout(gpu cull)");

        var sizes = stackalloc DescriptorPoolSize[3]
        {
            new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = (uint)(5 * maxFramesInFlight) },
            new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = (uint)maxFramesInFlight },
            new DescriptorPoolSize { Type = DescriptorType.UniformBuffer, DescriptorCount = (uint)maxFramesInFlight }
        };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = (uint)maxFramesInFlight,
            PoolSizeCount = 3,
            PPoolSizes = sizes
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorPool(device, &poolInfo, null, out _pool), "vkCreateDescriptorPool(gpu cull)");

        var layouts = stackalloc DescriptorSetLayout[maxFramesInFlight];
        for (var i = 0; i < maxFramesInFlight; i++)
            layouts[i] = _setLayout;
        var alloc = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = (uint)maxFramesInFlight,
            PSetLayouts = layouts
        };
        fixed (DescriptorSet* pSets = _sets)
            VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(device, &alloc, pSets), "vkAllocateDescriptorSets(gpu cull)");

        _frameUniformRing.Create();

        var module = VulkanShaderLoader.CreateModule(vk, device, "Smoke.Graphics.Vulkan.Shaders.gpu_cull.comp.spv", overrideDirectory: shaderOverrideDirectory);
        try
        {
            byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var info = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Layout = _pipelineLayout,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entry
                }
            };
            VulkanResult.EnsureSuccess(vk.CreateComputePipelines(device, pipelineCache, 1, &info, null, out _pipeline), "vkCreateComputePipelines(gpu cull)");
        }
        finally
        {
            vk.DestroyShaderModule(device, module, null);
        }
    }

    public void InvalidateDescriptors() => _descriptorsBound.AsSpan().Clear();

    public void BeginFrame(int slot, int maxSourceInstances, int maxIndirectCommands,
        in Matrix4x4 worldToClip, VulkanHiZPyramid hiZ, Extent2D activeRenderExtent, Extent2D maxRenderExtent)
    {
        _batchCount = 0;
        _srcCursor = 0;
        _cmdCursor = 0;
        _frameSrcCapacity = maxSourceInstances;
        _frameIndirectCmdCapacity = maxIndirectCommands;

        if (maxSourceInstances <= 0 || maxIndirectCommands <= 0)
        {
            _frameSrcPtr = null;
            _frameSrcBoundsPtr = null;
            _frameIndirectCmdsPtr = null;
            _frameDrawCountsPtr = null;
            return;
        }

        _frameSrcPtr = _srcInstanceRing.AcquireMappedPointer(slot, maxSourceInstances, out var srcGrew);
        _frameSrcBoundsPtr = _srcBoundsRing.AcquireMappedPointer(slot, maxSourceInstances, out var boundsGrew);
        _culledInstanceRing.AcquireMappedSpan(slot, maxSourceInstances, out var dstGrew);
        _frameIndirectCmdsPtr = _indirectCmdRing.AcquireMappedPointer(slot, maxIndirectCommands, out var cmdGrew);
        _frameDrawCountsPtr = _drawCountRing.AcquireMappedPointer(slot, MaxBatches, out var countGrew);

        // Extract 6 normalized row-vector frustum planes directly matching ViewFrustum conventions.
        var frameUniforms = default(GpuCullFrameUniforms);
        frameUniforms.HiZWorldToClip = _hasPrevCamera ? _prevHiZWorldToClip : worldToClip;
        var xCol = new Vector4(worldToClip.M11, worldToClip.M21, worldToClip.M31, worldToClip.M41);
        var yCol = new Vector4(worldToClip.M12, worldToClip.M22, worldToClip.M32, worldToClip.M42);
        var zCol = new Vector4(worldToClip.M13, worldToClip.M23, worldToClip.M33, worldToClip.M43);
        var wCol = new Vector4(worldToClip.M14, worldToClip.M24, worldToClip.M34, worldToClip.M44);
        frameUniforms.FrustumPlanes[0] = NormalizePlane(wCol + xCol);
        frameUniforms.FrustumPlanes[1] = NormalizePlane(wCol - xCol);
        frameUniforms.FrustumPlanes[2] = NormalizePlane(wCol + yCol);
        frameUniforms.FrustumPlanes[3] = NormalizePlane(wCol - yCol);
        frameUniforms.FrustumPlanes[4] = NormalizePlane(zCol);
        frameUniforms.FrustumPlanes[5] = NormalizePlane(wCol - zCol);

        var useHiZ = hiZ.HasValidHistory && _hasPrevCamera && hiZ.FullView.Handle != 0 &&
                     _prevRenderExtent.Width == activeRenderExtent.Width && _prevRenderExtent.Height == activeRenderExtent.Height;
        var hiZScaleX = (float)activeRenderExtent.Width / Math.Max(1u, hiZ.BaseWidth);
        var hiZScaleY = (float)activeRenderExtent.Height / Math.Max(1u, hiZ.BaseHeight);
        frameUniforms.HiZParams = new Vector4(useHiZ ? 1f : 0f, hiZScaleX, hiZScaleY, Math.Max(0, hiZ.MipCount - 1));
        frameUniforms.HiZExtent = new Vector4(activeRenderExtent.Width, activeRenderExtent.Height, hiZ.BaseWidth, hiZ.BaseHeight);
        _ = maxRenderExtent;
        _frameUniformRing.Write(slot, in frameUniforms);

        if (!_descriptorsBound[slot] || srcGrew || boundsGrew || dstGrew || cmdGrew || countGrew)
        {
            UpdateSlotDescriptor(slot, hiZ);
            _descriptorsBound[slot] = true;
        }
    }

    public int EnqueueBatch(
        ReadOnlySpan<ViewportMeshInstance> instances,
        ReadOnlySpan<int> candidateIndices,
        ReadOnlySpan<Smoke.Mathematics.ViewFrustum.TransformedBox> transformedBounds,
        in Smoke.Mathematics.BoundingBox3 meshBounds,
        ReadOnlySpan<MeshPrimitive> primitives,
        ReadOnlySpan<MeshMaterial> materials,
        out uint dstBaseOffset,
        out int batchIndex,
        out int opaqueCmdCount)
    {
        dstBaseOffset = 0;
        batchIndex = -1;
        opaqueCmdCount = 0;
        if (candidateIndices.IsEmpty || _batchCount >= _batches.Length)
            return -1;

        var count = candidateIndices.Length;
        if (_frameSrcPtr == null || _frameSrcBoundsPtr == null || _frameIndirectCmdsPtr == null ||
            _frameDrawCountsPtr == null || _srcCursor + count > _frameSrcCapacity)
            return -1;

        var cmdCount = 0;
        foreach (ref readonly var primitive in primitives)
        {
            if (materials[(int)primitive.MaterialIndex].AlphaMode != MaterialAlphaMode.Blend)
                cmdCount++;
        }
        if (cmdCount == 0 || _cmdCursor + cmdCount > _frameIndirectCmdCapacity)
            return -1;

        var srcStart = _srcCursor;
        var dstStart = srcStart; // Exact non-overlapping slice per batch inside compacted output buffer.
        for (var i = 0; i < count; i++)
        {
            var idx = candidateIndices[i];
            ref readonly var pose = ref instances[idx];
            _frameSrcPtr[srcStart + i] = GpuInstance.Pack(in pose, pose.Opacity);

            Vector3 center;
            float radius;
            if (!transformedBounds.IsEmpty)
            {
                transformedBounds[idx].GetAxisAlignedBounds(out var c, out var extent);
                center = c;
                radius = extent.Length();
            }
            else
            {
                var boxCenter = (meshBounds.Min + meshBounds.Max) * 0.5f;
                var boxExtent = (meshBounds.Max - meshBounds.Min) * 0.5f * Vector3.Abs(pose.Scale);
                center = Vector3.Transform(boxCenter * pose.Scale, pose.Orientation) + pose.Position;
                radius = boxExtent.Length();
            }
            _frameSrcBoundsPtr[srcStart + i] = new Vector4(center, MathF.Max(radius, 0.01f));
        }

        var cmdStart = _cmdCursor;
        var cmdWrite = cmdStart;
        foreach (ref readonly var primitive in primitives)
        {
            if (materials[(int)primitive.MaterialIndex].AlphaMode == MaterialAlphaMode.Blend)
                continue;
            _frameIndirectCmdsPtr[cmdWrite++] = new DrawIndirectCmd
            {
                IndexCount = primitive.IndexCount,
                InstanceCount = 0, // Populated on GPU via atomicAdd in gpu_cull.comp.
                FirstIndex = primitive.FirstIndex,
                VertexOffset = 0,
                FirstInstance = (uint)dstStart
            };
        }

        batchIndex = _batchCount;
        opaqueCmdCount = cmdCount;
        _frameDrawCountsPtr[batchIndex] = 0u;
        _batches[_batchCount++] = new BatchDispatch
        {
            SrcOffset = (uint)srcStart,
            InstanceCount = (uint)count,
            DstOffset = (uint)dstStart,
            CmdStart = (uint)cmdStart,
            CmdCount = (uint)cmdCount
        };

        _srcCursor += count;
        _cmdCursor += cmdCount;
        dstBaseOffset = (uint)dstStart;
        return cmdStart;
    }

    public void RecordComputeCulling(CommandBuffer cmd, int slot, in Matrix4x4 currentWorldToClip, Extent2D activeRenderExtent)
    {
        _prevHiZWorldToClip = currentWorldToClip;
        _prevRenderExtent = activeRenderExtent;
        _hasPrevCamera = true;
        _lastRecordedSlot = slot;

        if (_batchCount == 0 || _pipeline.Handle == 0)
            return;

        var vk = host.Vk;
        vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline);
        var set = _sets[slot];
        vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _pipelineLayout, 0, 1, &set, 0, null);

        for (var i = 0; i < _batchCount; i++)
        {
            ref readonly var b = ref _batches[i];
            var push = new GpuCullPushConstants
            {
                SrcOffset = b.SrcOffset,
                InstanceCount = b.InstanceCount,
                DstOffset = b.DstOffset,
                CmdCountAndStart = (b.CmdStart << 16) | (b.CmdCount & 0xFFFFu),
                BatchIndex = (uint)i
            };
            vk.CmdPushConstants(cmd, _pipelineLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(GpuCullPushConstants), &push);
            vk.CmdDispatch(cmd, (b.InstanceCount + 63u) / 64u, 1, 1);
        }

        var barriers = stackalloc BufferMemoryBarrier2[3]
        {
            new BufferMemoryBarrier2
            {
                SType = StructureType.BufferMemoryBarrier2,
                SrcStageMask = PipelineStageFlags2.ComputeShaderBit,
                SrcAccessMask = AccessFlags2.ShaderWriteBit,
                DstStageMask = PipelineStageFlags2.VertexInputBit | PipelineStageFlags2.DrawIndirectBit,
                DstAccessMask = AccessFlags2.VertexAttributeReadBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _culledInstanceRing.GetBuffer(slot).Handle,
                Offset = 0,
                Size = Vk.WholeSize
            },
            new BufferMemoryBarrier2
            {
                SType = StructureType.BufferMemoryBarrier2,
                SrcStageMask = PipelineStageFlags2.ComputeShaderBit,
                SrcAccessMask = AccessFlags2.ShaderWriteBit,
                DstStageMask = PipelineStageFlags2.VertexInputBit | PipelineStageFlags2.DrawIndirectBit,
                DstAccessMask = AccessFlags2.IndirectCommandReadBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _indirectCmdRing.GetBuffer(slot).Handle,
                Offset = 0,
                Size = Vk.WholeSize
            },
            new BufferMemoryBarrier2
            {
                SType = StructureType.BufferMemoryBarrier2,
                SrcStageMask = PipelineStageFlags2.ComputeShaderBit,
                SrcAccessMask = AccessFlags2.ShaderWriteBit,
                DstStageMask = PipelineStageFlags2.VertexInputBit | PipelineStageFlags2.DrawIndirectBit,
                DstAccessMask = AccessFlags2.IndirectCommandReadBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _drawCountRing.GetBuffer(slot).Handle,
                Offset = 0,
                Size = Vk.WholeSize
            }
        };
        var dep = new DependencyInfo
        {
            SType = StructureType.DependencyInfo,
            BufferMemoryBarrierCount = 3,
            PBufferMemoryBarriers = barriers
        };
        vk.CmdPipelineBarrier2(cmd, &dep);
    }

    public void RecordIndirectDraw(CommandBuffer cmd, int commandIndex)
    {
        var offset = (ulong)commandIndex * (ulong)sizeof(DrawIndirectCmd);
        host.Vk.CmdDrawIndexedIndirect(cmd, _indirectCmdRing.CurrentBuffer.Handle, offset, 1, (uint)sizeof(DrawIndirectCmd));
    }

    public void RecordIndirectDrawCount(CommandBuffer cmd, int batchIndex, int cmdStart, uint maxDrawCount, bool useIndirectCount, bool multiDrawIndirect)
    {
        if (maxDrawCount == 0 || cmdStart < 0)
            return;

        var cmdOffset = (ulong)cmdStart * (ulong)sizeof(DrawIndirectCmd);
        if (useIndirectCount && batchIndex >= 0)
        {
            var countOffset = (ulong)batchIndex * sizeof(uint);
            host.Vk.CmdDrawIndexedIndirectCount(
                cmd,
                _indirectCmdRing.CurrentBuffer.Handle,
                cmdOffset,
                _drawCountRing.CurrentBuffer.Handle,
                countOffset,
                maxDrawCount,
                (uint)sizeof(DrawIndirectCmd));
            return;
        }

        if (multiDrawIndirect)
        {
            host.Vk.CmdDrawIndexedIndirect(cmd, _indirectCmdRing.CurrentBuffer.Handle, cmdOffset, maxDrawCount, (uint)sizeof(DrawIndirectCmd));
            return;
        }

        for (var i = 0; i < maxDrawCount; i++)
            RecordIndirectDraw(cmd, cmdStart + i);
    }

    internal uint ReadLastIndirectInstanceCountForDiagnostics(int commandIndex)
    {
        if (commandIndex < 0 || commandIndex >= _cmdCursor)
            return 0;
        VulkanResult.EnsureSuccess(host.Vk.QueueWaitIdle(host.GraphicsQueue), "vkQueueWaitIdle(gpu cull diagnostics)");
        var span = _indirectCmdRing.AcquireMappedSpan(_lastRecordedSlot, _cmdCursor, out _);
        return span[commandIndex].InstanceCount;
    }

    internal uint ReadLastDrawCountForDiagnostics(int batchIndex)
    {
        if (batchIndex < 0 || batchIndex >= _batchCount)
            return 0;
        VulkanResult.EnsureSuccess(host.Vk.QueueWaitIdle(host.GraphicsQueue), "vkQueueWaitIdle(gpu cull draw count)");
        var span = _drawCountRing.AcquireMappedSpan(_lastRecordedSlot, _batchCount, out _);
        return span[batchIndex];
    }

    public void Destroy()
    {
        var vk = host.Vk;
        var device = host.Device;
        _descriptorsBound.AsSpan().Clear();
        _hasPrevCamera = false;
        if (_pipeline.Handle != 0) vk.DestroyPipeline(device, _pipeline, null);
        if (_pool.Handle != 0) vk.DestroyDescriptorPool(device, _pool, null);
        if (_pipelineLayout.Handle != 0) vk.DestroyPipelineLayout(device, _pipelineLayout, null);
        if (_setLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _setLayout, null);
        _pipeline = default;
        _pool = default;
        _pipelineLayout = default;
        _setLayout = default;
        _frameUniformRing.Destroy();
        _srcInstanceRing.DestroyAll();
        _srcBoundsRing.DestroyAll();
        _culledInstanceRing.DestroyAll();
        _indirectCmdRing.DestroyAll();
        _drawCountRing.DestroyAll();
    }

    private void UpdateSlotDescriptor(int slot, VulkanHiZPyramid hiZ)
    {
        var srcInfo = new DescriptorBufferInfo { Buffer = _srcInstanceRing.GetBuffer(slot).Handle, Offset = 0, Range = Vk.WholeSize };
        var boundsInfo = new DescriptorBufferInfo { Buffer = _srcBoundsRing.GetBuffer(slot).Handle, Offset = 0, Range = Vk.WholeSize };
        var dstInfo = new DescriptorBufferInfo { Buffer = _culledInstanceRing.GetBuffer(slot).Handle, Offset = 0, Range = Vk.WholeSize };
        var cmdInfo = new DescriptorBufferInfo { Buffer = _indirectCmdRing.GetBuffer(slot).Handle, Offset = 0, Range = Vk.WholeSize };
        var hizInfo = new DescriptorImageInfo { Sampler = hiZ.NearestSampler, ImageView = hiZ.FullView, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        var uboInfo = _frameUniformRing.GetBufferInfo(slot);
        var countInfo = new DescriptorBufferInfo { Buffer = _drawCountRing.GetBuffer(slot).Handle, Offset = 0, Range = Vk.WholeSize };

        var writes = stackalloc WriteDescriptorSet[7]
        {
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = _sets[slot], DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &srcInfo },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = _sets[slot], DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &boundsInfo },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = _sets[slot], DstBinding = 2, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &dstInfo },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = _sets[slot], DstBinding = 3, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &cmdInfo },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = _sets[slot], DstBinding = 4, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &hizInfo },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = _sets[slot], DstBinding = 5, DescriptorCount = 1, DescriptorType = DescriptorType.UniformBuffer, PBufferInfo = &uboInfo },
            new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = _sets[slot], DstBinding = 6, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &countInfo }
        };
        host.Vk.UpdateDescriptorSets(host.Device, 7, writes, 0, null);
    }

    private static Vector4 NormalizePlane(Vector4 plane)
    {
        var len = MathF.Sqrt(plane.X * plane.X + plane.Y * plane.Y + plane.Z * plane.Z);
        return len > 1e-8f ? plane / len : plane;
    }
}
