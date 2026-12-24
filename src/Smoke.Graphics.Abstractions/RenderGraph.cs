namespace Smoke.Graphics.Abstractions;

/// <summary>Typed handle identifying an image resource tracked by a <see cref="RenderGraphStateTracker"/>.</summary>
public readonly record struct RenderGraphImageHandle(int Index)
{
    public static RenderGraphImageHandle Invalid => new(-1);
    public bool IsValid => Index >= 0;
}

/// <summary>Semantic GPU usage state of a render-graph image resource.</summary>
public enum RenderGraphImageUsage : byte
{
    Undefined = 0,
    ColorAttachmentWrite = 1,
    DepthStencilWrite = 2,
    DepthStencilReadOnly = 3,
    FragmentShaderRead = 4,
    ComputeShaderRead = 5,
    ComputeShaderWrite = 6,
    TransferSrc = 7,
    TransferDst = 8,
    PresentSrc = 9,
    ShaderRead = 10
}

/// <summary>Planned state transition emitted by <see cref="RenderGraphStateTracker"/> for barrier batching.</summary>
public readonly record struct RenderGraphImageTransition(
    RenderGraphImageHandle Handle,
    RenderGraphImageUsage Previous,
    RenderGraphImageUsage Next);

/// <summary>
/// Portable, zero-allocation declarative resource-state tracker for frame render graphs.
/// Tracks per-image usage transitions, elides redundant read-after-read barriers, and batches
/// transitions for single-call synchronization submission (e.g. Vulkan 1.3 <c>vkCmdPipelineBarrier2</c>).
/// </summary>
public sealed class RenderGraphStateTracker
{
    public const int DefaultMaxImages = 64;
    public const int DefaultMaxPendingTransitions = 64;

    private readonly RenderGraphImageUsage[] _usages;
    private readonly RenderGraphImageTransition[] _pending;
    private int _imageCount;
    private int _pendingCount;

    public RenderGraphStateTracker(
        int maxImages = DefaultMaxImages,
        int maxPendingTransitions = DefaultMaxPendingTransitions)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxImages);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPendingTransitions);
        _usages = new RenderGraphImageUsage[maxImages];
        _pending = new RenderGraphImageTransition[maxPendingTransitions];
    }

    public int TrackedImageCount => _imageCount;
    public int PendingTransitionCount => _pendingCount;
    public ReadOnlySpan<RenderGraphImageTransition> PendingTransitions => _pending.AsSpan(0, _pendingCount);

    public void BeginFrame()
    {
        _imageCount = 0;
        _pendingCount = 0;
    }

    public RenderGraphImageHandle RegisterImage(RenderGraphImageUsage initialUsage = RenderGraphImageUsage.Undefined)
    {
        if (_imageCount >= _usages.Length)
            throw new InvalidOperationException($"RenderGraphStateTracker exceeded capacity ({_usages.Length} images).");
        var index = _imageCount++;
        _usages[index] = initialUsage;
        return new RenderGraphImageHandle(index);
    }

    public RenderGraphImageUsage GetUsage(RenderGraphImageHandle handle)
    {
        if ((uint)handle.Index >= (uint)_imageCount)
            throw new ArgumentOutOfRangeException(nameof(handle));
        return _usages[handle.Index];
    }

    /// <summary>
    /// Declares that <paramref name="handle"/> will be used in <paramref name="nextUsage"/>.
    /// Returns true if a barrier transition was queued, or false if the transition is a redundant read-after-read no-op.
    /// </summary>
    public bool DeclareUsage(RenderGraphImageHandle handle, RenderGraphImageUsage nextUsage)
    {
        if ((uint)handle.Index >= (uint)_imageCount)
            throw new ArgumentOutOfRangeException(nameof(handle));

        var previous = _usages[handle.Index];
        if (previous == nextUsage && IsReadOnly(nextUsage))
            return false;

        _usages[handle.Index] = nextUsage;
        if (_pendingCount >= _pending.Length)
            throw new InvalidOperationException($"RenderGraphStateTracker exceeded pending barrier capacity ({_pending.Length}).");

        _pending[_pendingCount++] = new RenderGraphImageTransition(handle, previous, nextUsage);
        return true;
    }

    public void ClearPending() => _pendingCount = 0;

    public static bool IsReadOnly(RenderGraphImageUsage usage) =>
        usage is RenderGraphImageUsage.DepthStencilReadOnly
            or RenderGraphImageUsage.FragmentShaderRead
            or RenderGraphImageUsage.ComputeShaderRead
            or RenderGraphImageUsage.ShaderRead
            or RenderGraphImageUsage.TransferSrc
            or RenderGraphImageUsage.PresentSrc;
}

/// <summary>Lifetime and memory requirements for a transient render-graph image target.</summary>
public readonly record struct TransientImageDescriptor(
    int ResourceId,
    int FirstPass,
    int LastPass,
    ulong SizeBytes,
    ulong AlignmentBytes = 65536);

/// <summary>Planned heap offset assignment for a transient render-graph target.</summary>
public readonly record struct TransientMemoryPlacement(
    int ResourceId,
    ulong HeapOffsetBytes,
    ulong SizeBytes);

