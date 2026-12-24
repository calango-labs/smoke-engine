namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Bounded pool of reusable host-visible Vulkan staging buffers that eliminates repeated
/// <c>vkCreateBuffer</c>/<c>vkFreeMemory</c> churn during chunk streaming while capping transient VRAM retention.
/// </summary>
internal sealed class VulkanStagingBufferPool(ulong maxRetainedBytes = VulkanStagingBufferPool.DefaultMaxRetainedBytes)
{
    public const ulong DefaultMaxRetainedBytes = 8UL * 1024 * 1024;

    private readonly List<PooledEntry> _free = new(32);

    public ulong MaxRetainedBytes { get; } = maxRetainedBytes;
    public ulong TotalRetainedBytes { get; private set; }
    public int PooledCount => _free.Count;
    public int ReuseCount { get; private set; }
    public int TrimCount { get; private set; }

    public bool TryRent(ulong requiredBytes, out GpuBuffer buffer)
    {
        if (requiredBytes == 0)
        {
            buffer = default;
            return false;
        }

        var maxAllowed = Math.Max(requiredBytes * 2UL, requiredBytes + 65536UL);
        var bestIndex = -1;
        var bestSize = ulong.MaxValue;
        for (var i = 0; i < _free.Count; i++)
        {
            var entry = _free[i];
            if (entry.UsableBytes >= requiredBytes && entry.UsableBytes <= maxAllowed && entry.UsableBytes < bestSize)
            {
                bestSize = entry.UsableBytes;
                bestIndex = i;
            }
        }

        if (bestIndex < 0)
        {
            buffer = default;
            return false;
        }

        var chosen = _free[bestIndex];
        var last = _free.Count - 1;
        if (bestIndex != last)
            _free[bestIndex] = _free[last];
        _free.RemoveAt(last);

        TotalRetainedBytes -= chosen.Buffer.AllocatedBytes;
        ReuseCount++;
        buffer = chosen.Buffer;
        return true;
    }

    /// <summary>
    /// Attempts to retain <paramref name="buffer"/> for future uploads. Returns <see langword="false"/> when
    /// retaining it would exceed <see cref="MaxRetainedBytes"/>, signaling the caller to destroy it immediately.
    /// </summary>
    public bool TryReturn(in GpuBuffer buffer, ulong usableBytes)
    {
        if (buffer.Handle.Handle == 0 || usableBytes == 0 || buffer.AllocatedBytes > MaxRetainedBytes ||
            TotalRetainedBytes + buffer.AllocatedBytes > MaxRetainedBytes)
        {
            return false;
        }

        _free.Add(new PooledEntry(buffer, usableBytes));
        TotalRetainedBytes += buffer.AllocatedBytes;
        return true;
    }

    /// <summary>Evicts buffers from the pool until <see cref="TotalRetainedBytes"/> fits within <paramref name="targetBytes"/>.</summary>
    public int TrimToBudget(ulong targetBytes, List<GpuBuffer> evicted)
    {
        var count = 0;
        while (TotalRetainedBytes > targetBytes && _free.Count > 0)
        {
            var last = _free.Count - 1;
            var entry = _free[last];
            _free.RemoveAt(last);
            TotalRetainedBytes -= entry.Buffer.AllocatedBytes;
            evicted.Add(entry.Buffer);
            TrimCount++;
            count++;
        }
        return count;
    }

    public int DrainAll(List<GpuBuffer> drained)
    {
        var count = _free.Count;
        for (var i = 0; i < count; i++)
            drained.Add(_free[i].Buffer);
        _free.Clear();
        TotalRetainedBytes = 0;
        return count;
    }

    private readonly record struct PooledEntry(GpuBuffer Buffer, ulong UsableBytes);
}
