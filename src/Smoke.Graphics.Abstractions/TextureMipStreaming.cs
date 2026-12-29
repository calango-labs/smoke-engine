using Smoke.Extensions;

namespace Smoke.Graphics.Abstractions;

/// <summary>Point-in-time snapshot of GPU device-local VRAM budget and usage reported by the graphics backend.</summary>
public readonly record struct VramBudgetSnapshot(ulong BudgetBytes, ulong UsageBytes, bool IsAvailable)
{
    public static VramBudgetSnapshot Unavailable => default;
    public ulong AvailableBytes => IsAvailable && BudgetBytes > UsageBytes ? BudgetBytes - UsageBytes : 0UL;
    public ulong OverBudgetBytes => IsAvailable && UsageBytes > BudgetBytes ? UsageBytes - BudgetBytes : 0UL;
    public float UsageRatio => IsAvailable && BudgetBytes > 0UL ? (float)((double)UsageBytes / BudgetBytes) : 0f;
}

/// <summary>Backend-agnostic provider of live device-local VRAM budget snapshots for headless-testable mip streaming.</summary>
public interface IVramBudgetProvider
{
    VramBudgetSnapshot QueryVramBudget();
}

/// <summary>Current residency and priority snapshot of a tracked texture slot.</summary>
public readonly record struct TextureMipResidencyState(
    int Width,
    int Height,
    int MipCount,
    int LayerCount,
    TexturePixelFormat Format,
    int ResidentTopMip,
    int TailTopMip,
    int DesiredTopMip,
    float Priority,
    ulong ResidentBytes,
    ulong FullChainBytes);

/// <summary>
/// Hard-VRAM-ceiling dynamic mip-streaming policy paired with Vulkan Host Image Copy and staging uploads.
/// </summary>
public readonly record struct TextureMipStreamingSettings
{
    public bool Enabled { get; init; }
    public ulong VramBudgetBytes { get; init; } = 256UL * 1024 * 1024;
    public int MaxUploadsPerFrame { get; init; } = 4;
    public ulong MaxUploadBytesPerFrame { get; init; } = 4UL * 1024 * 1024;
    public int MinResidentTailDimension { get; init; } = 64;
    public int HysteresisFrames { get; init; } = 4;
    /// <summary>
    /// When true and the graphics backend reports live device-local VRAM usage and budget, tightens the effective
    /// streaming ceiling so total VRAM usage stays within <see cref="DriverBudgetHeadroomFraction"/> of the driver budget.
    /// </summary>
    public bool UseDriverMemoryBudget { get; init; } = true;
    /// <summary>Fraction of driver-reported device-local VRAM budget to target as a ceiling (in (0, 1]).</summary>
    public float DriverBudgetHeadroomFraction { get; init; } = 0.85f;

    public TextureMipStreamingSettings()
    {
    }

    public static TextureMipStreamingSettings Disabled => new() { Enabled = false };
    public static TextureMipStreamingSettings Default => new() { Enabled = true };

    public void Validate()
    {
        if (!Enabled)
            return;
        ArgumentOutOfRangeException.ThrowIfZero(VramBudgetBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxUploadsPerFrame);
        ArgumentOutOfRangeException.ThrowIfZero(MaxUploadBytesPerFrame);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MinResidentTailDimension);
        ArgumentOutOfRangeException.ThrowIfNegative(HysteresisFrames);
        if (UseDriverMemoryBudget &&
            (!float.IsFinite(DriverBudgetHeadroomFraction) || DriverBudgetHeadroomFraction <= 0f || DriverBudgetHeadroomFraction > 1f))
        {
            throw new ArgumentOutOfRangeException(
                nameof(DriverBudgetHeadroomFraction),
                DriverBudgetHeadroomFraction,
                "DriverBudgetHeadroomFraction must be finite and in (0, 1].");
        }
    }
}

/// <summary>Live diagnostics for Vulkan Host Image Copy uploads and dynamic mip residency.</summary>
public readonly record struct TextureMipStreamingStats(
    bool HostImageCopySupported,
    bool HostImageCopyActive,
    long HostImageCopyUploads,
    ulong HostImageCopyBytes,
    long StagingFallbackUploads,
    ulong StagingFallbackBytes,
    int TrackedTextureCount,
    ulong ResidentMipBytes,
    ulong VramBudgetBytes,
    long PromotionCount,
    long DemotionCount);

