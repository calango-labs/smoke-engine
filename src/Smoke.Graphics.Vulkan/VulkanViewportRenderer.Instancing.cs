using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Diagnostics;

namespace Smoke.Graphics.Vulkan;

/// <summary>CPU stopwatch ticks for a successfully presented frame.</summary>
public readonly record struct VulkanViewportSubmission(
    long InstancePreparationTicks, long InstanceUploadTicks, long CommandRecordingTicks, long QueueSubmitTicks,
    int InstanceBytes)
{
    public long FenceWaitTicks { get; init; }
    public long ImageAcquireTicks { get; init; }
    public long QueuePresentTicks { get; init; }
}

/// <summary>Host-visible instance buffer usage. Byte counts reflect Vulkan allocation requests.</summary>
public readonly record struct VulkanInstanceResources(int LiveAllocations, ulong AllocatedBytes, ulong PeakAllocatedBytes);

public sealed unsafe partial class VulkanViewportRenderer
{
    /// <summary>Byte stride of one GPU instance record in the host-visible instance vertex buffer.</summary>
    public const int InstanceStrideBytes = 19 * sizeof(uint);

    private Pipeline _instancedPipeline;
    private Pipeline _blendPipeline;
    private Pipeline _instancedBlendPipeline;
    private GpuBuffer _instanceBuffer => _instanceBufferStore.CurrentBuffer;

    /// <summary>Batches selected explicit poses into one indexed draw per primitive. Enabled by default.</summary>
    public bool GpuInstancingEnabled { get; set; } = true;

    public VulkanViewportSubmission LastPresentedSubmission { get; private set; }

    /// <summary>Measures CPU time spent waiting for the previous frame, acquiring an image and presenting it.</summary>
    public bool FrameWaitTimingEnabled { get; set; }

    public VulkanInstanceResources InstanceResourcesUsage => _instanceBufferStore.Usage;

    /// <summary>
    /// Packs the color pass's instances (primary mesh, then batches) followed by the shadow casters per cascade directly into
    /// mapped host memory (zero intermediate CPU copy). <paramref name="writtenBytes"/> counts color-pass bytes only.
    /// </summary>
    private void UploadInstances(ReadOnlySpan<ViewportMeshInstance> instances, ReadOnlySpan<int> selected,
        int colorTotal, bool primaryInstanced, int cascadeCount, int localShadowCount, int casterTotal,
        in InstanceOpacityContext opacityContext,
        out long preparationTicks, out long uploadTicks, out int writtenBytes)
    {
        var start = Stopwatch.GetTimestamp();
        var total = colorTotal + casterTotal;
        var packed = _instanceBufferStore.AcquireMappedSpan(_frameIndex, total);
        var offset = 0;
        if (colorTotal != 0)
        {
            VulkanInstanceBuffer.PackWithOpacity(
                instances,
                selected,
                packed,
                in _meshBounds,
                _meshInstances is null ? default : _primaryInstanceBounds,
                grassCardCullRange: null,
                in opacityContext);
            offset = selected.Length;
            var orderedBatches = _orderedBatches.AsSpan(0, _orderedBatchCount);
            foreach (var batch in orderedBatches)
            {
                VulkanInstanceBuffer.PackWithOpacity(
                    batch.Instances,
                    batch.Selection.AsSpan(0, batch.VisibleCount),
                    packed[offset..],
                    in batch.Bounds,
                    batch.TransformedBounds,
                    CullUnexpandedGrassCards ? batch.GrassCardCullRange : null,
                    in opacityContext);
                offset += batch.VisibleCount;
            }
        }
        if (casterTotal != 0)
        {
            for (var cascade = 0; cascade < cascadeCount; cascade++)
            {
                if (primaryInstanced)
                {
                    var primaryCasters = GetPrimarySelectedCasters(cascade);
                    VulkanInstanceBuffer.Pack(instances, primaryCasters, packed[offset..]);
                    offset += primaryCasters.Length;
                }
                if (offset < total)
                {
                    foreach (var batch in _meshBatches.Values)
                    {
                        var batchCasters = batch.GetSelectedCasters(cascade);
                        VulkanInstanceBuffer.Pack(batch.Instances, batchCasters, packed[offset..]);
                        offset += batchCasters.Length;
                    }
                }
            }
            for (var slot = 0; slot < localShadowCount; slot++)
            {
                if (primaryInstanced)
                {
                    var primaryCasters = GetPrimarySelectedLocalCasters(slot);
                    VulkanInstanceBuffer.Pack(instances, primaryCasters, packed[offset..]);
                    offset += primaryCasters.Length;
                }
                if (offset < total)
                {
                    foreach (var batch in _meshBatches.Values)
                    {
                        var batchCasters = batch.GetSelectedLocalCasters(slot);
                        VulkanInstanceBuffer.Pack(batch.Instances, batchCasters, packed[offset..]);
                        offset += batchCasters.Length;
                    }
                }
            }
        }
        writtenBytes = checked(colorTotal * sizeof(GpuInstance));
        var done = Stopwatch.GetTimestamp();
        preparationTicks = done - start;
        uploadTicks = 0;
    }

    private void DestroyInstanceBuffer() => _instanceBufferStore.DestroyAll();
}
