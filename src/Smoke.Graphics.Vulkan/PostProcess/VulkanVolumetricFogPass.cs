using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Froxel volumetric fog: a compute pass lights a camera-aligned grid through the sun's cascaded shadows, the cloud shadow
/// map, the sky ambient and the local lights, a second one integrates it along each column, and a fullscreen draw applies it over the
/// opaque scene. GPU resources exist only once fog is first drawn.
/// </summary>
internal sealed unsafe class VulkanVolumetricFogPass(IVulkanPassHost host, int maxFramesInFlight)
{
    private const int BindingCount = 11;
    // Must match FOG_WIDTH, FOG_HEIGHT and FOG_DEPTH in fog-common.glsl.
    private const uint Width = 128, Height = 72, Depth = 64;
    // Volumes: scattering x2 (current and history), integrated.
    private const int VolumeCount = 3, Integrated = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct FogUniforms
    {
        public Vector4 Eye, Right, Up, Forward;
        public Vector4 PrevEye, PrevRight, PrevUp, PrevForward;
        public Vector4 SceneEye, Medium, Albedo, Frame, DepthParams;
    }

    private struct Volume
    {
        public Image Image;
        public DeviceMemory Memory;
        public ImageView View;
    }

    /// <summary>Views the descriptors read from outside the pass. A change rewrites them.</summary>
    internal readonly record struct Inputs(ImageView ShadowArray, ImageView CloudShadow, Sampler CloudShadowSampler, ImageLayout CloudLayout, ImageView SceneDepth, ImageView LocalShadowAtlas);

    private readonly VulkanUniformBufferRing<FogUniforms> _uniforms = new(host, maxFramesInFlight, "fog uniforms");
    private readonly Volume[] _volumes = new Volume[VolumeCount];
    private readonly DescriptorSet[] _sets = new DescriptorSet[maxFramesInFlight * 2];
    private DescriptorBufferInfo[]? _sceneBuffers;
    private DescriptorBufferInfo[]? _lightBuffers;

    private bool _created;
    private Sampler _shadowSampler, _linearClamp, _nearestClamp;
    private DescriptorSetLayout _setLayout;
    private PipelineLayout _pipelineLayout;
    private DescriptorPool _pool;
    private Pipeline _injectPipeline, _integratePipeline, _compositePipeline;
    private Format _compositeFormat;
    private SampleCountFlags _compositeSamples;
    private Inputs _inputs;
    private bool _volumesInitialized;
    private bool _historyValid;
    private VulkanAtmosphereCamera _previousCamera;
    private int _parity;
    private int _slot;
    private float _jitter;