/// <summary>Direction of a scheduled mip-residency change produced by <see cref="TextureMipStreamingOrchestrator"/>.</summary>
public enum MipStreamingAction : byte
{
    Promote = 0,
    Demote = 1
}

/// <summary>Single scheduled mip-residency transition for one tracked texture slot.</summary>
public readonly record struct MipStreamingOperation(
    int SlotId,
    MipStreamingAction Action,
    int TargetTopMip,
    int PreviousTopMip,
    ulong DeltaBytes);

/// <summary>
/// Fixed-capacity, zero-allocation mip-streaming orchestrator enforcing a hard VRAM budget with priority-based
/// promotion/demotion, per-frame upload throttling, and hysteresis.
/// </summary>
public sealed class TextureMipStreamingOrchestrator
{
    public const int DefaultMaxCapacity = 256;

    private struct TrackedTextureSlot
    {
        public bool Active;
        public int Width;
        public int Height;
        public int MipCount;
        public int LayerCount;
        public TexturePixelFormat Format;
        public int TailTopMip;
        public int ResidentTopMip;
        public int DesiredTopMip;
        public int PendingDesiredTopMip;
        public int DesiredStableFrames;
        public float WorldRadiusMeters;
        public float Priority;
        public ulong ResidentBytes;
        public ulong LastTouchedFrame;
        public ulong EvaluatedFrame;
    }

    private readonly TrackedTextureSlot[] _slots;

    public TextureMipStreamingOrchestrator(int capacity = DefaultMaxCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _slots = new TrackedTextureSlot[capacity];
    }

    public TextureMipStreamingOrchestrator(int capacity, IVramBudgetProvider? budgetProvider)
        : this(capacity)
    {
        BudgetProvider = budgetProvider;
    }

    public IVramBudgetProvider? BudgetProvider { get; set; }
    public TextureMipStreamingSettings Settings { get; private set; } = TextureMipStreamingSettings.Disabled;
    public int Capacity => _slots.Length;
    public int TrackedCount { get; private set; }
    public ulong ResidentMipBytes { get; private set; }
    public ulong VramBudgetBytes => Settings.Enabled ? Settings.VramBudgetBytes : 0UL;
    public ulong EffectiveVramBudgetBytes { get; private set; }
    public long PromotionCount { get; private set; }
    public long DemotionCount { get; private set; }

    public void Configure(in TextureMipStreamingSettings settings)
    {
        if (settings.Enabled)
            settings.Validate();
        Settings = settings;
        EffectiveVramBudgetBytes = settings.Enabled ? settings.VramBudgetBytes : 0UL;
        if (!settings.Enabled)
            return;

        for (var i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            if (!slot.Active)
                continue;
            slot.TailTopMip = ComputeTailTopMip(slot.Width, slot.Height, slot.MipCount, settings.MinResidentTailDimension);
        }
    }

    public void Reset()
    {
        Array.Clear(_slots);
        TrackedCount = 0;
        ResidentMipBytes = 0;
        EffectiveVramBudgetBytes = Settings.Enabled ? Settings.VramBudgetBytes : 0UL;
        PromotionCount = 0;
        DemotionCount = 0;
    }

    public bool TryGetResidency(int slotId, out TextureMipResidencyState state)
    {
        if ((uint)slotId >= (uint)_slots.Length)
        {
            state = default;
            return false;
        }
        ref readonly var slot = ref _slots[slotId];
        if (!slot.Active)
        {
            state = default;
            return false;
        }

        var fullChainBytes = ComputeResidentBytes(
            slot.Width, slot.Height, slot.MipCount, slot.LayerCount, slot.Format, topMip: 0);
        state = new TextureMipResidencyState(
            slot.Width,
            slot.Height,
            slot.MipCount,
            slot.LayerCount,
            slot.Format,
            slot.ResidentTopMip,
            slot.TailTopMip,
            slot.DesiredTopMip,
            slot.Priority,
            slot.ResidentBytes,
            fullChainBytes);
        return true;
    }

