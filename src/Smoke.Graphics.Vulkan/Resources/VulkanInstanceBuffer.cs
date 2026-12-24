using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Manages persistently mapped, per-frame-in-flight host-visible GPU instance vertex buffers.
/// </summary>
internal sealed class VulkanInstanceBuffer(IVulkanPassHost host, int maxFramesInFlight)
{
    private readonly VulkanMappedBufferRing<GpuInstance> _ring =
        new(host, maxFramesInFlight, BufferUsageFlags.VertexBufferBit, "instances");

    public GpuBuffer CurrentBuffer => _ring.CurrentBuffer;
    public VulkanInstanceResources Usage => _ring.Usage;

    public Span<GpuInstance> AcquireMappedSpan(int slot, int requiredCount) =>
        _ring.AcquireMappedSpan(slot, requiredCount, out _);

    public static void Pack(ReadOnlySpan<ViewportMeshInstance> instances, ReadOnlySpan<int> selected, Span<GpuInstance> destination)
    {
        for (var i = 0; i < selected.Length; i++)
        {
            ref readonly var pose = ref instances[selected[i]];
            destination[i] = GpuInstance.Pack(in pose, pose.Opacity);
        }
    }

    public static void PackWithOpacity(
        ReadOnlySpan<ViewportMeshInstance> instances,
        ReadOnlySpan<int> selected,
        Span<GpuInstance> destination,
        in BoundingBox3 bounds,
        ReadOnlySpan<ViewFrustum.TransformedBox> transformedBounds,
        MeshDistanceRange? grassCardCullRange,
        in VulkanViewportRenderer.InstanceOpacityContext opacityContext)
    {
        if (!opacityContext.IsActive)
        {
            Pack(instances, selected, destination);
            return;
        }

        var hasTransformedBounds = !transformedBounds.IsEmpty;
        for (var i = 0; i < selected.Length; i++)
        {
            var idx = selected[i];
            ref readonly var pose = ref instances[idx];
            var transformedBound = hasTransformedBounds ? transformedBounds[idx] : default;
            var opacity = VulkanViewportRenderer.ComputeEffectiveOpacity(
                in pose, in bounds, in transformedBound, hasTransformedBounds, grassCardCullRange, in opacityContext);
            destination[i] = GpuInstance.Pack(in pose, opacity);
        }
    }

    public void DestroyAll() => _ring.DestroyAll();
}
