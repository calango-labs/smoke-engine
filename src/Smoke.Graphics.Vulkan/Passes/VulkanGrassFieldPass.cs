using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Dense grass placed by compute every frame (<c>grass_field.comp</c>) with HiZ occlusion culling and workgroup compaction,
/// rendered as one indirect strip draw per LOD via dedicated GrassFlow-inspired vertex/fragment shaders and optional LOD0
/// directional shadow casting.
/// </summary>
internal sealed unsafe class VulkanGrassFieldPass(IVulkanPassHost host, int maxFramesInFlight) : IDisposable
{
    public const int LodCount = 3;
    private const int BladeBytes = 36;
    private const int RingCount = 5;
    // Ring 0 ends here and every ring doubles it, so the last one ends at 208 m.
    private const float FirstRingRadius = 13f;
    private static ReadOnlySpan<uint> LodCapacity => [80 * 1024, 176 * 1024, 224 * 1024];
    private static ReadOnlySpan<uint> LodSegments => [4, 2, 1];

    [InlineArray(6)]
    private struct Planes
    {
        private Vector4 _first;
    }

    [InlineArray(GrassFieldDescription.MaxInteractors)]
    private struct InteractorSpheres
    {
        private Vector4 _first;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GrassUniforms
    {
        public Matrix4x4 HiZWorldToClip;
        public Planes FrustumPlanes;
        public Vector4 HiZParams;
        public Vector4 HiZExtent;
        public Vector4 Eye;
        public Vector4 Ring;
        public Vector4 HeightInfo;
        public Vector4 Sizes;
        public Vector4 Blade;
        public Vector4 Capacity;
        public Vector4 RootColor;
        public Vector4 MidColor;
        public Vector4 TipColor;
        public Vector4 DryColor;
        public Vector4 BlossomColor;
        public Vector4 AccentColor;
        public Vector4 WindShading;
        public InteractorSpheres Interactors;
    }

    private readonly VulkanUniformBufferRing<GrassUniforms> _uniforms = new(host, maxFramesInFlight, "grass uniforms");
    private readonly VulkanMappedBufferRing<ushort> _heights = new(host, 1, BufferUsageFlags.StorageBufferBit, "grass heights");
    private readonly VulkanMappedBufferRing<byte> _cover = new(host, 1, BufferUsageFlags.StorageBufferBit, "grass cover");
    private readonly DescriptorSet[] _computeSets = new DescriptorSet[maxFramesInFlight];
    private readonly DescriptorSet[] _graphicsSets = new DescriptorSet[maxFramesInFlight];
    private readonly bool[] _hiZBound = new bool[maxFramesInFlight];
    private GpuBuffer _blades = new() { ExcludeFromMeshUsage = true };
    private GpuBuffer _arguments = new() { ExcludeFromMeshUsage = true };
    private DescriptorSetLayout _computeSetLayout;
    private DescriptorSetLayout _graphicsSetLayout;
    private PipelineLayout _computeLayout;
    private PipelineLayout _graphicsLayout;
    private DescriptorPool _pool;
    private Pipeline _compute;
    private Pipeline _graphics;
    private Pipeline _shadow;
    private GrassFieldDescription? _field;
    private InteractorSpheres _interactors;
    private int _interactorCount;
    private Matrix4x4 _prevHiZWorldToClip = Matrix4x4.Identity;
    private Extent2D _prevRenderExtent;
    private bool _hasPrevCamera;

    public bool IsActive => _field is not null;
    public bool CastsShadows => _field?.Style.CastShadows == true && _shadow.Handle != 0;
    public PipelineLayout GraphicsLayout => _graphicsLayout;

    public static uint Segments(int lod) => LodSegments[lod];

    public DescriptorSet GetGraphicsDescriptorSet(int slot) => _graphicsSets[slot];

    public void InvalidateHiZDescriptors()
    {
        _hiZBound.AsSpan().Clear();
        _hasPrevCamera = false;
    }

    /// <summary>An empty pass that keeps the interactors.</summary>
    public VulkanGrassFieldPass CreateSuccessor() => new(host, maxFramesInFlight)
    {
        _interactors = _interactors,
        _interactorCount = _interactorCount
    };