    public ulong ComputeEffectiveVramBudget(in VramBudgetSnapshot driverBudget)
    {
        if (!Settings.Enabled)
            return 0UL;
        if (!Settings.UseDriverMemoryBudget || !driverBudget.IsAvailable)
            return Settings.VramBudgetBytes;

        var targetDriverCeiling = (ulong)(driverBudget.BudgetBytes * (double)Settings.DriverBudgetHeadroomFraction);
        var otherUsage = driverBudget.UsageBytes > ResidentMipBytes
            ? driverBudget.UsageBytes - ResidentMipBytes
            : 0UL;
        var driverAllowedForTextures = targetDriverCeiling > otherUsage
            ? targetDriverCeiling - otherUsage
            : 0UL;
        return Math.Min(Settings.VramBudgetBytes, driverAllowedForTextures);
    }

    public int Register(
        int width,
        int height,
        int mipCount,
        int layerCount,
        TexturePixelFormat format,
        int initialTopMip,
        float worldRadiusMeters)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(mipCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(layerCount);
        ArgumentOutOfRangeException.ThrowIfNegative(initialTopMip);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(initialTopMip, mipCount);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(worldRadiusMeters);

        var minTailDimension = Settings.Enabled ? Settings.MinResidentTailDimension : 64;
        var tailTopMip = ComputeTailTopMip(width, height, mipCount, minTailDimension);
        var residentBytes = ComputeResidentBytes(width, height, mipCount, layerCount, format, initialTopMip);

        for (var i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            if (slot.Active)
                continue;

            slot = new TrackedTextureSlot
            {
                Active = true,
                Width = width,
                Height = height,
                MipCount = mipCount,
                LayerCount = layerCount,
                Format = format,
                TailTopMip = tailTopMip,
                ResidentTopMip = initialTopMip,
                DesiredTopMip = initialTopMip,
                PendingDesiredTopMip = initialTopMip,
                DesiredStableFrames = 0,
                WorldRadiusMeters = worldRadiusMeters,
                Priority = 0f,
                ResidentBytes = residentBytes,
                LastTouchedFrame = 0,
                EvaluatedFrame = ulong.MaxValue
            };
            TrackedCount++;
            ResidentMipBytes += residentBytes;
            return i;
        }

        return -1;
    }

    public void Unregister(int slotId)
    {
        if ((uint)slotId >= (uint)_slots.Length)
            return;
        ref var slot = ref _slots[slotId];
        if (!slot.Active)
            return;

        ResidentMipBytes -= slot.ResidentBytes;
        TrackedCount--;
        slot = default;
    }

    public void UpdateObservation(
        int slotId,
        float distanceMeters,
        float screenHeightPixels,
        float verticalFovRadians,
        ulong frameIndex) =>
        UpdateObservation(slotId, distanceMeters, screenHeightPixels, verticalFovRadians, frameIndex, priorityWeight: 1f);

