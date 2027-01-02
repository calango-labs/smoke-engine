using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer : IViewportRendererDiagnostics
{
    partial void QueryCloudImageBytes(ref ulong bytes);

    internal ulong CloudImageBytes()
    {
        ulong bytes = 0;
        QueryCloudImageBytes(ref bytes);
        return bytes;
    }

#if SMOKE_UPLOAD_DIAGNOSTICS
    MeshMemoryRecord[] IViewportRendererDiagnostics.CaptureMeshMemory()
    {
        var seen = new HashSet<MeshResources>();
        var entries = new List<MeshMemoryRecord>();
        var seenImages = new HashSet<ulong>();
        void Add(string name, MeshResources? mesh, MeshMemoryCategory category)
        {
            if (mesh is null || !seen.Add(mesh))
                return;
            ulong images = 0;
            foreach (var image in mesh.Images)
                if (seenImages.Add(image.Handle.Handle))
                    images += image.AllocatedBytes;
            entries.Add(new(name, mesh.Vertices.AllocatedBytes + mesh.Indices.AllocatedBytes + mesh.SkinWeights.AllocatedBytes,
                images, mesh.MaterialUniforms.AllocatedBytes, mesh.StaticBatchUses, category));
        }

        Add(_uploadedMesh.Name, _geometry, MeshMemoryCategory.Primary);
        foreach (var batch in _meshBatches.Values)
        {
            Add(batch.DiagnosticName, batch.Geometry, batch.MemoryCategory);
            if (batch.DistantShadowGeometry is not null)
                Add(batch.DiagnosticName + " (shadow)", batch.DistantShadowGeometry, MeshMemoryCategory.Shadow);
        }
        foreach (var batch in _skinnedBatches.Values)
            Add(batch.DiagnosticName, batch.Geometry, MeshMemoryCategory.Skinned);
        return entries.ToArray();
    }

    private bool _measureUploads;
    private TimeSpan _imageTime, _descriptorTime, _submitTime, _waitTime;
    private ulong _peakStaging;
    private int _uploadCommands, _uploadSubmissions, _uploadWaits;

    void IViewportRendererDiagnostics.BeginUploadMeasurement()
    {
        _imageTime = _descriptorTime = _submitTime = _waitTime = default;
        _peakStaging = 0;
        _uploadCommands = _uploadSubmissions = _uploadWaits = 0;
        _measureUploads = true;
    }

    MeshUploadTiming IViewportRendererDiagnostics.EndUploadMeasurement()
    {
        _measureUploads = false;
        return new(_imageTime, _descriptorTime, _submitTime, _waitTime, _uploadCommands, _uploadSubmissions, _uploadWaits, _peakStaging);
    }

    private long StartUploadMeasurement() => _measureUploads ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
    private static void FinishUploadMeasurement(long start, ref TimeSpan duration)
    {
        if (start != 0)
            duration += System.Diagnostics.Stopwatch.GetElapsedTime(start);
    }
#endif

    int IViewportRendererDiagnostics.MaximumMemoryHeaps => MaximumMemoryHeaps;

    ViewportMemorySnapshot IViewportRendererDiagnostics.GetMemorySnapshot()
    {
        var usage = _meshUsage.Snapshot;
        return new ViewportMemorySnapshot(
            usage.DeviceLocalBytes,
            usage.StagingBytes,
            _memoryBlocks?.TotalAllocatedBytes ?? 0UL,
            usage.PeakAllocatedBytes);
    }

    void IViewportRendererDiagnostics.TrimTransientMemory() => TrimStagingPool(0UL);

    ViewportFrameStats IViewportRendererDiagnostics.LastPresentedFrameStats
    {
        get
        {
            var vis = LastPresentedVisibility;
            var sub = LastPresentedSubmission;
            var shd = LastPresentedShadows;
            var skin = LastPresentedSkinning;
            return new ViewportFrameStats(
                vis.Candidates,
                vis.VisiblePoses,
                vis.DrawCalls,
                vis.SubmittedTriangles,
                vis.SelectionTicks,
                shd.SelectionTicks,
                skin.Instances,
                sub.FenceWaitTicks,
                sub.ImageAcquireTicks,
                sub.CommandRecordingTicks,
                sub.QueueSubmitTicks,
                sub.QueuePresentTicks);
        }
    }

    ViewportGpuFrameTiming? IViewportRendererDiagnostics.LastCompletedGpuTiming =>
        ToViewportGpuTiming(LastCompletedGpuTiming);

    DynamicRenderScaleStats IViewportRendererDiagnostics.DynamicRenderScaleStats => DynamicRenderScaleStats;

    /// <summary>Hardware capability snapshot, chosen quality tier, and active fallbacks for the selected Vulkan adapter.</summary>
    public GraphicsHardwareAssessment? HardwareAssessment => _hardwareAssessment;

    GraphicsHardwareAssessment? IViewportRendererDiagnostics.HardwareAssessment => _hardwareAssessment;

    ViewportGpuFrameTiming? IViewportRendererDiagnostics.CompleteGpuTiming() =>
        ToViewportGpuTiming(CompleteGpuTiming());

    int IViewportRendererDiagnostics.QueryMemoryHeapBudgets(Span<ViewportMemoryHeapBudget> destination)
    {
        var count = Math.Min(destination.Length, MaximumMemoryHeaps);
        if (count == 0)
            return 0;

        Span<VulkanMemoryHeapBudget> vulkanHeaps = stackalloc VulkanMemoryHeapBudget[count];
        var written = QueryMemoryHeapBudgets(vulkanHeaps);
        for (var i = 0; i < written; i++)
        {
            var heap = vulkanHeaps[i];
            destination[i] = new ViewportMemoryHeapBudget(
                heap.HeapIndex,
                heap.DeviceLocal,
                heap.CapacityBytes,
                heap.BudgetBytes,
                heap.UsageBytes);
        }

        return written;
    }

    private static ViewportGpuFrameTiming? ToViewportGpuTiming(VulkanGpuFrameTiming? timing) =>
        timing is { } t
            ? new ViewportGpuFrameTiming(t.Present, t.Milliseconds, t.ShadowMilliseconds, t.SceneMilliseconds)
            : null;
}
