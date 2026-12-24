namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Frame-indexed deferred disposal queue for GPU resources that may still be referenced by in-flight frames.
/// </summary>
internal sealed class VulkanDeferredDisposalQueue
{
    private readonly Queue<(IDisposable Resource, ulong SafeAfterFrame)> _entries = new();

    public void Enqueue(IDisposable resource, ulong safeAfterFrame) =>
        _entries.Enqueue((resource, safeAfterFrame));

    public int Flush(ulong submittedFrameCounter, bool forceAll = false)
    {
        var disposed = 0;
        while (_entries.TryPeek(out var entry) && (forceAll || entry.SafeAfterFrame <= submittedFrameCounter))
        {
            _entries.Dequeue();
            entry.Resource.Dispose();
            disposed++;
        }
        return disposed;
    }
}