    public void UpdateObservation(
        int slotId,
        float distanceMeters,
        float screenHeightPixels,
        float verticalFovRadians,
        ulong frameIndex,
        float priorityWeight)
    {
        if ((uint)slotId >= (uint)_slots.Length)
            throw new ArgumentOutOfRangeException(nameof(slotId));
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(distanceMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(screenHeightPixels);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(verticalFovRadians);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(priorityWeight);

        ref var slot = ref _slots[slotId];
        if (!slot.Active)
            return;

        var desired = ComputeDesiredTopMip(
            distanceMeters,
            slot.WorldRadiusMeters,
            slot.Width,
            slot.Height,
            slot.MipCount,
            slot.TailTopMip,
            screenHeightPixels,
            verticalFovRadians);

        var distanceScore = 1f / (1f + distanceMeters * 0.05f);
        var deficitBias = desired < slot.ResidentTopMip ? (slot.ResidentTopMip - desired) * 0.5f : 0f;
        slot.Priority = (distanceScore + deficitBias) * priorityWeight;
        slot.DesiredTopMip = desired;
        slot.LastTouchedFrame = frameIndex;

        if (slot.PendingDesiredTopMip == desired)
        {
            if (slot.DesiredStableFrames < int.MaxValue)
                slot.DesiredStableFrames++;
        }
        else
        {
            slot.PendingDesiredTopMip = desired;
            slot.DesiredStableFrames = 1;
        }
    }

    public int Evaluate(ulong frameIndex, Span<MipStreamingOperation> destination)
    {
        var driverBudget = BudgetProvider?.QueryVramBudget() ?? VramBudgetSnapshot.Unavailable;
        return Evaluate(frameIndex, destination, in driverBudget);
    }

    public int Evaluate(ulong frameIndex, Span<MipStreamingOperation> destination, in VramBudgetSnapshot driverBudget)
    {
        if (!Settings.Enabled || TrackedCount == 0 || destination.IsEmpty)
        {
            EffectiveVramBudgetBytes = Settings.Enabled ? ComputeEffectiveVramBudget(in driverBudget) : 0UL;
            return 0;
        }

        var effectiveBudget = ComputeEffectiveVramBudget(in driverBudget);
        EffectiveVramBudgetBytes = effectiveBudget;
        var written = 0;

        // 1. Enforce hard VRAM budget ceiling by demoting lowest-priority textures first.
        while (ResidentMipBytes > effectiveBudget && written < destination.Length)
        {
            var victimIndex = FindLowestPriorityDemotableSlot(excludeSlot: -1, maxPriorityExclusive: float.PositiveInfinity);
            if (victimIndex < 0)
                break;

            var deficit = ResidentMipBytes - effectiveBudget;
            written += EmitDemotionToCoverDeficit(victimIndex, deficit, frameIndex, destination[written..]);
        }

        // 2. Promote highest-priority near textures within frame upload and VRAM caps.
        var uploadsThisFrame = 0;
        var uploadBytesThisFrame = 0UL;
        while (uploadsThisFrame < Settings.MaxUploadsPerFrame && written < destination.Length)
        {
            var bestIndex = FindHighestPriorityPromotableSlot(frameIndex);
            if (bestIndex < 0)
                break;

            ref var candidate = ref _slots[bestIndex];
            candidate.EvaluatedFrame = frameIndex;

            var targetTopMip = candidate.ResidentTopMip - 1;
            var nextBytes = ComputeResidentBytes(
                candidate.Width, candidate.Height, candidate.MipCount, candidate.LayerCount, candidate.Format, targetTopMip);
            var addedBytes = nextBytes - candidate.ResidentBytes;

            if (uploadsThisFrame > 0 && uploadBytesThisFrame + nextBytes > Settings.MaxUploadBytesPerFrame)
                continue;

            if (ResidentMipBytes > effectiveBudget || addedBytes > effectiveBudget - ResidentMipBytes)
            {
                // Avoid evicting lower-priority textures unless their combined reclaimable footprint can fit this promotion.
                var reclaimable = ComputeReclaimableBytes(excludeSlot: bestIndex, maxPriorityExclusive: candidate.Priority);
                var postReclaim = ResidentMipBytes - reclaimable;
                if (postReclaim > effectiveBudget || addedBytes > effectiveBudget - postReclaim)
                    continue;

                while ((ResidentMipBytes > effectiveBudget || addedBytes > effectiveBudget - ResidentMipBytes) &&
                       written + 1 < destination.Length)
                {
                    var victimIndex = FindLowestPriorityDemotableSlot(excludeSlot: bestIndex, maxPriorityExclusive: candidate.Priority);
                    if (victimIndex < 0)
                        break;

                    var deficit = ResidentMipBytes + addedBytes - effectiveBudget;
                    written += EmitDemotionToCoverDeficit(victimIndex, deficit, frameIndex, destination[written..]);
                }
            }

            if (ResidentMipBytes > effectiveBudget || addedBytes > effectiveBudget - ResidentMipBytes)
                continue;

            var prevTopMip = candidate.ResidentTopMip;
            candidate.ResidentTopMip = targetTopMip;
            candidate.ResidentBytes = nextBytes;
            ResidentMipBytes += addedBytes;
            PromotionCount++;
            uploadsThisFrame++;
            uploadBytesThisFrame += nextBytes;

            destination[written++] = new MipStreamingOperation(
                bestIndex,
                MipStreamingAction.Promote,
                targetTopMip,
                prevTopMip,
                addedBytes);
        }

        // 3. Gracefully demote distant textures that have been stable beyond twice the hysteresis window.
        var demoteHysteresis = Settings.HysteresisFrames <= int.MaxValue / 2 ? Settings.HysteresisFrames * 2 : int.MaxValue;
        while (written < destination.Length)
        {
            var farIndex = FindGracefulDemotionSlot(frameIndex, demoteHysteresis);
            if (farIndex < 0)
                break;

            ref var farSlot = ref _slots[farIndex];
            var prevTopMip = farSlot.ResidentTopMip;
            var targetTopMip = Math.Min(farSlot.DesiredTopMip, farSlot.TailTopMip);
            if (targetTopMip <= prevTopMip)
            {
                farSlot.EvaluatedFrame = frameIndex;
                continue;
            }

            var nextBytes = ComputeResidentBytes(
                farSlot.Width, farSlot.Height, farSlot.MipCount, farSlot.LayerCount, farSlot.Format, targetTopMip);
            var freedBytes = farSlot.ResidentBytes - nextBytes;
            farSlot.ResidentTopMip = targetTopMip;
            farSlot.ResidentBytes = nextBytes;
            farSlot.EvaluatedFrame = frameIndex;
            ResidentMipBytes -= freedBytes;
            DemotionCount++;

            destination[written++] = new MipStreamingOperation(
                farIndex,
                MipStreamingAction.Demote,
                targetTopMip,
                prevTopMip,
                freedBytes);
        }

        return written;
    }

    public static int ComputeTailTopMip(int width, int height, int mipCount, int minTailDimension)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(mipCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minTailDimension);

        var mipW = width;
        var mipH = height;
        for (var level = 0; level < mipCount; level++)
        {
            if (Math.Max(mipW, mipH) <= minTailDimension)
                return level;
            mipW = Math.Max(1, mipW >> 1);
            mipH = Math.Max(1, mipH >> 1);
        }

        return mipCount - 1;
    }

