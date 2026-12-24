using Smoke.Hosting;

namespace Smoke.UI;

/// <summary>
/// Allocation-free fixed-slot registry of transient HUD banner timers and integer payloads
/// fed directly or via <see cref="BannerNoticeEvent"/> on <see cref="GameEventBus"/>.
/// </summary>
public sealed class BannerTracker(int maxCategories = 16)
{
    private struct Slot
    {
        public float RemainingSeconds;
        public int Payload;
    }

    private readonly Slot[] _slots = new Slot[Math.Max(maxCategories, 1)];

    public int Capacity => _slots.Length;

    public void Show(int categoryId, float durationSeconds, int payload = 0, bool extendOnly = false)
    {
        if ((uint)categoryId >= (uint)_slots.Length || !float.IsFinite(durationSeconds) || durationSeconds <= 0f)
            return;

        ref var slot = ref _slots[categoryId];
        if (extendOnly)
        {
            if (durationSeconds > slot.RemainingSeconds)
                slot.RemainingSeconds = durationSeconds;
            slot.Payload = payload;
            return;
        }

        slot.RemainingSeconds = durationSeconds;
        slot.Payload = payload;
    }

    public void Tick(float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            return;

        for (var i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            if (slot.RemainingSeconds <= 0f)
                continue;

            slot.RemainingSeconds -= deltaSeconds;
            if (slot.RemainingSeconds <= 0f)
            {
                slot.RemainingSeconds = 0f;
                slot.Payload = 0;
            }
        }
    }

    public float GetRemainingSeconds(int categoryId) =>
        (uint)categoryId < (uint)_slots.Length ? _slots[categoryId].RemainingSeconds : 0f;

    public int GetPayload(int categoryId) =>
        (uint)categoryId < (uint)_slots.Length ? _slots[categoryId].Payload : 0;

    public bool IsActive(int categoryId) => GetRemainingSeconds(categoryId) > 0f;

    public void Clear(int categoryId)
    {
        if ((uint)categoryId >= (uint)_slots.Length)
            return;
        _slots[categoryId] = default;
    }

    public void ClearAll() => Array.Clear(_slots);
}

/// <summary>
/// Advances active <see cref="BannerTracker"/> timers during update and applies any
/// <see cref="BannerNoticeEvent"/> published during fixed or variable update before the frame ends.
/// </summary>
public sealed partial class BannerTrackerSubsystem : GameSubsystem
{
    private BannerTracker tracker = null!;
    protected override void OnInitialize() => tracker = Services.GetRequired<BannerTracker>();
    public override int ExecutionOrder => -95;

    protected override void OnUpdate(in FrameStepContext frame) =>
        tracker.Tick(frame.RenderDeltaSecondsF);

    protected override void OnLateUpdate(in FrameStepContext frame)
    {
        var notices = Events.Read<BannerNoticeEvent>();
        for (var i = 0; i < notices.Length; i++)
        {
            ref readonly var notice = ref notices[i];
            tracker.Show(notice.CategoryId, notice.DurationSeconds, notice.Payload);
        }
    }
}

/// <summary>Builder extensions for registering <see cref="BannerTracker"/> and its subsystem.</summary>
public static class BannerTrackerHostBuilderExtensions
{
    public static GameHostBuilder AddBannerTracker(this GameHostBuilder builder, int maxCategories = 16, int eventCapacity = 16)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var tracker = new BannerTracker(maxCategories);
        return builder
            .TryUseDefaultService(tracker)
            .ReserveEvents<BannerNoticeEvent>(eventCapacity)
            .TryAddSubsystem(new BannerTrackerSubsystem());
    }
}
