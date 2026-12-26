using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

internal enum PipelineVertexMode : byte
{
    Static = 0,
    Instanced = 1,
    Skinned = 2
}

internal enum PipelineColorMode : byte
{
    Opaque = 0,
    Preliminary = 1,
    Blend = 2,
    DepthEqual = 3,
    DepthOnly = 4,
    DepthMask = 5
}

internal readonly record struct AsyncPipelineRecipe(
    AsyncPipelineSlot Slot,
    PipelineVertexMode VertexMode,
    PipelineColorMode ColorMode,
    Format ColorFormat,
    Format DepthFormat,
    PipelineLayout Layout,
    SampleCountFlags MsaaSamples,
    uint SkinnedInstanceStride = 0,
    bool SimpleFragment = false);

/// <summary>
/// Probes the active <see cref="PipelineCache"/> with <see cref="PipelineCreateFlags.CreateFailOnPipelineCompileRequiredBit"/>
/// and compiles cache-missed graphics pipelines asynchronously on worker threads with isolated per-job pipeline caches.
/// </summary>
internal sealed unsafe class VulkanAsyncPipelineCompiler : IDisposable
{
    private readonly record struct CompletedPipeline(
        int Generation,
        AsyncPipelineSlot Slot,
        Pipeline Pipeline,
        PipelineCache WorkerCache,
        bool Failed);

    private sealed class WorkerJob(
        VulkanAsyncPipelineCompiler owner,
        Vk vk,
        Device device,
        int generation,
        AsyncPipelineRecipe recipe)
    {
        public void Execute() => owner.ExecuteWorker(vk, device, generation, in recipe);
    }

    private readonly AsyncPipelineCompilationTracker _tracker = new();
    private readonly Lock _queueLock = new();
    internal const string SimpleFragmentResource = "Smoke.Graphics.Vulkan.Shaders.viewport.simple.frag.spv";

    private readonly Queue<CompletedPipeline> _completed = new(AsyncPipelineCompilationTracker.SlotCount);
    private readonly ManualResetEventSlim _idleEvent = new(initialState: true);
    private int _completedCount;
    private int _activeWorkers;
    private string? _shaderOverrideDirectory;

    public int CurrentGeneration => _tracker.CurrentGeneration;

    public int BeginGeneration(Vk vk, Device device, string? shaderOverrideDirectory = null)
    {
        CancelAndWait(vk, device);
        _shaderOverrideDirectory = shaderOverrideDirectory;
        return _tracker.BeginGeneration();
    }

    public void RecordFallbackDraw() => _tracker.RecordFallbackDraw();

    public AsyncPipelineCompilationStats GetStats(bool supported) => _tracker.Snapshot(supported);

    public static void PopulateVertexInput(
        PipelineVertexMode mode,
        uint skinnedInstanceStride,
        VertexInputBindingDescription* bindings,
        VertexInputAttributeDescription* attributes,
        out PipelineVertexInputStateCreateInfo vertexInput)
    {
        bindings[0] = new VertexInputBindingDescription
        {
            Binding = 0,
            Stride = (uint)sizeof(CompressedMeshVertex),
            InputRate = VertexInputRate.Vertex
        };
        attributes[0] = new VertexInputAttributeDescription { Location = 0, Binding = 0, Format = Format.R32G32B32Sfloat, Offset = 0 };
        attributes[1] = new VertexInputAttributeDescription { Location = 1, Binding = 0, Format = Format.R8G8B8A8Unorm, Offset = 12 };
        attributes[2] = new VertexInputAttributeDescription { Location = 2, Binding = 0, Format = Format.R8G8SNorm, Offset = 16 };
        attributes[3] = new VertexInputAttributeDescription { Location = 3, Binding = 0, Format = Format.R16G16Sfloat, Offset = 20 };
        attributes[4] = new VertexInputAttributeDescription { Location = 11, Binding = 0, Format = Format.R16G16B16A16Sfloat, Offset = 24 };

        if (mode == PipelineVertexMode.Static)
        {
            vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
                VertexBindingDescriptionCount = 1,
                PVertexBindingDescriptions = bindings,
                VertexAttributeDescriptionCount = 5,
                PVertexAttributeDescriptions = attributes
            };
            return;
        }

