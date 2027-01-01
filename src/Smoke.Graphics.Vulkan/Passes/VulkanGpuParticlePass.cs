using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Optional compute-backed GPU particle simulation and indirect billboard rendering pass
/// (<c>gpu_particles.comp</c>, <c>gpu_particles.vert</c>, <c>gpu_particles.frag</c>).
/// Allocates zero GPU buffers, descriptors, or pipelines until <see cref="SetSystem"/> is called with a non-null description.
/// </summary>
internal sealed unsafe class VulkanGpuParticlePass(IVulkanPassHost host, int maxFramesInFlight) : IDisposable
{
    private const int ParticleBytes = 48; // 3 x vec4 (posAge, velLife, meta)
    private const int IndirectBytes = 20; // 5 x uint (vertexCount, instanceCount, firstVertex, firstInstance, spawnedCount)
    private const uint WorkgroupSize = 64u;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GpuParticleUniforms
    {
        public Vector4 OriginRadius;
        public Vector4 BaseDirSpread;
        public Vector4 GravityDrag;
        public Vector4 SpeedLife;
        public Vector4 StartColorScale;
        public Vector4 EndColorScale;
        public Vector4 OpacitySoftFlags;
        public Vector4 SimParams;
        public Vector4 BurstOriginScale;
        public Vector4 BurstMeta;
        public Vector4 FlipbookParams;
    }

    private readonly VulkanUniformBufferRing<GpuParticleUniforms> _uniforms = new(host, maxFramesInFlight, "gpu particle uniforms");
    private readonly DescriptorSet[] _computeSets = new DescriptorSet[maxFramesInFlight];
    private readonly DescriptorSet[] _graphicsSets = new DescriptorSet[maxFramesInFlight];
    private GpuBuffer _particleState = new() { ExcludeFromMeshUsage = true };
    private GpuBuffer _aliveIndices = new() { ExcludeFromMeshUsage = true };
    private GpuBuffer _indirectDraw = new() { ExcludeFromMeshUsage = true };
    private DescriptorSetLayout _computeSetLayout;
    private DescriptorSetLayout _graphicsSetLayout;
    private PipelineLayout _computeLayout;
    private PipelineLayout _graphicsLayout;
    private DescriptorPool _pool;
    private Pipeline _computePipeline;
    private Pipeline _graphicsPipeline;
    private GpuParticleSystemDescription? _description;
    private bool _needsStateClear;
    private float _pendingDeltaSeconds;
    private float _emitAccumulator;
    private uint _frameCounter;
    private bool _hasPendingBurst;
    private GpuParticleBurst _pendingBurst;

    public bool IsActive => _description is not null;
    public bool NeedsOpaqueDepth => _description is { SoftParticleDistance: > 0f };
    public PipelineLayout GraphicsLayout => _graphicsLayout;

    public DescriptorSet GetGraphicsDescriptorSet(int frameSlot) => _graphicsSets[frameSlot];

    /// <summary>Configures the particle system of a pass that no submitted frame has drawn.</summary>
    public void SetSystem(GpuParticleSystemDescription? description)
    {
        DestroyResources();
        _description = null;
        _pendingDeltaSeconds = 0f;
        _emitAccumulator = 0f;
        _hasPendingBurst = false;
        _pendingBurst = default;
        if (description is null)
            return;

        description.Validate();
        _description = description;
        _needsStateClear = true;
        _frameCounter = description.Seed == 0u ? 1u : description.Seed;
    }

    public void QueueBurst(in GpuParticleBurst burst)
    {
        if (_description is null || burst.Count <= 0)
            return;
        if (!float.IsFinite(burst.Origin.X) || !float.IsFinite(burst.Origin.Y) || !float.IsFinite(burst.Origin.Z))
            return;

        if (_hasPendingBurst)
        {
            _pendingBurst = burst with
            {
                Count = Math.Min(_pendingBurst.Count + burst.Count, _description.MaxParticles)
            };
        }
        else
        {
            _pendingBurst = burst with
            {
                Count = Math.Min(burst.Count, _description.MaxParticles)
            };
            _hasPendingBurst = true;
        }
    }

