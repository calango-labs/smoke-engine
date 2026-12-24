namespace Smoke.Graphics.Vulkan;

/// <summary>Identity and element counts of the uploaded mesh used by a successful present.</summary>
public readonly record struct VulkanPresentedMesh(string Name, int VertexCount, int IndexCount);

/// <summary>Mesh buffer and sampled-image resources, including staging. Sizes are Vulkan allocation requests.</summary>
public readonly record struct VulkanMeshResources(
    int LiveBuffers, int LiveImages, int LiveAllocations, int PeakAllocations,
    ulong DeviceLocalBytes, ulong StagingBytes, ulong PeakAllocatedBytes);

/// <summary>Tracks live and peak Vulkan mesh buffer, sampled image, and staging memory allocations.</summary>
internal sealed class VulkanMeshUsageTracker
{
    private int _buffers;
    private int _images;
    private int _allocations;
    private int _peakAllocations;
    private ulong _deviceLocalBytes;
    private ulong _stagingBytes;
    private ulong _peakBytes;

    public VulkanMeshResources Snapshot => new(
        _buffers, _images, _allocations, _peakAllocations,
        _deviceLocalBytes, _stagingBytes, _peakBytes);

    public void TrackBufferCreated() => _buffers++;
    public void TrackBufferDestroyed() => _buffers--;
    public void TrackImageCreated() => _images++;
    public void TrackImageDestroyed() => _images--;

    public void RecordAllocation(ulong bytes, bool staging)
    {
        if (staging)
            _stagingBytes += bytes;
        else
            _deviceLocalBytes += bytes;

        _peakAllocations = Math.Max(_peakAllocations, ++_allocations);
        _peakBytes = Math.Max(_peakBytes, _deviceLocalBytes + _stagingBytes);
    }

    public void RecordFree(ulong bytes, bool staging)
    {
        if (staging)
            _stagingBytes -= bytes;
        else
            _deviceLocalBytes -= bytes;

        _allocations--;
    }
}