    public static int ComputeDesiredTopMip(
        float distanceMeters,
        float worldRadiusMeters,
        int width,
        int height,
        int mipCount,
        int tailTopMip,
        float screenHeightPixels,
        float verticalFovRadians)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(distanceMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(worldRadiusMeters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(mipCount);
        ArgumentOutOfRangeException.ThrowIfNegative(tailTopMip);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(tailTopMip, mipCount);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(screenHeightPixels);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(verticalFovRadians);

        if (distanceMeters <= worldRadiusMeters)
            return 0;

        var tanHalfFov = MathF.Max(1e-4f, MathF.Tan(verticalFovRadians * 0.5f));
        var projectedPixels = worldRadiusMeters * screenHeightPixels / (distanceMeters * tanHalfFov);
        var maxTexDim = Math.Max(width, height);
        var ratio = maxTexDim / MathF.Max(1f, projectedPixels);
        if (ratio <= 1f)
            return 0;

        var desired = (int)MathF.Floor(MathF.Log2(ratio));
        return Math.Clamp(desired, 0, tailTopMip);
    }

    public static ulong ComputeResidentBytes(
        int width,
        int height,
        int mipCount,
        int layerCount,
        TexturePixelFormat format,
        int topMip)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(mipCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(layerCount);
        ArgumentOutOfRangeException.ThrowIfNegative(topMip);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(topMip, mipCount);

        var total = 0UL;
        var mipW = topMip >= 31 ? 1 : Math.Max(1, width >> topMip);
        var mipH = topMip >= 31 ? 1 : Math.Max(1, height >> topMip);
        for (var level = topMip; level < mipCount; level++)
        {
            total += (ulong)RgbaTextureImage.GetMipByteSize(mipW, mipH, format) * (ulong)layerCount;
            mipW = Math.Max(1, mipW >> 1);
            mipH = Math.Max(1, mipH >> 1);
        }

        return total;
    }

    private ulong ComputeReclaimableBytes(int excludeSlot, float maxPriorityExclusive)
    {
        var reclaimable = 0UL;
        for (var i = 0; i < _slots.Length; i++)
        {
            if (i == excludeSlot)
                continue;
            ref readonly var slot = ref _slots[i];
            if (!slot.Active || slot.ResidentTopMip >= slot.TailTopMip || slot.Priority >= maxPriorityExclusive)
                continue;

            var tailBytes = ComputeResidentBytes(
                slot.Width, slot.Height, slot.MipCount, slot.LayerCount, slot.Format, slot.TailTopMip);
            if (slot.ResidentBytes > tailBytes)
                reclaimable += slot.ResidentBytes - tailBytes;
        }

        return reclaimable;
    }

    private int FindLowestPriorityDemotableSlot(int excludeSlot, float maxPriorityExclusive)
    {
        var bestIndex = -1;
        var bestPriority = float.PositiveInfinity;
        var oldestFrame = ulong.MaxValue;

        for (var i = 0; i < _slots.Length; i++)
        {
            if (i == excludeSlot)
                continue;
            ref readonly var slot = ref _slots[i];
            if (!slot.Active || slot.ResidentTopMip >= slot.TailTopMip || slot.Priority >= maxPriorityExclusive)
                continue;

            if (slot.Priority < bestPriority ||
                (slot.Priority == bestPriority && slot.LastTouchedFrame < oldestFrame))
            {
                bestIndex = i;
                bestPriority = slot.Priority;
                oldestFrame = slot.LastTouchedFrame;
            }
        }

        return bestIndex;
    }

    private int FindHighestPriorityPromotableSlot(ulong frameIndex)
    {
        var bestIndex = -1;
        var bestPriority = float.NegativeInfinity;
        var newestFrame = 0UL;

        for (var i = 0; i < _slots.Length; i++)
        {
            ref readonly var slot = ref _slots[i];
            if (!slot.Active ||
                slot.EvaluatedFrame == frameIndex ||
                slot.ResidentTopMip <= slot.DesiredTopMip ||
                slot.DesiredStableFrames < Settings.HysteresisFrames)
                continue;

            if (slot.Priority > bestPriority ||
                (slot.Priority == bestPriority && slot.LastTouchedFrame > newestFrame))
            {
                bestIndex = i;
                bestPriority = slot.Priority;
                newestFrame = slot.LastTouchedFrame;
            }
        }

        return bestIndex;
    }

    private int FindGracefulDemotionSlot(ulong frameIndex, int demoteHysteresis)
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            ref readonly var slot = ref _slots[i];
            if (!slot.Active ||
                slot.EvaluatedFrame == frameIndex ||
                slot.ResidentTopMip >= slot.DesiredTopMip ||
                slot.ResidentTopMip >= slot.TailTopMip ||
                slot.DesiredStableFrames < demoteHysteresis)
                continue;

            return i;
        }