    /// <summary>The scene uniforms and local lights of each frame slot. Their buffers live as long as the renderer.</summary>
    public void SetSceneBuffers(DescriptorBufferInfo[] sceneUniforms, DescriptorBufferInfo[] localLights)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(sceneUniforms.Length, maxFramesInFlight, nameof(sceneUniforms));
        ArgumentOutOfRangeException.ThrowIfNotEqual(localLights.Length, maxFramesInFlight, nameof(localLights));
        _sceneBuffers = sceneUniforms;
        _lightBuffers = localLights;
        _inputs = default;
    }

    public void ResetHistory() => _historyValid = false;

    /// <summary>Creates what is missing and writes this frame's uniforms.</summary>
    public void Prepare(int slot, in VolumetricFogSettings settings, in VulkanAtmosphereCamera camera, Vector3 sceneEye,
        float modelScale, Vector4 projection, in Inputs inputs, Format colorFormat, SampleCountFlags samples)
    {
        if (_sceneBuffers is null || _lightBuffers is null)
            throw new InvalidOperationException("The fog needs the scene buffers before its first frame.");
        EnsureResources(in inputs, colorFormat, samples);
        _slot = slot;
        _parity ^= 1;
        _jitter = (_jitter + 0.618034f) % 1f;
        ref readonly var previous = ref _previousCamera;
        _uniforms.Write(slot, new FogUniforms
        {
            Eye = new Vector4(camera.Eye, _historyValid ? 1f : 0f),
            Right = camera.Right,
            Up = camera.Up,
            Forward = new Vector4(camera.Forward, settings.Range),
            PrevEye = new Vector4(previous.Eye, 0f),
            PrevRight = previous.Right,
            PrevUp = previous.Up,
            PrevForward = new Vector4(previous.Forward, 0f),
            SceneEye = new Vector4(sceneEye, modelScale),
            Medium = new Vector4(settings.Density, settings.HeightFalloff, settings.Anisotropy, settings.AmbientStrength),
            Albedo = new Vector4(settings.Albedo, settings.LocalLightStrength),
            Frame = new Vector4(_jitter, settings.TemporalBlend, settings.SkyAffect, 0f),
            DepthParams = new Vector4(projection.Z, projection.W, 1f / modelScale, 0f)
        });
        _previousCamera = camera;
        _historyValid = true;
    }

    /// <summary>Lights and integrates the volume. Call outside of a render pass, after the shadow maps are drawn.</summary>
    public void RecordVolume(CommandBuffer cmd)
    {
        var vk = host.Vk;
        if (!_volumesInitialized)
        {
            foreach (ref readonly var volume in _volumes.AsSpan())
                VulkanDynamicRendering.TransitionImageLayout2(vk, cmd, volume.Image, ImageAspectFlags.ColorBit,
                    ImageLayout.Undefined, ImageLayout.General, PipelineStageFlags2.TopOfPipeBit, PipelineStageFlags2.ComputeShaderBit,
                    AccessFlags2.None, AccessFlags2.ShaderStorageWriteBit | AccessFlags2.ShaderSampledReadBit);
            _volumesInitialized = true;
            _historyValid = false;
        }
        // The shadow maps and the cloud shadow were just written, and the previous frame may still be compositing the volume.
        VulkanDynamicRendering.MemoryBarrier2(vk, cmd,
            PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.FragmentShaderBit | PipelineStageFlags2.LateFragmentTestsBit,
            AccessFlags2.ShaderStorageWriteBit | AccessFlags2.DepthStencilAttachmentWriteBit,
            PipelineStageFlags2.ComputeShaderBit,
            AccessFlags2.ShaderSampledReadBit | AccessFlags2.ShaderStorageReadBit | AccessFlags2.ShaderStorageWriteBit);

        var set = _sets[_slot * 2 + _parity];
        vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _pipelineLayout, 0, 1, &set, 0, null);
        vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _injectPipeline);
        vk.CmdDispatch(cmd, (Width + 7) / 8, (Height + 7) / 8, Depth);
        VulkanDynamicRendering.MemoryBarrier2(vk, cmd, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit,
            PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageReadBit);
        vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _integratePipeline);
        vk.CmdDispatch(cmd, (Width + 7) / 8, (Height + 7) / 8, 1);
        VulkanDynamicRendering.MemoryBarrier2(vk, cmd, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit,
            PipelineStageFlags2.FragmentShaderBit, AccessFlags2.ShaderSampledReadBit);
    }

    /// <summary>Applies the fog over the bound colour attachment. Viewport and scissor must already cover the scene.</summary>
    public void RecordComposite(CommandBuffer cmd)
    {
        var set = _sets[_slot * 2 + _parity];
        host.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, _compositePipeline);
        host.Vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, _pipelineLayout, 0, 1, &set, 0, null);
        host.Vk.CmdDraw(cmd, 3, 1, 0, 0);
    }

    /// <summary>Releases the composite pipeline so the next frame builds it for the current targets. The device must be idle.</summary>
    public void DestroyPipelines()
    {
        var vk = host.Vk;
        if (_injectPipeline.Handle != 0) vk.DestroyPipeline(host.Device, _injectPipeline, null);
        if (_integratePipeline.Handle != 0) vk.DestroyPipeline(host.Device, _integratePipeline, null);
        if (_compositePipeline.Handle != 0) vk.DestroyPipeline(host.Device, _compositePipeline, null);
        _injectPipeline = _integratePipeline = _compositePipeline = default;
        // Scene depth views come back with the targets.
        _inputs = default;
    }

    public void DestroyAll()
    {
        var vk = host.Vk;
        var device = host.Device;
        DestroyPipelines();
        foreach (ref var volume in _volumes.AsSpan())
        {
            if (volume.View.Handle != 0) vk.DestroyImageView(device, volume.View, null);
            if (volume.Image.Handle != 0) vk.DestroyImage(device, volume.Image, null);
            if (volume.Memory.Handle != 0) vk.FreeMemory(device, volume.Memory, null);
            volume = default;
        }
        _volumesInitialized = false;
        _historyValid = false;
        if (!_created)
            return;
        _created = false;
        if (_pool.Handle != 0) vk.DestroyDescriptorPool(device, _pool, null);
        if (_pipelineLayout.Handle != 0) vk.DestroyPipelineLayout(device, _pipelineLayout, null);
        if (_setLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, _setLayout, null);
        if (_shadowSampler.Handle != 0) vk.DestroySampler(device, _shadowSampler, null);
        if (_linearClamp.Handle != 0) vk.DestroySampler(device, _linearClamp, null);
        if (_nearestClamp.Handle != 0) vk.DestroySampler(device, _nearestClamp, null);
        _pool = default;
        _pipelineLayout = default;
        _setLayout = default;
        _shadowSampler = _linearClamp = _nearestClamp = default;
        _uniforms.Destroy();
    }

    private void EnsureResources(in Inputs inputs, Format colorFormat, SampleCountFlags samples)
    {
        if (!_created)
        {
            _created = true;
            _uniforms.Create();
            _linearClamp = CreateSampler(Filter.Linear, compare: false);
            _nearestClamp = CreateSampler(Filter.Nearest, compare: false);
            _shadowSampler = CreateSampler(Filter.Linear, compare: true);
            CreateLayouts();
            for (var i = 0; i < VolumeCount; i++)
            {
                ref var volume = ref _volumes[i];
                VulkanPostProcessHelpers.CreateImage(host, ImageType.Type3D, new Extent3D(Width, Height, Depth), Format.R16G16B16A16Sfloat,
                    1, ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit, ImageAspectFlags.ColorBit,
                    out volume.Image, out volume.Memory, out volume.View, i == Integrated ? "fog integrated" : "fog scattering");
            }
        }
        if (_injectPipeline.Handle == 0)
            _injectPipeline = VulkanPostProcessHelpers.CreateComputePipeline(host, _pipelineLayout,
                "Smoke.Graphics.Vulkan.Shaders.fog_inject.comp.spv", "fog inject");
        if (_integratePipeline.Handle == 0)
            _integratePipeline = VulkanPostProcessHelpers.CreateComputePipeline(host, _pipelineLayout,
                "Smoke.Graphics.Vulkan.Shaders.fog_integrate.comp.spv", "fog integrate");
        if (_compositePipeline.Handle == 0 || _compositeFormat != colorFormat || _compositeSamples != samples)
        {
            if (_compositePipeline.Handle != 0)
            {
                host.WaitAllInFlightFences("volumetric fog composite");
                host.Vk.DestroyPipeline(host.Device, _compositePipeline, null);
            }
            _compositePipeline = CreateCompositePipeline(colorFormat, samples);
            _compositeFormat = colorFormat;
            _compositeSamples = samples;
        }
        // Compared by handle: the record equality would box the Silk handle structs, which have no IEquatable.
        if (inputs.ShadowArray.Handle == _inputs.ShadowArray.Handle && inputs.CloudShadow.Handle == _inputs.CloudShadow.Handle &&
            inputs.CloudShadowSampler.Handle == _inputs.CloudShadowSampler.Handle && inputs.SceneDepth.Handle == _inputs.SceneDepth.Handle &&
            inputs.LocalShadowAtlas.Handle == _inputs.LocalShadowAtlas.Handle)
            return;
        // The sets of every frame slot change: none may still be in flight.
        host.WaitAllInFlightFences("volumetric fog descriptors");
        _inputs = inputs;
        WriteDescriptors();
    }

    private Sampler CreateSampler(Filter filter, bool compare)
    {
        var info = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = filter,
            MinFilter = filter,
            MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            CompareEnable = compare,
            CompareOp = compare ? CompareOp.LessOrEqual : CompareOp.Never,
            MaxLod = 0,
            BorderColor = BorderColor.FloatOpaqueWhite
        };
        VulkanResult.EnsureSuccess(host.Vk.CreateSampler(host.Device, &info, null, out var sampler), "vkCreateSampler(fog)");
        return sampler;
    }

    private static DescriptorType TypeOf(uint binding) => binding switch
    {
        0 or 1 => DescriptorType.UniformBuffer,
        2 => DescriptorType.StorageBuffer,
        5 or 7 => DescriptorType.StorageImage,
        _ => DescriptorType.CombinedImageSampler
    };

    private void CreateLayouts()
    {
        var vk = host.Vk;
        // MoltenVK accepts comparison samplers only as immutable ones.
        var shadowSampler = _shadowSampler;
        var bindings = stackalloc DescriptorSetLayoutBinding[BindingCount];
        for (uint i = 0; i < BindingCount; i++)
        {
            bindings[i] = new DescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = TypeOf(i),
                DescriptorCount = 1,
                StageFlags = i switch
                {
                    0 => ShaderStageFlags.ComputeBit | ShaderStageFlags.FragmentBit,
                    8 or 9 => ShaderStageFlags.FragmentBit,
                    _ => ShaderStageFlags.ComputeBit
                },
                PImmutableSamplers = (i == 3 || i == 10) ? &shadowSampler : null
            };
        }
        var setInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = BindingCount,
            PBindings = bindings
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorSetLayout(host.Device, &setInfo, null, out _setLayout), "vkCreateDescriptorSetLayout(fog)");
        var setLayout = _setLayout;
        var layoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout
        };
        VulkanResult.EnsureSuccess(vk.CreatePipelineLayout(host.Device, &layoutInfo, null, out _pipelineLayout), "vkCreatePipelineLayout(fog)");

        var setCount = (uint)_sets.Length;
        var sizes = stackalloc DescriptorPoolSize[4]
        {
            new DescriptorPoolSize(DescriptorType.UniformBuffer, 2 * setCount),
            new DescriptorPoolSize(DescriptorType.StorageBuffer, setCount),
            new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 6 * setCount),
            new DescriptorPoolSize(DescriptorType.StorageImage, 2 * setCount)
        };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = setCount,
            PoolSizeCount = 4,
            PPoolSizes = sizes
        };
        VulkanResult.EnsureSuccess(vk.CreateDescriptorPool(host.Device, &poolInfo, null, out _pool), "vkCreateDescriptorPool(fog)");
        var allocateInfo = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = 1,
            PSetLayouts = &setLayout
        };
        for (var i = 0; i < _sets.Length; i++)
            VulkanResult.EnsureSuccess(vk.AllocateDescriptorSets(host.Device, &allocateInfo, out _sets[i]), "vkAllocateDescriptorSets(fog)");
    }

    private void WriteDescriptors()
    {
        var buffers = stackalloc DescriptorBufferInfo[3];
        var images = stackalloc DescriptorImageInfo[BindingCount];
        var writes = stackalloc WriteDescriptorSet[BindingCount];
        for (var slot = 0; slot < maxFramesInFlight; slot++)
        {
            buffers[0] = _uniforms.GetBufferInfo(slot);
            buffers[1] = _sceneBuffers![slot];
            buffers[2] = _lightBuffers![slot];
            for (var parity = 0; parity < 2; parity++)
            {
                images[3] = new DescriptorImageInfo(default, _inputs.ShadowArray, ImageLayout.ShaderReadOnlyOptimal);
                images[4] = new DescriptorImageInfo(_inputs.CloudShadowSampler, _inputs.CloudShadow, _inputs.CloudLayout);
                // This frame writes the scattering of its parity and reads the other one as history.
                images[5] = new DescriptorImageInfo(default, _volumes[parity].View, ImageLayout.General);
                images[6] = new DescriptorImageInfo(_linearClamp, _volumes[parity ^ 1].View, ImageLayout.General);
                images[7] = new DescriptorImageInfo(default, _volumes[Integrated].View, ImageLayout.General);
                images[8] = new DescriptorImageInfo(_linearClamp, _volumes[Integrated].View, ImageLayout.General);
                images[9] = new DescriptorImageInfo(_nearestClamp, _inputs.SceneDepth, ImageLayout.ShaderReadOnlyOptimal);
                images[10] = new DescriptorImageInfo(default, _inputs.LocalShadowAtlas, ImageLayout.ShaderReadOnlyOptimal);
                for (uint i = 0; i < BindingCount; i++)
                {
                    writes[i] = new WriteDescriptorSet
                    {
                        SType = StructureType.WriteDescriptorSet,
                        DstSet = _sets[slot * 2 + parity],
                        DstBinding = i,
                        DescriptorCount = 1,
                        DescriptorType = TypeOf(i),
                        PBufferInfo = i < 3 ? &buffers[i] : null,
                        PImageInfo = i < 3 ? null : &images[i]
                    };
                }
                host.Vk.UpdateDescriptorSets(host.Device, BindingCount, writes, 0, null);
            }
        }
    }

    private Pipeline CreateCompositePipeline(Format colorFormat, SampleCountFlags samples)
    {
        var vert = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.fullscreen.vert.spv");
        ShaderModule frag = default;
        try
        {
            frag = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.fog_composite.frag.spv");
            return VulkanPostProcessPipelines.CreateFullscreenPipeline(host, vert, frag, _pipelineLayout, colorFormat, "fog",
                samples, new PipelineColorBlendAttachmentState
                {
                    BlendEnable = true,
                    SrcColorBlendFactor = BlendFactor.One,
                    DstColorBlendFactor = BlendFactor.SrcAlpha,
                    ColorBlendOp = BlendOp.Add,
                    SrcAlphaBlendFactor = BlendFactor.Zero,
                    DstAlphaBlendFactor = BlendFactor.One,
                    AlphaBlendOp = BlendOp.Add,
                    // Scene alpha carries the rigid motion index read by the temporal resolve.
                    ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit
                });
        }
        finally
        {
            host.Vk.DestroyShaderModule(host.Device, vert, null);
            if (frag.Handle != 0) host.Vk.DestroyShaderModule(host.Device, frag, null);
        }
    }
}