    public void AccumulateStep(float deltaSeconds)
    {
        if (_description is null || deltaSeconds <= 0f || !float.IsFinite(deltaSeconds))
            return;
        _pendingDeltaSeconds = MathF.Min(_pendingDeltaSeconds + deltaSeconds, 0.25f);
    }

    /// <summary>Lazily allocates buffers, descriptors, and pipelines only when active.</summary>
    public void Prepare(Format colorFormat, Format depthFormat, SampleCountFlags samples,
        DescriptorSetLayout sceneSetLayout, uint pushConstantSize)
    {
        if (_description is null)
            return;

        if (_particleState.Handle.Handle == 0)
            CreateBuffersAndDescriptors(_description.MaxParticles, sceneSetLayout, pushConstantSize);
        if (_computePipeline.Handle == 0)
            CreateComputePipeline();
        if (_graphicsPipeline.Handle == 0)
            CreateGraphicsPipeline(colorFormat, depthFormat, samples, _description.Additive);
    }

    /// <summary>Records the compute simulation and compaction pass before the render pass begins.</summary>
    public void RecordSimulation(CommandBuffer cmd, int frameSlot)
    {
        if (_description is null || _computePipeline.Handle == 0)
            return;

        var vk = host.Vk;
        var desc = _description;
        var dt = _pendingDeltaSeconds;
        _pendingDeltaSeconds = 0f;

        // Previous frame's indirect draw and vertex shader may still be reading these shared buffers.
        var preBarriers = stackalloc BufferMemoryBarrier[3];
        preBarriers[0] = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.None,
            DstAccessMask = AccessFlags.TransferWriteBit | AccessFlags.ShaderWriteBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _particleState.Handle,
            Offset = 0,
            Size = Vk.WholeSize
        };
        preBarriers[1] = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.None,
            DstAccessMask = AccessFlags.TransferWriteBit | AccessFlags.ShaderWriteBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _aliveIndices.Handle,
            Offset = 0,
            Size = Vk.WholeSize
        };
        preBarriers[2] = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.None,
            DstAccessMask = AccessFlags.TransferWriteBit | AccessFlags.ShaderWriteBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _indirectDraw.Handle,
            Offset = 0,
            Size = IndirectBytes
        };
        vk.CmdPipelineBarrier(cmd, PipelineStageFlags.DrawIndirectBit | PipelineStageFlags.VertexShaderBit,
            PipelineStageFlags.TransferBit | PipelineStageFlags.ComputeShaderBit,
            0, 0, null, 3, preBarriers, 0, null);

        if (_needsStateClear)
        {
            vk.CmdFillBuffer(cmd, _particleState.Handle, 0, Vk.WholeSize, 0u);
            var clearBarrier = new BufferMemoryBarrier
            {
                SType = StructureType.BufferMemoryBarrier,
                SrcAccessMask = AccessFlags.TransferWriteBit,
                DstAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _particleState.Handle,
                Offset = 0,
                Size = Vk.WholeSize
            };
            vk.CmdPipelineBarrier(cmd, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit,
                0, 0, null, 1, &clearBarrier, 0, null);
            _needsStateClear = false;
        }

        // Reset indirect draw command: vertexCount=6, instanceCount=0, firstVertex=0, firstInstance=0, spawnedCount=0.
        var initialCmd = stackalloc uint[5] { 6u, 0u, 0u, 0u, 0u };
        vk.CmdUpdateBuffer(cmd, _indirectDraw.Handle, 0, IndirectBytes, initialCmd);

        var resetBarrier = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.TransferWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _indirectDraw.Handle,
            Offset = 0,
            Size = IndirectBytes
        };
        vk.CmdPipelineBarrier(cmd, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit,
            0, 0, null, 1, &resetBarrier, 0, null);

        var continuousSpawn = 0;
        if (dt > 0f && desc.EmitRatePerSecond > 0f)
        {
            _emitAccumulator += desc.EmitRatePerSecond * dt;
            continuousSpawn = (int)MathF.Floor(_emitAccumulator);
            _emitAccumulator -= continuousSpawn;
        }

        var burstCount = 0;
        var burstOrigin = desc.Origin;
        var burstSpeedScale = 1f;
        var burstScaleMult = 1f;
        if (_hasPendingBurst)
        {
            burstCount = _pendingBurst.Count;
            burstOrigin = _pendingBurst.Origin;
            burstSpeedScale = float.IsFinite(_pendingBurst.SpeedScale) && _pendingBurst.SpeedScale > 0f ? _pendingBurst.SpeedScale : 1f;
            burstScaleMult = float.IsFinite(_pendingBurst.ScaleMultiplier) && _pendingBurst.ScaleMultiplier > 0f ? _pendingBurst.ScaleMultiplier : 1f;
            _hasPendingBurst = false;
            _pendingBurst = default;
        }

        var spawnBudget = Math.Min(continuousSpawn + burstCount, desc.MaxParticles);
        var fb = desc.Flipbook;
        var fbFlags = (fb.Loop ? 1u : 0u) | (fb.BlendFrames ? 2u : 0u) | (fb.RandomStartFrame ? 4u : 0u);
        var seedFloat = BitConverter.UInt32BitsToSingle(++_frameCounter);

        var uniforms = new GpuParticleUniforms
        {
            OriginRadius = new Vector4(desc.Origin, desc.SpawnRadius),
            BaseDirSpread = new Vector4(desc.BaseDirection, desc.SpreadRadians),
            GravityDrag = new Vector4(desc.Gravity, desc.Drag),
            SpeedLife = new Vector4(desc.MinSpeed, desc.MaxSpeed, desc.MinLifetimeSeconds, desc.MaxLifetimeSeconds),
            StartColorScale = new Vector4(desc.StartColor, desc.StartScale),
            EndColorScale = new Vector4(desc.EndColor, desc.EndScale),
            OpacitySoftFlags = new Vector4(desc.StartOpacity, desc.EndOpacity, desc.SoftParticleDistance, desc.Additive ? 1f : 0f),
            SimParams = new Vector4(dt, desc.MaxParticles, spawnBudget, seedFloat),
            BurstOriginScale = new Vector4(burstOrigin, burstScaleMult),
            BurstMeta = new Vector4(burstCount, burstSpeedScale, fb.ClampedColumns, fb.ClampedRows),
            FlipbookParams = new Vector4(fb.EffectiveFrameCount, fb.FramesPerSecond, fbFlags, 0f)
        };
        _uniforms.Write(frameSlot, in uniforms);

        var set = _computeSets[frameSlot];
        vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _computePipeline);
        vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _computeLayout, 0, 1, &set, 0, null);
        var groups = ((uint)desc.MaxParticles + WorkgroupSize - 1u) / WorkgroupSize;
        vk.CmdDispatch(cmd, groups, 1u, 1u);

        var postBarriers = stackalloc BufferMemoryBarrier[3];
        postBarriers[0] = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.ShaderWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _particleState.Handle,
            Offset = 0,
            Size = Vk.WholeSize
        };
        postBarriers[1] = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.ShaderWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _aliveIndices.Handle,
            Offset = 0,
            Size = Vk.WholeSize
        };
        postBarriers[2] = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.ShaderWriteBit,
            DstAccessMask = AccessFlags.IndirectCommandReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _indirectDraw.Handle,
            Offset = 0,
            Size = IndirectBytes
        };
        vk.CmdPipelineBarrier(cmd, PipelineStageFlags.ComputeShaderBit,
            PipelineStageFlags.DrawIndirectBit | PipelineStageFlags.VertexShaderBit,
            0, 0, null, 3, postBarriers, 0, null);
    }

    public void BindGraphics(CommandBuffer cmd)
    {
        if (_graphicsPipeline.Handle != 0)
            host.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, _graphicsPipeline);
    }

    public void RecordDraw(CommandBuffer cmd)
    {
        if (_graphicsPipeline.Handle != 0 && _indirectDraw.Handle.Handle != 0)
            host.Vk.CmdDrawIndirect(cmd, _indirectDraw.Handle, 0, 1u, IndirectBytes);
    }

    public void DestroyPipelines()
    {
        var vk = host.Vk;
        var device = host.Device;
        if (device.Handle == 0)
            return;
        if (_graphicsPipeline.Handle != 0)
        {
            vk.DestroyPipeline(device, _graphicsPipeline, null);
            _graphicsPipeline = default;
        }
        if (_computePipeline.Handle != 0)
        {
            vk.DestroyPipeline(device, _computePipeline, null);
            _computePipeline = default;
        }
    }

    public void Destroy() => DestroyResources();

    void IDisposable.Dispose() => Destroy();

    private void DestroyResources()
    {
        var vk = host.Vk;
        var device = host.Device;
        DestroyPipelines();
        if (device.Handle != 0)
        {
            if (_computePipeline.Handle != 0) { vk.DestroyPipeline(device, _computePipeline, null); _computePipeline = default; }
            if (_pool.Handle != 0) { vk.DestroyDescriptorPool(device, _pool, null); _pool = default; }
            if (_computeLayout.Handle != 0) { vk.DestroyPipelineLayout(device, _computeLayout, null); _computeLayout = default; }
            if (_graphicsLayout.Handle != 0) { vk.DestroyPipelineLayout(device, _graphicsLayout, null); _graphicsLayout = default; }
            if (_computeSetLayout.Handle != 0) { vk.DestroyDescriptorSetLayout(device, _computeSetLayout, null); _computeSetLayout = default; }
            if (_graphicsSetLayout.Handle != 0) { vk.DestroyDescriptorSetLayout(device, _graphicsSetLayout, null); _graphicsSetLayout = default; }
        }
        host.DestroyBuffer(in _particleState);
        _particleState = new() { ExcludeFromMeshUsage = true };
        host.DestroyBuffer(in _aliveIndices);
        _aliveIndices = new() { ExcludeFromMeshUsage = true };
        host.DestroyBuffer(in _indirectDraw);
        _indirectDraw = new() { ExcludeFromMeshUsage = true };
        _uniforms.Destroy();
        _computeSets.AsSpan().Clear();
        _graphicsSets.AsSpan().Clear();
    }

    private void CreateBuffersAndDescriptors(int maxParticles, DescriptorSetLayout sceneSetLayout, uint pushConstantSize)
    {
        var vk = host.Vk;
        var device = host.Device;

        _uniforms.Create();
        var stateBytes = (ulong)maxParticles * ParticleBytes;
        var aliveBytes = (ulong)maxParticles * sizeof(uint);
        host.CreateBuffer(stateBytes,
            BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.DeviceLocalBit, ref _particleState);
        host.CreateBuffer(aliveBytes,
            BufferUsageFlags.StorageBufferBit,
            MemoryPropertyFlags.DeviceLocalBit, ref _aliveIndices);
        host.CreateBuffer(IndirectBytes,
            BufferUsageFlags.StorageBufferBit | BufferUsageFlags.IndirectBufferBit | BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.DeviceLocalBit, ref _indirectDraw);

        var computeBindings = stackalloc DescriptorSetLayoutBinding[4];
        computeBindings[0] = new() { Binding = 0, DescriptorType = DescriptorType.UniformBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        computeBindings[1] = new() { Binding = 1, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        computeBindings[2] = new() { Binding = 2, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        computeBindings[3] = new() { Binding = 3, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        var computeLayoutInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 4,
            PBindings = computeBindings
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &computeLayoutInfo, null, out _computeSetLayout),
            "vkCreateDescriptorSetLayout(gpu particles compute)");

        var graphicsBindings = stackalloc DescriptorSetLayoutBinding[3];
        graphicsBindings[0] = new() { Binding = 0, DescriptorType = DescriptorType.UniformBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit };
        graphicsBindings[1] = new() { Binding = 1, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.VertexBit };
        graphicsBindings[2] = new() { Binding = 2, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.VertexBit };
        var graphicsLayoutInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 3,
            PBindings = graphicsBindings
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &graphicsLayoutInfo, null, out _graphicsSetLayout),
            "vkCreateDescriptorSetLayout(gpu particles graphics)");

        var compSetLayout = _computeSetLayout;
        var compPipeLayoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &compSetLayout
        };
        VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(device, &compPipeLayoutInfo, null, out _computeLayout),
            "vkCreatePipelineLayout(gpu particles compute)");

        var gfxSetLayouts = stackalloc DescriptorSetLayout[2] { _graphicsSetLayout, sceneSetLayout };
        var pushRange = new PushConstantRange
        {
            StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
            Offset = 0,
            Size = pushConstantSize
        };
        var gfxPipeLayoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 2,
            PSetLayouts = gfxSetLayouts,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushRange
        };
        VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(device, &gfxPipeLayoutInfo, null, out _graphicsLayout),
            "vkCreatePipelineLayout(gpu particles graphics)");

        var frames = (uint)maxFramesInFlight;
        var poolSizes = stackalloc DescriptorPoolSize[2];
        poolSizes[0] = new() { Type = DescriptorType.UniformBuffer, DescriptorCount = frames * 2u };
        poolSizes[1] = new() { Type = DescriptorType.StorageBuffer, DescriptorCount = frames * 5u };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = frames * 2u,
            PoolSizeCount = 2,
            PPoolSizes = poolSizes
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorPool(device, &poolInfo, null, out _pool),
            "vkCreateDescriptorPool(gpu particles)");

        var writes = stackalloc WriteDescriptorSet[7];
        for (var slot = 0; slot < maxFramesInFlight; slot++)
        {
            var cLayout = _computeSetLayout;
            var allocComp = new DescriptorSetAllocateInfo
            {
                SType = StructureType.DescriptorSetAllocateInfo,
                DescriptorPool = _pool,
                DescriptorSetCount = 1,
                PSetLayouts = &cLayout
            };
            VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(device, &allocComp, out _computeSets[slot]),
                "vkAllocateDescriptorSets(gpu particles compute)");

            var gLayout = _graphicsSetLayout;
            var allocGfx = new DescriptorSetAllocateInfo
            {
                SType = StructureType.DescriptorSetAllocateInfo,
                DescriptorPool = _pool,
                DescriptorSetCount = 1,
                PSetLayouts = &gLayout
            };
            VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(device, &allocGfx, out _graphicsSets[slot]),
                "vkAllocateDescriptorSets(gpu particles graphics)");

            var uboInfo = _uniforms.GetBufferInfo(slot);
            var stateInfo = new DescriptorBufferInfo { Buffer = _particleState.Handle, Offset = 0, Range = Vk.WholeSize };
            var aliveInfo = new DescriptorBufferInfo { Buffer = _aliveIndices.Handle, Offset = 0, Range = Vk.WholeSize };
            var indirectInfo = new DescriptorBufferInfo { Buffer = _indirectDraw.Handle, Offset = 0, Range = IndirectBytes };

            writes[0] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _computeSets[slot], DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.UniformBuffer, PBufferInfo = &uboInfo };
            writes[1] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _computeSets[slot], DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &stateInfo };
            writes[2] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _computeSets[slot], DstBinding = 2, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &aliveInfo };
            writes[3] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _computeSets[slot], DstBinding = 3, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &indirectInfo };
            writes[4] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _graphicsSets[slot], DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.UniformBuffer, PBufferInfo = &uboInfo };
            writes[5] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _graphicsSets[slot], DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &stateInfo };
            writes[6] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _graphicsSets[slot], DstBinding = 2, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &aliveInfo };
            vk.UpdateDescriptorSets(device, 7, writes, 0, null);
        }
    }

    private void CreateComputePipeline()
    {
        var vk = host.Vk;
        var device = host.Device;
        var module = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.gpu_particles.comp.spv");
        try
        {
            byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var info = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Layout = _computeLayout,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entry
                }
            };
            VulkanResult.EnsureSuccess(vk.CreateComputePipelines(device, host.PipelineCache, 1, &info, null, out _computePipeline),
                "vkCreateComputePipelines(gpu particles)");
        }
        finally
        {
            vk.DestroyShaderModule(device, module, null);
        }
    }

    private void CreateGraphicsPipeline(Format colorFormat, Format depthFormat, SampleCountFlags samples, bool additive)
    {
        var vk = host.Vk;
        var device = host.Device;
        var vertex = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.gpu_particles.vert.spv");
        ShaderModule fragment = default;
        try
        {
            fragment = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.gpu_particles.frag.spv");
            byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var stages = stackalloc PipelineShaderStageCreateInfo[2];
            stages[0] = new() { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.VertexBit, Module = vertex, PName = entry };
            stages[1] = new() { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.FragmentBit, Module = fragment, PName = entry };

            var vertexInput = new PipelineVertexInputStateCreateInfo { SType = StructureType.PipelineVertexInputStateCreateInfo };
            var assembly = new PipelineInputAssemblyStateCreateInfo
            {
                SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                Topology = PrimitiveTopology.TriangleList
            };
            var viewport = new PipelineViewportStateCreateInfo
            {
                SType = StructureType.PipelineViewportStateCreateInfo,
                ViewportCount = 1,
                ScissorCount = 1
            };
            var rasterization = new PipelineRasterizationStateCreateInfo
            {
                SType = StructureType.PipelineRasterizationStateCreateInfo,
                PolygonMode = PolygonMode.Fill,
                CullMode = CullModeFlags.None,
                FrontFace = FrontFace.CounterClockwise,
                LineWidth = 1f
            };
            var multisample = new PipelineMultisampleStateCreateInfo
            {
                SType = StructureType.PipelineMultisampleStateCreateInfo,
                RasterizationSamples = samples
            };
            var depth = new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = true,
                DepthWriteEnable = false,
                DepthCompareOp = CompareOp.Less
            };
            var attachment = new PipelineColorBlendAttachmentState
            {
                BlendEnable = true,
                SrcColorBlendFactor = BlendFactor.SrcAlpha,
                DstColorBlendFactor = additive ? BlendFactor.One : BlendFactor.OneMinusSrcAlpha,
                ColorBlendOp = BlendOp.Add,
                SrcAlphaBlendFactor = BlendFactor.One,
                DstAlphaBlendFactor = BlendFactor.OneMinusSrcAlpha,
                AlphaBlendOp = BlendOp.Add,
                ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit
            };
            var blend = new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = 1,
                PAttachments = &attachment
            };
            var dynamicStates = stackalloc DynamicState[2] { DynamicState.Viewport, DynamicState.Scissor };
            var dynamicState = new PipelineDynamicStateCreateInfo
            {
                SType = StructureType.PipelineDynamicStateCreateInfo,
                DynamicStateCount = 2,
                PDynamicStates = dynamicStates
            };
            var rendering = new PipelineRenderingCreateInfo
            {
                SType = StructureType.PipelineRenderingCreateInfo,
                ColorAttachmentCount = 1,
                PColorAttachmentFormats = &colorFormat,
                DepthAttachmentFormat = depthFormat,
                StencilAttachmentFormat = VulkanDynamicRendering.GetStencilFormat(depthFormat)
            };
            var info = new GraphicsPipelineCreateInfo
            {
                SType = StructureType.GraphicsPipelineCreateInfo,
                PNext = &rendering,
                StageCount = 2,
                PStages = stages,
                PVertexInputState = &vertexInput,
                PInputAssemblyState = &assembly,
                PViewportState = &viewport,
                PRasterizationState = &rasterization,
                PMultisampleState = &multisample,
                PDepthStencilState = &depth,
                PColorBlendState = &blend,
                PDynamicState = &dynamicState,
                Layout = _graphicsLayout
            };
            VulkanResult.EnsureSuccess(vk.CreateGraphicsPipelines(device, host.PipelineCache, 1, &info, null, out _graphicsPipeline),
                "vkCreateGraphicsPipelines(gpu particles)");
        }
        finally
        {
            if (fragment.Handle != 0) vk.DestroyShaderModule(device, fragment, null);
            vk.DestroyShaderModule(device, vertex, null);
        }
    }
}
