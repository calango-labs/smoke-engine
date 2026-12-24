using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Retains game-supplied material SPIR-V modules and lazily compiles <see cref="Pipeline"/> variants sharing the
/// engine's scene and skinned pipeline layouts. Allocated only when a game registers at least one custom shader.
/// </summary>
internal sealed unsafe class VulkanCustomMaterialPipelines
{
    private readonly record struct PipelineKey(
        MaterialShaderHandle Handle,
        PipelineVertexMode VertexMode,
        PipelineColorMode ColorMode);

    private sealed class ShaderEntry(
        string name,
        byte[] fragmentSpirv,
        byte[]? vertexSpirv,
        bool readsOpaqueScene,
        bool modifiesVertexPosition)
    {
        public string Name { get; } = name;
        public byte[] FragmentSpirv { get; } = fragmentSpirv;
        public byte[]? VertexSpirv { get; } = vertexSpirv;
        public bool ReadsOpaqueScene { get; } = readsOpaqueScene;
        public bool ModifiesVertexPosition { get; } = modifiesVertexPosition;
    }

    private readonly Dictionary<MaterialShaderHandle, ShaderEntry> _entries = [];
    private readonly Dictionary<PipelineKey, Pipeline> _pipelines = [];
    private readonly List<PipelineKey> _keysToRemove = [];
    private int _nextHandle;
    private int _opaqueSceneReaderCount;

    public bool HasAnyRegistered => _entries.Count > 0;
    public bool HasOpaqueSceneReader => _opaqueSceneReaderCount > 0;

    public MaterialShaderHandle Register(in MaterialShaderDescription description)
    {
        description.Validate();
        var handle = new MaterialShaderHandle(checked(++_nextHandle));
        var entry = new ShaderEntry(
            description.Name,
            description.FragmentSpirv.ToArray(),
            description.VertexSpirv.IsEmpty ? null : description.VertexSpirv.ToArray(),
            description.ReadsOpaqueScene,
            description.ModifiesVertexPosition);
        _entries.Add(handle, entry);
        if (entry.ReadsOpaqueScene)
            _opaqueSceneReaderCount++;
        return handle;
    }

    public bool Unregister(MaterialShaderHandle handle, Vk? vk, Device device)
    {
        if (!_entries.Remove(handle, out var entry))
            return false;

        if (entry.ReadsOpaqueScene)
            _opaqueSceneReaderCount--;

        _keysToRemove.Clear();
        foreach (var key in _pipelines.Keys)
        {
            if (key.Handle == handle)
                _keysToRemove.Add(key);
        }

        if (_keysToRemove.Count > 0)
        {
            if (vk is not null && device.Handle != 0)
                VulkanResult.EnsureSuccess(vk.DeviceWaitIdle(device), "vkDeviceWaitIdle(unregister custom shader)");
            foreach (var key in _keysToRemove)
            {
                if (_pipelines.Remove(key, out var pipeline) && vk is not null && device.Handle != 0 && pipeline.Handle != 0)
                    vk.DestroyPipeline(device, pipeline, null);
            }
            _keysToRemove.Clear();
        }
        return true;
    }

    public bool ModifiesVertexPosition(MaterialShaderHandle handle) =>
        _entries.TryGetValue(handle, out var entry) && entry.ModifiesVertexPosition;

    public bool TryPrewarm(
        Vk vk,
        Device device,
        PipelineCache pipelineCache,
        MaterialShaderHandle handle,
        Format colorFormat,
        Format depthFormat,
        PipelineLayout pipelineLayout,
        SampleCountFlags msaaSamples,
        string? shaderOverrideDirectory)
    {
        if (device.Handle == 0 || pipelineLayout.Handle == 0 || colorFormat == Format.Undefined || depthFormat == Format.Undefined)
            return false;
        if (!_entries.TryGetValue(handle, out var entry))
            return false;
        // Custom vertex shaders may target only a specific vertex layout (e.g. static only), so let draw-time select it.
        if (entry.VertexSpirv is not null)
            return false;

        _ = TryGetOrCreatePipeline(
            vk, device, pipelineCache, handle,
            PipelineVertexMode.Static, PipelineColorMode.Opaque,
            colorFormat, depthFormat, pipelineLayout, msaaSamples,
            skinnedInstanceStride: 0, shaderOverrideDirectory, out _);
        _ = TryGetOrCreatePipeline(
            vk, device, pipelineCache, handle,
            PipelineVertexMode.Static, PipelineColorMode.Blend,
            colorFormat, depthFormat, pipelineLayout, msaaSamples,
            skinnedInstanceStride: 0, shaderOverrideDirectory, out _);
        return true;
    }