    /// <summary>Sets the field of a pass that no submitted frame has drawn.</summary>
    public void SetField(GrassFieldDescription? field)
    {
        DestroyResources();
        _field = null;
        if (field is null)
            return;
        // Rounded up to whole words: the shader reads both as uint arrays.
        var heights = field.Width * field.Depth;
        var cover = field.CoverSize * field.CoverSize;
        field.Heights.Span[..heights].CopyTo(_heights.AcquireMappedSpan(0, (heights + 1) & ~1, out _));
        field.Cover.Span[..cover].CopyTo(_cover.AcquireMappedSpan(0, (cover + 3) & ~3, out _));
        // The GPU has its own copy of the samples.
        _field = field with { Heights = default, Cover = default };
    }

    public void SetInteractors(ReadOnlySpan<Vector4> spheres)
    {
        _interactorCount = Math.Min(spheres.Length, GrassFieldDescription.MaxInteractors);
        for (var i = 0; i < _interactorCount; i++)
            _interactors[i] = spheres[i];
    }

    /// <summary>Creates what is missing: the graphics/shadow pipelines go away with the swapchain, the rest with the field.</summary>
    public void Prepare(Format colorFormat, Format depthFormat, SampleCountFlags samples, Format shadowDepthFormat,
        DescriptorSetLayout sceneSetLayout, uint sceneConstantsSize)
    {
        if (_blades.Handle.Handle == 0)
            CreateComputeResources(sceneSetLayout, sceneConstantsSize);
        if (_compute.Handle == 0)
            CreateComputePipeline();
        if (_graphics.Handle == 0)
            CreateGraphics(colorFormat, depthFormat, samples);
        if (_shadow.Handle == 0 && shadowDepthFormat != Format.Undefined)
            CreateShadow(shadowDepthFormat);
    }