        return -1;
    }

    private int EmitDemotionToCoverDeficit(
        int slotIndex,
        ulong deficitBytes,
        ulong frameIndex,
        Span<MipStreamingOperation> destination)
    {
        if (destination.IsEmpty)
            return 0;

        ref var slot = ref _slots[slotIndex];
        var prevTopMip = slot.ResidentTopMip;
        var targetTopMip = prevTopMip + 1;
        var targetBytes = ComputeResidentBytes(
            slot.Width, slot.Height, slot.MipCount, slot.LayerCount, slot.Format, targetTopMip);

        while (targetTopMip < slot.TailTopMip && slot.ResidentBytes - targetBytes < deficitBytes)
        {
            targetTopMip++;
            targetBytes = ComputeResidentBytes(
                slot.Width, slot.Height, slot.MipCount, slot.LayerCount, slot.Format, targetTopMip);
        }

        var freedBytes = slot.ResidentBytes - targetBytes;
        slot.ResidentTopMip = targetTopMip;
        slot.ResidentBytes = targetBytes;
        slot.EvaluatedFrame = frameIndex;
        ResidentMipBytes -= freedBytes;
        DemotionCount++;

        destination[0] = new MipStreamingOperation(
            slotIndex,
            MipStreamingAction.Demote,
            targetTopMip,
            prevTopMip,
            freedBytes);
        return 1;
    }
}