/// <summary>Aggregate aliasing efficiency metrics emitted by <see cref="TransientResourceAliasPlanner"/>.</summary>
public readonly record struct TransientAliasPlanSummary(
    int ResourceCount,
    ulong UnaliasedTotalBytes,
    ulong AliasedPeakHeapBytes,
    double MemorySavingsRatio);

/// <summary>
/// Zero-allocation lifetime-interval memory aliaser for transient render-graph targets.
/// Packs non-overlapping pass lifetimes onto shared heap offsets to minimize transient VRAM footprint.
/// </summary>
public sealed class TransientResourceAliasPlanner
{
    private struct PlacedSpan
    {
        public int FirstPass;
        public int LastPass;
        public ulong Offset;
        public ulong End;
    }

    private readonly int[] _sortOrder;
    private readonly PlacedSpan[] _placed;

    public TransientResourceAliasPlanner(int maxResources = RenderGraphStateTracker.DefaultMaxImages)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResources);
        _sortOrder = new int[maxResources];
        _placed = new PlacedSpan[maxResources];
    }

    public int MaxResources => _sortOrder.Length;

    /// <summary>
    /// Computes physical heap placements for <paramref name="descriptors"/> into <paramref name="placements"/>
    /// without allocating managed heap memory.
    /// </summary>
    public TransientAliasPlanSummary Plan(
        ReadOnlySpan<TransientImageDescriptor> descriptors,
        Span<TransientMemoryPlacement> placements)
    {
        if (descriptors.Length > _sortOrder.Length)
            throw new ArgumentException($"Descriptor count ({descriptors.Length}) exceeds planner capacity ({_sortOrder.Length}).", nameof(descriptors));
        if (placements.Length < descriptors.Length)
            throw new ArgumentException("Placements span must be at least as long as descriptors.", nameof(placements));

        if (descriptors.IsEmpty)
            return new TransientAliasPlanSummary(0, 0, 0, 0.0);

        ulong unaliasedTotal = 0;
        for (var i = 0; i < descriptors.Length; i++)
        {
            ref readonly var d = ref descriptors[i];
            ArgumentOutOfRangeException.ThrowIfNegative(d.FirstPass);
            if (d.LastPass < d.FirstPass)
                throw new ArgumentOutOfRangeException(nameof(descriptors), "LastPass must be >= FirstPass.");
            if (d.SizeBytes == 0)
                throw new ArgumentOutOfRangeException(nameof(descriptors), "SizeBytes must be positive.");
            _sortOrder[i] = i;
            unaliasedTotal += d.SizeBytes;
        }

        // Insertion sort descending by SizeBytes (then FirstPass ascending) without allocating.
        for (var i = 1; i < descriptors.Length; i++)
        {
            var key = _sortOrder[i];
            var keySize = descriptors[key].SizeBytes;
            var keyFirst = descriptors[key].FirstPass;
            var j = i - 1;
            while (j >= 0)
            {
                var other = _sortOrder[j];
                var otherSize = descriptors[other].SizeBytes;
                if (otherSize > keySize || (otherSize == keySize && descriptors[other].FirstPass <= keyFirst))
                    break;
                _sortOrder[j + 1] = other;
                j--;
            }
            _sortOrder[j + 1] = key;
        }

        var placedCount = 0;
        ulong peakHeapBytes = 0;

        for (var i = 0; i < descriptors.Length; i++)
        {
            var idx = _sortOrder[i];
            ref readonly var desc = ref descriptors[idx];
            var align = Math.Max(1UL, desc.AlignmentBytes);

            ulong candidateOffset = 0;
            while (true)
            {
                candidateOffset = AlignUp(candidateOffset, align);
                var candidateEnd = candidateOffset + desc.SizeBytes;
                var collided = false;

                for (var p = 0; p < placedCount; p++)
                {
                    ref readonly var active = ref _placed[p];
                    var lifetimesOverlap = !(active.LastPass < desc.FirstPass || desc.LastPass < active.FirstPass);
                    if (!lifetimesOverlap)
                        continue;

                    if (candidateOffset < active.End && candidateEnd > active.Offset)
                    {
                        candidateOffset = active.End;
                        collided = true;
                        break;
                    }
                }

                if (!collided)
                    break;
            }

            _placed[placedCount++] = new PlacedSpan
            {
                FirstPass = desc.FirstPass,
                LastPass = desc.LastPass,
                Offset = candidateOffset,
                End = candidateOffset + desc.SizeBytes
            };
            placements[idx] = new TransientMemoryPlacement(desc.ResourceId, candidateOffset, desc.SizeBytes);
            peakHeapBytes = Math.Max(peakHeapBytes, candidateOffset + desc.SizeBytes);
        }

        var savings = unaliasedTotal > 0 ? 1.0 - (peakHeapBytes / (double)unaliasedTotal) : 0.0;
        return new TransientAliasPlanSummary(descriptors.Length, unaliasedTotal, peakHeapBytes, Math.Max(0.0, savings));
    }

    private static ulong AlignUp(ulong value, ulong alignment)
    {
        var rem = value % alignment;
        return rem == 0 ? value : value + (alignment - rem);
    }
}