    public void RecordPlacement(CommandBuffer command, int slot, in Matrix4x4 worldToClip, Vector3 worldEye,
        VulkanHiZPyramid hiZ, Extent2D activeRenderExtent)
    {
        var field = _field!;
        var style = field.Style;
        if (!_hiZBound[slot] && hiZ.FullView.Handle != 0)
        {
            UpdateHiZDescriptor(slot, hiZ);
            _hiZBound[slot] = true;
        }

        var useHiZ = hiZ.HasValidHistory && _hasPrevCamera && hiZ.FullView.Handle != 0 &&
                     _prevRenderExtent.Width == activeRenderExtent.Width && _prevRenderExtent.Height == activeRenderExtent.Height;
        var hiZScaleX = (float)activeRenderExtent.Width / Math.Max(1u, hiZ.BaseWidth);
        var hiZScaleY = (float)activeRenderExtent.Height / Math.Max(1u, hiZ.BaseHeight);

        // Blades that outlive a ring are jittered by up to half a cell of the last one, so every ring looks that much further.
        var margin = 0.5f * (1 << (RingCount - 1)) * style.Spacing;
        var cells = ((int)MathF.Ceiling(2f * (FirstRingRadius + margin) / style.Spacing) + 15) & ~15;
        var uniforms = new GrassUniforms
        {
            HiZWorldToClip = _hasPrevCamera ? _prevHiZWorldToClip : worldToClip,
            HiZParams = new(useHiZ ? 1f : 0f, hiZScaleX, hiZScaleY, Math.Max(0, hiZ.MipCount - 1)),
            HiZExtent = new(activeRenderExtent.Width, activeRenderExtent.Height, hiZ.BaseWidth, hiZ.BaseHeight),
            Eye = new(worldEye, style.Spacing),
            Ring = new(FirstRingRadius, RingCount, cells, field.HeightStep.X),
            HeightInfo = new(field.MinHeight, field.HeightRange, field.HeightStep.Y, field.CoverStep),
            Sizes = new(field.Width, field.Depth, field.CoverSize, _interactorCount),
            Blade = new(style.BladeHeight, style.BladeWidth, style.DryShare, style.BlossomShare),
            Capacity = new(LodCapacity[0], LodCapacity[1], LodCapacity[2], style.ClumpStrength),
            RootColor = new(style.RootColor, style.ViewSpaceThicken),
            MidColor = new(style.EffectiveMidColor, style.NormalRounding),
            TipColor = new(style.TipColor, style.Translucency),
            DryColor = new(style.DryColor, style.SpecularStrength),
            BlossomColor = new(style.BlossomColor, style.SpecularPower),
            AccentColor = new(style.AccentBlossomColor, style.ShadowSoftness),
            WindShading = new(style.AmbientOcclusion, style.WindGustStrength, style.WindFlutterStrength, style.BareGround),
            Interactors = _interactors
        };
        var x = new Vector4(worldToClip.M11, worldToClip.M21, worldToClip.M31, worldToClip.M41);
        var y = new Vector4(worldToClip.M12, worldToClip.M22, worldToClip.M32, worldToClip.M42);
        var z = new Vector4(worldToClip.M13, worldToClip.M23, worldToClip.M33, worldToClip.M43);
        var w = new Vector4(worldToClip.M14, worldToClip.M24, worldToClip.M34, worldToClip.M44);
        uniforms.FrustumPlanes[0] = Normalize(w + x);
        uniforms.FrustumPlanes[1] = Normalize(w - x);
        uniforms.FrustumPlanes[2] = Normalize(w + y);
        uniforms.FrustumPlanes[3] = Normalize(w - y);
        uniforms.FrustumPlanes[4] = Normalize(z);
        uniforms.FrustumPlanes[5] = Normalize(w - z);
        _uniforms.Write(slot, in uniforms);

        _prevHiZWorldToClip = worldToClip;
        _prevRenderExtent = activeRenderExtent;
        _hasPrevCamera = true;

        var vk = host.Vk;
        // The previous frame may still be drawing from the same buffers.
        Barrier(command, PipelineStageFlags2.DrawIndirectBit | PipelineStageFlags2.VertexInputBit, AccessFlags2.None,
            PipelineStageFlags2.TransferBit | PipelineStageFlags2.ComputeShaderBit, AccessFlags2.TransferWriteBit | AccessFlags2.ShaderWriteBit);
        var arguments = stackalloc DrawIndirectCommand[LodCount];
        for (var lod = 0; lod < LodCount; lod++)
            arguments[lod] = new DrawIndirectCommand { VertexCount = 2 * LodSegments[lod] + 2 };
        vk.CmdUpdateBuffer(command, _arguments.Handle, 0, (ulong)(sizeof(DrawIndirectCommand) * LodCount), arguments);
        Barrier(command, PipelineStageFlags2.TransferBit, AccessFlags2.TransferWriteBit,
            PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit);

        vk.CmdBindPipeline(command, PipelineBindPoint.Compute, _compute);
        var set = _computeSets[slot];
        vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, _computeLayout, 0, 1, &set, 0, null);
        for (var ring = 0u; ring < RingCount; ring++)
        {
            vk.CmdPushConstants(command, _computeLayout, ShaderStageFlags.ComputeBit, 0, sizeof(uint), &ring);
            vk.CmdDispatch(command, (uint)cells / 8, (uint)cells / 8, 1);
        }
        Barrier(command, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderWriteBit,
            PipelineStageFlags2.DrawIndirectBit | PipelineStageFlags2.VertexInputBit,
            AccessFlags2.IndirectCommandReadBit | AccessFlags2.VertexAttributeReadBit);
    }

    /// <summary>Binds the colour blade pipeline.</summary>
    public void Bind(CommandBuffer command) => host.Vk.CmdBindPipeline(command, PipelineBindPoint.Graphics, _graphics);

    /// <summary>Binds the depth-only shadow caster blade pipeline.</summary>
    public void BindShadow(CommandBuffer command) => host.Vk.CmdBindPipeline(command, PipelineBindPoint.Graphics, _shadow);

    public void RecordDraw(CommandBuffer command, int lod)
    {
        var offset = 0ul;
        for (var i = 0; i < lod; i++)
            offset += LodCapacity[i] * (ulong)BladeBytes;
        var buffer = _blades.Handle;
        host.Vk.CmdBindVertexBuffers(command, 0, 1, &buffer, &offset);
        host.Vk.CmdDrawIndirect(command, _arguments.Handle, (ulong)(lod * sizeof(DrawIndirectCommand)), 1, (uint)sizeof(DrawIndirectCommand));
    }

    public void DestroyPipelines()
    {
        var vk = host.Vk;
        var device = host.Device;
        if (device.Handle != 0)
        {
            if (_graphics.Handle != 0)
                vk.DestroyPipeline(device, _graphics, null);
            if (_shadow.Handle != 0)
                vk.DestroyPipeline(device, _shadow, null);
            if (_compute.Handle != 0)
                vk.DestroyPipeline(device, _compute, null);
        }
        _graphics = default;
        _shadow = default;
        _compute = default;
    }