        var instanceStride = mode == PipelineVertexMode.Skinned ? skinnedInstanceStride : (uint)sizeof(GpuInstance);
        bindings[1] = new VertexInputBindingDescription
        {
            Binding = 1,
            Stride = instanceStride,
            InputRate = VertexInputRate.Instance
        };
        attributes[5] = new VertexInputAttributeDescription { Location = 4, Binding = 1, Format = Format.R32G32B32Sfloat, Offset = 0 };
        attributes[6] = new VertexInputAttributeDescription { Location = 5, Binding = 1, Format = Format.R32G32B32A32Sfloat, Offset = sizeof(float) * 3 };
        attributes[7] = new VertexInputAttributeDescription { Location = 6, Binding = 1, Format = Format.R32G32B32Sfloat, Offset = sizeof(float) * 7 };
        attributes[8] = new VertexInputAttributeDescription { Location = 7, Binding = 1, Format = Format.R32G32B32A32Sfloat, Offset = sizeof(float) * 10 };

        if (mode == PipelineVertexMode.Instanced)
        {
            attributes[9] = new VertexInputAttributeDescription { Location = 12, Binding = 1, Format = Format.R32G32B32Uint, Offset = sizeof(float) * 14 };
            attributes[10] = new VertexInputAttributeDescription { Location = 13, Binding = 1, Format = Format.R32G32Uint, Offset = sizeof(float) * 17 };
            vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
                VertexBindingDescriptionCount = 2,
                PVertexBindingDescriptions = bindings,
                VertexAttributeDescriptionCount = 11,
                PVertexAttributeDescriptions = attributes
            };
            return;
        }

        bindings[2] = new VertexInputBindingDescription
        {
            Binding = 2,
            Stride = (uint)sizeof(CompressedSkinWeights),
            InputRate = VertexInputRate.Vertex
        };
        attributes[9] = new VertexInputAttributeDescription { Location = 8, Binding = 2, Format = Format.R8G8B8A8Uint, Offset = 0 };
        attributes[10] = new VertexInputAttributeDescription { Location = 9, Binding = 2, Format = Format.R8G8B8A8Unorm, Offset = 4 };
        attributes[11] = new VertexInputAttributeDescription { Location = 10, Binding = 1, Format = Format.R32Uint, Offset = sizeof(float) * 14 };
        vertexInput = new PipelineVertexInputStateCreateInfo
        {
            SType = StructureType.PipelineVertexInputStateCreateInfo,
            VertexBindingDescriptionCount = 3,
            PVertexBindingDescriptions = bindings,
            VertexAttributeDescriptionCount = 12,
            PVertexAttributeDescriptions = attributes
        };
    }

    public static Result TryCreateGraphicsPipeline(
        Vk vk,
        Device device,
        PipelineCache pipelineCache,
        in AsyncPipelineRecipe recipe,
        ShaderModule vertexShader,
        ShaderModule fragmentShader,
        PipelineCreateFlags flags,
        out Pipeline pipeline,
        uint fragmentSpecializationMode = 0)
    {
        byte* entryPoint = stackalloc byte[5] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
        var specEntry = new SpecializationMapEntry { ConstantID = 0, Offset = 0, Size = sizeof(uint) };
        var specValue = fragmentSpecializationMode;
        var specInfo = new SpecializationInfo
        {
            MapEntryCount = 1,
            PMapEntries = &specEntry,
            DataSize = sizeof(uint),
            PData = &specValue
        };
        var stages = stackalloc PipelineShaderStageCreateInfo[2];
        stages[0] = new PipelineShaderStageCreateInfo
        {
            SType = StructureType.PipelineShaderStageCreateInfo,
            Stage = ShaderStageFlags.VertexBit,
            Module = vertexShader,
            PName = entryPoint
        };
        stages[1] = new PipelineShaderStageCreateInfo
        {
            SType = StructureType.PipelineShaderStageCreateInfo,
            Stage = ShaderStageFlags.FragmentBit,
            Module = fragmentShader,
            PName = entryPoint,
            PSpecializationInfo = fragmentSpecializationMode != 0 ? &specInfo : null
        };

        var bindings = stackalloc VertexInputBindingDescription[3];
        var attributes = stackalloc VertexInputAttributeDescription[12];
        PopulateVertexInput(recipe.VertexMode, recipe.SkinnedInstanceStride, bindings, attributes, out var vertexInput);

        var inputAssembly = new PipelineInputAssemblyStateCreateInfo
        {
            SType = StructureType.PipelineInputAssemblyStateCreateInfo,
            Topology = PrimitiveTopology.TriangleList
        };
        var viewportState = new PipelineViewportStateCreateInfo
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
        var multisampling = new PipelineMultisampleStateCreateInfo
        {
            SType = StructureType.PipelineMultisampleStateCreateInfo,
            RasterizationSamples = recipe.MsaaSamples
        };
        var depthStencil = recipe.ColorMode switch
        {
            PipelineColorMode.DepthEqual => new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = true,
                DepthWriteEnable = false,
                DepthCompareOp = CompareOp.Equal
            },
            PipelineColorMode.Blend => new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = true,
                DepthWriteEnable = false,
                DepthCompareOp = CompareOp.Less
            },
            _ => new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = true,
                DepthWriteEnable = true,
                DepthCompareOp = CompareOp.Less
            }
        };

        var opaqueAttachment = new PipelineColorBlendAttachmentState
        {
            ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit
        };
        var blendAttachment = new PipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = BlendFactor.SrcAlpha,
            DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha,
            ColorBlendOp = BlendOp.Add,
            SrcAlphaBlendFactor = BlendFactor.Zero,
            DstAlphaBlendFactor = BlendFactor.One,
            AlphaBlendOp = BlendOp.Add,
            ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit
        };
        var colorBlend = recipe.ColorMode switch
        {
            PipelineColorMode.DepthOnly or PipelineColorMode.DepthMask => new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo
            },
            PipelineColorMode.Blend => new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = 1,
                PAttachments = &blendAttachment
            },
            _ => new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = 1,
                PAttachments = &opaqueAttachment
            }
        };

        var dynamicStates = stackalloc DynamicState[3] { DynamicState.Viewport, DynamicState.Scissor, DynamicState.CullMode };
        var dynamicState = new PipelineDynamicStateCreateInfo
        {
            SType = StructureType.PipelineDynamicStateCreateInfo,
            DynamicStateCount = 3,
            PDynamicStates = dynamicStates
        };

        var colorFormat = recipe.ColorFormat;
        var hasColor = colorFormat != Format.Undefined;
        var renderingInfo = new PipelineRenderingCreateInfo
        {
            SType = StructureType.PipelineRenderingCreateInfo,
            ColorAttachmentCount = hasColor ? 1u : 0u,
            PColorAttachmentFormats = hasColor ? &colorFormat : null,
            DepthAttachmentFormat = recipe.DepthFormat,
            StencilAttachmentFormat = VulkanDynamicRendering.GetStencilFormat(recipe.DepthFormat)
        };

        var createInfo = new GraphicsPipelineCreateInfo
        {
            SType = StructureType.GraphicsPipelineCreateInfo,
            PNext = &renderingInfo,
            Flags = flags,
            StageCount = recipe.ColorMode == PipelineColorMode.DepthOnly ? 1u : 2u,
            PStages = stages,
            PVertexInputState = &vertexInput,
            PInputAssemblyState = &inputAssembly,
            PViewportState = &viewportState,
            PRasterizationState = &rasterization,
            PMultisampleState = &multisampling,
            PDepthStencilState = &depthStencil,
            PColorBlendState = &colorBlend,
            PDynamicState = &dynamicState,
            Layout = recipe.Layout,
            RenderPass = default,
            Subpass = 0
        };

        var result = vk.CreateGraphicsPipelines(device, pipelineCache, 1, &createInfo, null, out pipeline);
        if (result != Result.Success)
            pipeline = default;
        return result;
    }

    public static void CreateOrDispatch(
        Vk vk,
        Device device,
        PipelineCache pipelineCache,
        VulkanAsyncPipelineCompiler? asyncCompiler,
        int generation,
        in AsyncPipelineRecipe recipe,
        ShaderModule vertexShader,
        ShaderModule fragmentShader,
        string operation,
        out Pipeline pipeline)
    {
        if (asyncCompiler is null)
        {
            var syncResult = TryCreateGraphicsPipeline(
                vk, device, pipelineCache, in recipe, vertexShader, fragmentShader, PipelineCreateFlags.None, out pipeline);
            VulkanResult.EnsureSuccess(syncResult, operation);
            return;
        }

        var probeResult = TryCreateGraphicsPipeline(
            vk, device, pipelineCache, in recipe, vertexShader, fragmentShader,
            PipelineCreateFlags.CreateFailOnPipelineCompileRequiredBit, out pipeline);
        if (probeResult == Result.Success)
        {
            asyncCompiler._tracker.MarkCacheHit(recipe.Slot);
            return;
        }

        if (probeResult == Result.PipelineCompileRequired)
        {
            pipeline = default;
            asyncCompiler.Enqueue(vk, device, generation, in recipe);
            return;
        }

        VulkanResult.EnsureSuccess(probeResult, operation);
    }

    private void Enqueue(Vk vk, Device device, int generation, in AsyncPipelineRecipe recipe)
    {
        _tracker.MarkQueued(recipe.Slot);
        lock (_queueLock)
        {
            if (_activeWorkers == 0)
                _idleEvent.Reset();
            _activeWorkers++;
        }

        var job = new WorkerJob(this, vk, device, generation, recipe);
        ThreadPool.QueueUserWorkItem(static state => state.Execute(), job, preferLocal: false);
    }

    private void ExecuteWorker(Vk vk, Device device, int generation, in AsyncPipelineRecipe recipe)
    {
        Pipeline compiled = default;
        PipelineCache workerCache = default;
        ShaderModule vertexShader = default;
        ShaderModule fragmentShader = default;
        try
        {
            if (generation != _tracker.CurrentGeneration)
                return;

            var cacheInfo = new PipelineCacheCreateInfo { SType = StructureType.PipelineCacheCreateInfo };
            if (vk.CreatePipelineCache(device, &cacheInfo, null, out workerCache) != Result.Success)
                workerCache = default;

            var vertexResource = recipe.VertexMode switch
            {
                PipelineVertexMode.Static => "Smoke.Graphics.Vulkan.Shaders.viewport.vert.spv",
                PipelineVertexMode.Instanced => "Smoke.Graphics.Vulkan.Shaders.viewport.instanced.vert.spv",
                PipelineVertexMode.Skinned => "Smoke.Graphics.Vulkan.Shaders.viewport.skinned.vert.spv",
                _ => throw new ArgumentOutOfRangeException(nameof(recipe))
            };
            var overrideDir = Volatile.Read(ref _shaderOverrideDirectory);
            vertexShader = VulkanShaderLoader.CreateModule(vk, device, vertexResource, overrideDirectory: overrideDir);

            string? fragmentResource = recipe.ColorMode switch
            {
                _ when recipe.SimpleFragment => SimpleFragmentResource,
                PipelineColorMode.Opaque or PipelineColorMode.Blend or PipelineColorMode.DepthEqual =>
                    "Smoke.Graphics.Vulkan.Shaders.viewport.frag.spv",
                PipelineColorMode.Preliminary =>
                    "Smoke.Graphics.Vulkan.Shaders.viewport.prelim.frag.spv",
                PipelineColorMode.DepthMask =>
                    "Smoke.Graphics.Vulkan.Shaders.viewport.depth.mask.frag.spv",
                PipelineColorMode.DepthOnly => null,
                _ => throw new ArgumentOutOfRangeException(nameof(recipe))
            };
            if (fragmentResource is not null)
                fragmentShader = VulkanShaderLoader.CreateModule(vk, device, fragmentResource, overrideDirectory: overrideDir);

            if (generation != _tracker.CurrentGeneration)
                return;

            var result = TryCreateGraphicsPipeline(
                vk, device, workerCache, in recipe, vertexShader, fragmentShader, PipelineCreateFlags.None, out compiled);
            if (result != Result.Success || compiled.Handle == 0)
            {
                if (compiled.Handle != 0)
                {
                    vk.DestroyPipeline(device, compiled, null);
                    compiled = default;
                }
                if (workerCache.Handle != 0)
                {
                    vk.DestroyPipelineCache(device, workerCache, null);
                    workerCache = default;
                }
                if (generation == _tracker.CurrentGeneration)
                    EnqueueCompleted(new CompletedPipeline(generation, recipe.Slot, default, default, Failed: true));
                return;
            }

            if (generation != _tracker.CurrentGeneration)
            {
                vk.DestroyPipeline(device, compiled, null);
                compiled = default;
                if (workerCache.Handle != 0)
                {
                    vk.DestroyPipelineCache(device, workerCache, null);
                    workerCache = default;
                }
                return;
            }

            EnqueueCompleted(new CompletedPipeline(generation, recipe.Slot, compiled, workerCache, Failed: false));
            compiled = default;
            workerCache = default;
        }
        catch
        {
            if (compiled.Handle != 0)
                vk.DestroyPipeline(device, compiled, null);
            if (workerCache.Handle != 0)
                vk.DestroyPipelineCache(device, workerCache, null);
            if (generation == _tracker.CurrentGeneration)
                EnqueueCompleted(new CompletedPipeline(generation, recipe.Slot, default, default, Failed: true));
        }
        finally
        {
            if (vertexShader.Handle != 0)
                vk.DestroyShaderModule(device, vertexShader, null);
            if (fragmentShader.Handle != 0)
                vk.DestroyShaderModule(device, fragmentShader, null);

            lock (_queueLock)
            {
                if (--_activeWorkers == 0)
                    _idleEvent.Set();
            }
        }
    }

    private void EnqueueCompleted(CompletedPipeline item)
    {
        lock (_queueLock)
        {
            _completed.Enqueue(item);
            Volatile.Write(ref _completedCount, _completed.Count);
        }
    }

    public void PollCompleted(Vk vk, Device device, PipelineCache mainCache, VulkanViewportRenderer renderer)
    {
        if (Volatile.Read(ref _completedCount) == 0)
            return;

        Span<CompletedPipeline> batch = stackalloc CompletedPipeline[AsyncPipelineCompilationTracker.SlotCount];
        while (true)
        {
            var count = 0;
            lock (_queueLock)
            {
                while (count < batch.Length && _completed.TryDequeue(out var item))
                    batch[count++] = item;
                Volatile.Write(ref _completedCount, _completed.Count);
            }

            if (count == 0)
                break;

            var currentGeneration = _tracker.CurrentGeneration;
            for (var i = 0; i < count; i++)
            {
                ref readonly var item = ref batch[i];
                if (item.Generation != currentGeneration)
                {
                    if (item.Pipeline.Handle != 0)
                        vk.DestroyPipeline(device, item.Pipeline, null);
                    if (item.WorkerCache.Handle != 0)
                        vk.DestroyPipelineCache(device, item.WorkerCache, null);
                    continue;
                }

                if (item.Failed)
                {
                    _tracker.TryFail(item.Generation, item.Slot);
                    continue;
                }

                if (item.WorkerCache.Handle != 0)
                {
                    if (mainCache.Handle != 0)
                    {
                        var workerCache = item.WorkerCache;
                        vk.MergePipelineCaches(device, mainCache, 1, &workerCache);
                    }
                    vk.DestroyPipelineCache(device, item.WorkerCache, null);
                }

                renderer.PromoteAsyncPipeline(item.Slot, item.Pipeline);
                _tracker.TryComplete(item.Generation, item.Slot);
            }
        }
    }

    public void CancelAndWait(Vk vk, Device device)
    {
        _tracker.InvalidateGeneration();
        _idleEvent.Wait();

        Span<CompletedPipeline> batch = stackalloc CompletedPipeline[AsyncPipelineCompilationTracker.SlotCount];
        while (true)
        {
            var count = 0;
            lock (_queueLock)
            {
                while (count < batch.Length && _completed.TryDequeue(out var item))
                    batch[count++] = item;
                Volatile.Write(ref _completedCount, _completed.Count);
            }

            if (count == 0)
                break;

            for (var i = 0; i < count; i++)
            {
                ref readonly var item = ref batch[i];
                if (item.Pipeline.Handle != 0 && device.Handle != 0)
                    vk.DestroyPipeline(device, item.Pipeline, null);
                if (item.WorkerCache.Handle != 0 && device.Handle != 0)
                    vk.DestroyPipelineCache(device, item.WorkerCache, null);
            }
        }
    }

    public void Dispose() => _idleEvent.Dispose();
}
