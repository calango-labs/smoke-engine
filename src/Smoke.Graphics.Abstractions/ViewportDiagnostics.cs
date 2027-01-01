namespace Smoke.Graphics.Abstractions;

/// <summary>Elapsed GPU time for a successful present.</summary>
/// <param name="Present">Presented frame index associated with this sample.</param>
/// <param name="Milliseconds">From the start of the command buffer to the end of the color render pass, shadow pass included.</param>
/// <param name="ShadowMilliseconds">From the start of the command buffer to the end of the shadow pass; near zero without shadows.</param>
/// <param name="SceneMilliseconds">The scene render pass: opaque and alpha-tested geometry, sky and translucent geometry.</param>
public readonly record struct ViewportGpuFrameTiming(
    ulong Present,
    double Milliseconds,
    double ShadowMilliseconds,
    double SceneMilliseconds = 0)
{
    /// <summary>Remaining GPU time after shadow and scene passes (post-processing and UI).</summary>
    public double PostMilliseconds => Math.Max(0, Milliseconds - ShadowMilliseconds - SceneMilliseconds);
}

/// <summary>Capacity and driver estimates for a graphics memory heap, in bytes.</summary>
public readonly record struct ViewportMemoryHeapBudget(
    int HeapIndex,
    bool DeviceLocal,
    ulong CapacityBytes,
    ulong BudgetBytes,
    ulong UsageBytes);

/// <summary>Per-frame CPU submission, visibility, shadow, and skinning diagnostics from a viewport renderer.</summary>
public readonly record struct ViewportFrameStats(
    int Candidates,
    int VisiblePoses,
    int DrawCalls,
    long SubmittedTriangles,
    long VisibilitySelectionTicks,
    long ShadowSelectionTicks,
    int SkinnedInstances,
    long FenceWaitTicks,
    long ImageAcquireTicks,
    long CommandRecordingTicks,
    long QueueSubmitTicks,
    long QueuePresentTicks);

/// <summary>Retained GPU memory vs. transient staging pool usage snapshot.</summary>
public readonly record struct ViewportMemorySnapshot(
    ulong RetainedDeviceLocalBytes,
    ulong TransientStagingBytes,
    ulong MemoryBlockPoolBytes,
    ulong PeakAllocatedBytes);

/// <summary>Graphics-API-agnostic frame timing, visibility, and memory budget diagnostics contract.</summary>
public interface IViewportRendererDiagnostics
{
    MeshMemoryRecord[] CaptureMeshMemory() => [];
    ViewportMemorySnapshot GetMemorySnapshot() => default;
    void TrimTransientMemory() { }
    void BeginUploadMeasurement() { }
    MeshUploadTiming EndUploadMeasurement() => default;
    string DeviceName { get; }
    Version? ApiVersion { get; }
    uint Width { get; }
    uint Height { get; }
    ulong PresentedFrameCount { get; }
    int MaximumMemoryHeaps { get; }

    bool FrameWaitTimingEnabled { get; set; }
    bool GpuTimingEnabled { get; set; }

    ViewportFrameStats LastPresentedFrameStats { get; }
    ViewportGpuFrameTiming? LastCompletedGpuTiming { get; }
    DynamicRenderScaleStats DynamicRenderScaleStats => default;
    GraphicsHardwareAssessment? HardwareAssessment => null;
    /// <summary>The opt-in settings that are on but have no effect right now.</summary>
    IgnoredRenderSettings IgnoredSettings => IgnoredRenderSettings.None;

    ViewportGpuFrameTiming? CompleteGpuTiming();
    void EnableMemoryBudgetDiagnostics();
    int QueryMemoryHeapBudgets(Span<ViewportMemoryHeapBudget> destination);
}

/// <summary>CPU intervals for scene uploads. Recording includes staging, not GPU execution.</summary>
public readonly record struct MeshUploadTiming(TimeSpan Images, TimeSpan Descriptors, TimeSpan Submit,
    TimeSpan Wait, int Commands, int Submissions, int Waits, ulong PeakStagingBytes = 0);

/// <summary>Explicit GPU memory ownership category for a live mesh allocation.</summary>
public enum MeshMemoryCategory : byte
{
    Scene = 0,
    Primary = 1,
    Terrain = 2,
    Road = 3,
    Shadow = 4,
    Skinned = 5
}

/// <summary>Pipeline cache startup statistics exposed without referencing a concrete graphics backend.</summary>
public readonly record struct PipelineCacheDiagnosticSummary(
    bool LoadedFromDisk,
    int LoadedBytes,
    string? CachePath,
    long PipelineCreationTicks);

/// <summary>Optional diagnostics contract implemented by renderers that persist compiled pipelines.</summary>
public interface IPipelineCacheDiagnostics
{
    PipelineCacheDiagnosticSummary PipelineCacheDiagnostics { get; }
}

/// <summary>One unique live mesh allocation set. Excludes pool slack, transient buffers and render targets.</summary>
public readonly record struct MeshMemoryRecord(
    string Name,
    ulong GeometryBytes,
    ulong ImageBytes,
    ulong UniformBytes,
    int Uses,
    MeshMemoryCategory Category = MeshMemoryCategory.Scene);