    void IDisposable.Dispose() => Destroy();

    public void Destroy()
    {
        DestroyResources();
        DestroyPipelines();
        _field = null;
    }

    private void DestroyResources()
    {
        DestroyPipelines();
        _heights.DestroyAll();
        _cover.DestroyAll();
        InvalidateHiZDescriptors();
        if (_blades.Handle.Handle == 0 && _pool.Handle == 0 && _computeLayout.Handle == 0 && _compute.Handle == 0)
            return;
        var vk = host.Vk;
        var device = host.Device;
        if (device.Handle != 0)
        {
            if (_compute.Handle != 0) vk.DestroyPipeline(device, _compute, null);
            if (_pool.Handle != 0) vk.DestroyDescriptorPool(device, _pool, null);
            if (_computeLayout.Handle != 0) vk.DestroyPipelineLayout(device, _computeLayout, null);
            if (_graphicsLayout.Handle != 0) vk.DestroyPipelineLayout(device, _graphicsLayout, null);
            if (_computeSetLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _computeSetLayout, null);
            if (_graphicsSetLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _graphicsSetLayout, null);
        }
        _uniforms.Destroy();
        host.DestroyBuffer(in _blades);
        host.DestroyBuffer(in _arguments);
        _blades = new() { ExcludeFromMeshUsage = true };
        _arguments = new() { ExcludeFromMeshUsage = true };
        _compute = default;
        _computeLayout = default;
        _graphicsLayout = default;
        _computeSetLayout = default;
        _graphicsSetLayout = default;
        _pool = default;
    }