    public bool TryGetOrCreatePipeline(
        Vk vk,
        Device device,
        PipelineCache pipelineCache,
        MaterialShaderHandle handle,
        PipelineVertexMode vertexMode,
        PipelineColorMode colorMode,
        Format colorFormat,
        Format depthFormat,
        PipelineLayout pipelineLayout,
        SampleCountFlags msaaSamples,
        uint skinnedInstanceStride,
        string? shaderOverrideDirectory,
        out Pipeline pipeline)
    {
        var key = new PipelineKey(handle, vertexMode, colorMode);
        if (_pipelines.TryGetValue(key, out pipeline))
            return pipeline.Handle != 0;

        if (!_entries.TryGetValue(handle, out var entry) || pipelineLayout.Handle == 0 ||
            colorFormat == Format.Undefined || depthFormat == Format.Undefined)
        {
            pipeline = default;
            return false;
        }

        ShaderModule vertexModule = default;
        ShaderModule fragmentModule = default;
        try
        {
            vertexModule = entry.VertexSpirv is not null
                ? CreateModuleFromBytes(vk, device, entry.VertexSpirv)
                : VulkanShaderLoader.CreateModule(vk, device, GetDefaultVertexShaderResource(vertexMode), overrideDirectory: shaderOverrideDirectory);
            fragmentModule = CreateModuleFromBytes(vk, device, entry.FragmentSpirv);

            var recipe = new AsyncPipelineRecipe(
                AsyncPipelineSlot.SceneOpaque,
                vertexMode,
                colorMode,
                colorFormat,
                depthFormat,
                pipelineLayout,
                msaaSamples,
                skinnedInstanceStride);
            VulkanResult.EnsureSuccess(
                VulkanAsyncPipelineCompiler.TryCreateGraphicsPipeline(
                    vk, device, pipelineCache, in recipe, vertexModule, fragmentModule,
                    PipelineCreateFlags.None, out pipeline),
                $"vkCreateGraphicsPipelines(custom material '{entry.Name}')");
            _pipelines.Add(key, pipeline);
            return pipeline.Handle != 0;
        }
        finally
        {
            if (vertexModule.Handle != 0)
                vk.DestroyShaderModule(device, vertexModule, null);
            if (fragmentModule.Handle != 0)
                vk.DestroyShaderModule(device, fragmentModule, null);
        }
    }

    /// <summary>Destroys compiled pipelines while keeping registered SPIR-V modules so shaders survive resize/MSAA/HDR changes.</summary>
    public void InvalidatePipelines(Vk? vk, Device device)
    {
        if (_pipelines.Count == 0)
            return;
        if (vk is not null && device.Handle != 0)
        {
            foreach (var pipeline in _pipelines.Values)
            {
                if (pipeline.Handle != 0)
                    vk.DestroyPipeline(device, pipeline, null);
            }
        }
        _pipelines.Clear();
    }

    public void Dispose(Vk? vk, Device device)
    {
        InvalidatePipelines(vk, device);
        _entries.Clear();
        _opaqueSceneReaderCount = 0;
    }

    private static string GetDefaultVertexShaderResource(PipelineVertexMode mode) => mode switch
    {
        PipelineVertexMode.Instanced => "Smoke.Graphics.Vulkan.Shaders.viewport.instanced.vert.spv",
        PipelineVertexMode.Skinned => "Smoke.Graphics.Vulkan.Shaders.viewport.skinned.vert.spv",
        _ => "Smoke.Graphics.Vulkan.Shaders.viewport.vert.spv"
    };

    private static ShaderModule CreateModuleFromBytes(Vk vk, Device device, byte[] code)
    {
        fixed (byte* codePointer = code)
        {
            var createInfo = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)code.Length,
                PCode = (uint*)codePointer
            };
            VulkanResult.EnsureSuccess(vk.CreateShaderModule(device, &createInfo, null, out var module), "vkCreateShaderModule(custom material)");
            return module;
        }
    }
}