    private void UpdateHiZDescriptor(int slot, VulkanHiZPyramid hiZ)
    {
        var imageInfo = new DescriptorImageInfo
        {
            Sampler = hiZ.NearestSampler,
            ImageView = hiZ.FullView,
            ImageLayout = ImageLayout.ShaderReadOnlyOptimal
        };
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _computeSets[slot],
            DstBinding = 5,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.CombinedImageSampler,
            PImageInfo = &imageInfo
        };
        host.Vk.UpdateDescriptorSets(host.Device, 1, &write, 0, null);
    }

    private void CreateComputeResources(DescriptorSetLayout sceneSetLayout, uint sceneConstantsSize)
    {
        var vk = host.Vk;
        var device = host.Device;
        var blades = (ulong)(LodCapacity[0] + LodCapacity[1] + LodCapacity[2]);
        host.CreateBuffer(blades * BladeBytes, BufferUsageFlags.StorageBufferBit | BufferUsageFlags.VertexBufferBit,
            MemoryPropertyFlags.DeviceLocalBit, ref _blades);
        host.CreateBuffer((ulong)(sizeof(DrawIndirectCommand) * LodCount),
            BufferUsageFlags.StorageBufferBit | BufferUsageFlags.IndirectBufferBit | BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.DeviceLocalBit, ref _arguments);
        _uniforms.Create();

        var computeBindings = stackalloc DescriptorSetLayoutBinding[6];
        for (var i = 0u; i < 5; i++)
        {
            computeBindings[i] = new DescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = i == 0 ? DescriptorType.UniformBuffer : DescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.ComputeBit
            };
        }
        computeBindings[5] = new DescriptorSetLayoutBinding
        {
            Binding = 5,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.ComputeBit
        };
        var computeSetInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 6,
            PBindings = computeBindings
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &computeSetInfo, null, out _computeSetLayout),
            "vkCreateDescriptorSetLayout(grass compute)");

        var graphicsBinding = new DescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = DescriptorType.UniformBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit
        };
        var graphicsSetInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 1,
            PBindings = &graphicsBinding
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(device, &graphicsSetInfo, null, out _graphicsSetLayout),
            "vkCreateDescriptorSetLayout(grass graphics)");

        var computeSetLayout = _computeSetLayout;
        var computePush = new PushConstantRange { StageFlags = ShaderStageFlags.ComputeBit, Size = sizeof(uint) };
        var computeLayoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &computeSetLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &computePush
        };
        VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(device, &computeLayoutInfo, null, out _computeLayout),
            "vkCreatePipelineLayout(grass compute)");

        var graphicsSetLayouts = stackalloc DescriptorSetLayout[2] { _graphicsSetLayout, sceneSetLayout };
        var graphicsPush = new PushConstantRange
        {
            StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
            Offset = 0,
            Size = sceneConstantsSize
        };
        var graphicsLayoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 2,
            PSetLayouts = graphicsSetLayouts,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &graphicsPush
        };
        VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(device, &graphicsLayoutInfo, null, out _graphicsLayout),
            "vkCreatePipelineLayout(grass graphics)");

        var sizes = stackalloc DescriptorPoolSize[3]
        {
            new DescriptorPoolSize { Type = DescriptorType.UniformBuffer, DescriptorCount = (uint)(2 * maxFramesInFlight) },
            new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = (uint)(4 * maxFramesInFlight) },
            new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = (uint)maxFramesInFlight }
        };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = (uint)(2 * maxFramesInFlight),
            PoolSizeCount = 3,
            PPoolSizes = sizes
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorPool(device, &poolInfo, null, out _pool), "vkCreateDescriptorPool(grass)");

        var computeLayouts = stackalloc DescriptorSetLayout[maxFramesInFlight];
        var graphicsLayouts = stackalloc DescriptorSetLayout[maxFramesInFlight];
        for (var i = 0; i < maxFramesInFlight; i++)
        {
            computeLayouts[i] = _computeSetLayout;
            graphicsLayouts[i] = _graphicsSetLayout;
        }
        var allocateCompute = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = (uint)maxFramesInFlight,
            PSetLayouts = computeLayouts
        };
        fixed (DescriptorSet* sets = _computeSets)
            VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(device, &allocateCompute, sets), "vkAllocateDescriptorSets(grass compute)");

        var allocateGraphics = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = (uint)maxFramesInFlight,
            PSetLayouts = graphicsLayouts
        };
        fixed (DescriptorSet* sets = _graphicsSets)
            VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(device, &allocateGraphics, sets), "vkAllocateDescriptorSets(grass graphics)");

        var infos = stackalloc DescriptorBufferInfo[5];
        var writes = stackalloc WriteDescriptorSet[6];
        for (var slot = 0; slot < maxFramesInFlight; slot++)
        {
            infos[0] = _uniforms.GetBufferInfo(slot);
            infos[1] = new DescriptorBufferInfo { Buffer = _heights.GetBuffer(0).Handle, Range = Vk.WholeSize };
            infos[2] = new DescriptorBufferInfo { Buffer = _cover.GetBuffer(0).Handle, Range = Vk.WholeSize };
            infos[3] = new DescriptorBufferInfo { Buffer = _blades.Handle, Range = Vk.WholeSize };
            infos[4] = new DescriptorBufferInfo { Buffer = _arguments.Handle, Range = Vk.WholeSize };
            for (var i = 0u; i < 5; i++)
            {
                writes[i] = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = _computeSets[slot],
                    DstBinding = i,
                    DescriptorCount = 1,
                    DescriptorType = computeBindings[i].DescriptorType,
                    PBufferInfo = &infos[i]
                };
            }
            writes[5] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _graphicsSets[slot],
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.UniformBuffer,
                PBufferInfo = &infos[0]
            };
            vk.UpdateDescriptorSets(device, 6, writes, 0, null);
        }
    }

    private void CreateComputePipeline()
    {
        var vk = host.Vk;
        var device = host.Device;
        var module = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.grass_field.comp.spv");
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
            VulkanResult.EnsureSuccess(vk.CreateComputePipelines(device, host.PipelineCache, 1, &info, null, out _compute),
                "vkCreateComputePipelines(grass)");
        }
        finally
        {
            vk.DestroyShaderModule(device, module, null);
        }
    }

    private void CreateGraphics(Format colorFormat, Format depthFormat, SampleCountFlags samples)
    {
        var vk = host.Vk;
        var device = host.Device;
        var vertex = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.grass_field.vert.spv");
        ShaderModule fragment = default;
        try
        {
            fragment = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.grass_field.frag.spv");
            byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var stages = stackalloc PipelineShaderStageCreateInfo[2];
            stages[0] = new() { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.VertexBit, Module = vertex, PName = entry };
            stages[1] = new() { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.FragmentBit, Module = fragment, PName = entry };
            var binding = new VertexInputBindingDescription { Stride = BladeBytes, InputRate = VertexInputRate.Instance };
            var attributes = stackalloc VertexInputAttributeDescription[3];
            attributes[0] = new() { Location = 0, Format = Format.R32G32B32Sfloat };
            attributes[1] = new() { Location = 1, Format = Format.R32G32B32A32Uint, Offset = 12 };
            attributes[2] = new() { Location = 2, Format = Format.R32G32Uint, Offset = 28 };
            var vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
                VertexBindingDescriptionCount = 1,
                PVertexBindingDescriptions = &binding,
                VertexAttributeDescriptionCount = 3,
                PVertexAttributeDescriptions = attributes
            };
            var assembly = new PipelineInputAssemblyStateCreateInfo
            {
                SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                Topology = PrimitiveTopology.TriangleStrip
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
                DepthWriteEnable = true,
                DepthCompareOp = CompareOp.Less
            };
            var attachment = new PipelineColorBlendAttachmentState
            {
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
            VulkanResult.EnsureSuccess(vk.CreateGraphicsPipelines(device, host.PipelineCache, 1, &info, null, out _graphics),
                "vkCreateGraphicsPipelines(grass)");
        }
        finally
        {
            vk.DestroyShaderModule(device, vertex, null);
            if (fragment.Handle != 0)
                vk.DestroyShaderModule(device, fragment, null);
        }
    }

    private void CreateShadow(Format shadowDepthFormat)
    {
        var vk = host.Vk;
        var device = host.Device;
        var vertex = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.grass_field.shadow.vert.spv");
        try
        {
            byte* entry = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var stage = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.VertexBit,
                Module = vertex,
                PName = entry
            };
            var binding = new VertexInputBindingDescription { Stride = BladeBytes, InputRate = VertexInputRate.Instance };
            var attributes = stackalloc VertexInputAttributeDescription[3];
            attributes[0] = new() { Location = 0, Format = Format.R32G32B32Sfloat };
            attributes[1] = new() { Location = 1, Format = Format.R32G32B32A32Uint, Offset = 12 };
            attributes[2] = new() { Location = 2, Format = Format.R32G32Uint, Offset = 28 };
            var vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
                VertexBindingDescriptionCount = 1,
                PVertexBindingDescriptions = &binding,
                VertexAttributeDescriptionCount = 3,
                PVertexAttributeDescriptions = attributes
            };
            var assembly = new PipelineInputAssemblyStateCreateInfo
            {
                SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                Topology = PrimitiveTopology.TriangleStrip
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
                DepthBiasEnable = true,
                DepthBiasConstantFactor = 1.25f,
                DepthBiasSlopeFactor = 2.25f,
                LineWidth = 1f
            };
            var multisample = new PipelineMultisampleStateCreateInfo
            {
                SType = StructureType.PipelineMultisampleStateCreateInfo,
                RasterizationSamples = SampleCountFlags.Count1Bit
            };
            var depth = new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = true,
                DepthWriteEnable = true,
                DepthCompareOp = CompareOp.LessOrEqual
            };
            var blend = new PipelineColorBlendStateCreateInfo { SType = StructureType.PipelineColorBlendStateCreateInfo };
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
                DepthAttachmentFormat = shadowDepthFormat,
                StencilAttachmentFormat = VulkanDynamicRendering.GetStencilFormat(shadowDepthFormat)
            };
            var info = new GraphicsPipelineCreateInfo
            {
                SType = StructureType.GraphicsPipelineCreateInfo,
                PNext = &rendering,
                StageCount = 1,
                PStages = &stage,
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
            VulkanResult.EnsureSuccess(vk.CreateGraphicsPipelines(device, host.PipelineCache, 1, &info, null, out _shadow),
                "vkCreateGraphicsPipelines(grass shadow)");
        }
        finally
        {
            vk.DestroyShaderModule(device, vertex, null);
        }
    }

    private void Barrier(CommandBuffer command, PipelineStageFlags2 sourceStage, AccessFlags2 sourceAccess,
        PipelineStageFlags2 targetStage, AccessFlags2 targetAccess)
    {
        var barrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcStageMask = sourceStage,
            SrcAccessMask = sourceAccess,
            DstStageMask = targetStage,
            DstAccessMask = targetAccess
        };
        var dependency = new DependencyInfo { SType = StructureType.DependencyInfo, MemoryBarrierCount = 1, PMemoryBarriers = &barrier };
        host.Vk.CmdPipelineBarrier2(command, &dependency);
    }

    private static Vector4 Normalize(Vector4 plane) => plane / MathF.Max(new Vector3(plane.X, plane.Y, plane.Z).Length(), 1e-8f);
}
