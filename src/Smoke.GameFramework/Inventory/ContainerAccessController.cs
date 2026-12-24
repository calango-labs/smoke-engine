using Smoke.Extensions;

namespace Smoke.Inventory;

/// <summary>Physical storage tier governing draw speed, movement penalties, and sprint allowance.</summary>
public enum InventoryContainerTier : byte
{
    None = 0,
    BodyHolster = 1,
    Backpack = 2
}

/// <summary>Lifecycle phase of an active container access transition.</summary>
public enum ContainerAccessPhase : byte
{
    Idle = 0,
    Reaching = 1,
    Completed = 2,
    Cancelled = 3
}

/// <summary>Immutable ergonomic timing and vulnerability profile for accessing a container tier.</summary>
public readonly struct ContainerAccessProfile
{
    public ContainerAccessProfile(
        InventoryContainerTier tier,
        float accessDurationSeconds,
        bool allowsSprint,
        bool requiresDisarm,
        float movementSpeedScale)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(accessDurationSeconds);
        ArgumentOutOfRangeException.ThrowIfNotInRange(movementSpeedScale, 0f, 1f);

        Tier = tier;
        AccessDurationSeconds = accessDurationSeconds;
        AllowsSprint = allowsSprint;
        RequiresDisarm = requiresDisarm;
        MovementSpeedScale = movementSpeedScale;
    }

    public InventoryContainerTier Tier { get; }
    public float AccessDurationSeconds { get; }
    public bool AllowsSprint { get; }
    public bool RequiresDisarm { get; }
    public float MovementSpeedScale { get; }

    /// <summary>Immediate body holster/pocket access (0.20–0.50 s) usable while sprinting without disarming.</summary>
    public static ContainerAccessProfile BodyHolsterQuick(float durationSeconds = 0.30f)
    {
        ArgumentOutOfRangeException.ThrowIfNotInRange(durationSeconds, 0.20f, 0.50f);
        return new ContainerAccessProfile(
            InventoryContainerTier.BodyHolster,
            durationSeconds,
            allowsSprint: true,
            requiresDisarm: false,
            movementSpeedScale: 1.0f);
    }

    /// <summary>Full disarm and backpack-opening transition (1.80–2.50 s) causing spatial vulnerability.</summary>
    public static ContainerAccessProfile BackpackRummage(float durationSeconds = 2.10f, float movementSpeedScale = 0.35f)
    {
        ArgumentOutOfRangeException.ThrowIfNotInRange(durationSeconds, 1.80f, 2.50f);
        return new ContainerAccessProfile(
            InventoryContainerTier.Backpack,
            durationSeconds,
            allowsSprint: false,
            requiresDisarm: true,
            movementSpeedScale: movementSpeedScale);
    }
}

/// <summary>Zero-allocation snapshot of an ongoing, completed, or cancelled container access transition.</summary>
public readonly struct ContainerAccessState
{
    public ContainerAccessState(
        bool isActive,
        ContainerAccessPhase phase,
        InventoryContainerTier tier,
        int actionTag,
        float elapsedSeconds,
        float durationSeconds,
        bool allowsSprint,
        bool requiresDisarm,
        float movementSpeedScale)
    {
        IsActive = isActive;
        Phase = phase;
        Tier = tier;
        ActionTag = actionTag;
        ElapsedSeconds = elapsedSeconds;
        DurationSeconds = durationSeconds;
        AllowsSprint = allowsSprint;
        RequiresDisarm = requiresDisarm;
        MovementSpeedScale = movementSpeedScale;
    }

    public bool IsActive { get; }
    public ContainerAccessPhase Phase { get; }
    public InventoryContainerTier Tier { get; }
    public int ActionTag { get; }
    public float ElapsedSeconds { get; }
    public float DurationSeconds { get; }
    public bool AllowsSprint { get; }
    public bool RequiresDisarm { get; }
    public float MovementSpeedScale { get; }

    public float Progress01 => DurationSeconds > 0f ? Math.Clamp(ElapsedSeconds / DurationSeconds, 0f, 1f) : 1f;
    public bool IsSpatiallyVulnerable => IsActive && RequiresDisarm;

    public static ContainerAccessState Idle => default;
}

/// <summary>
/// Allocation-free state machine governing timed container reach transitions (fast body holsters vs. vulnerable backpack access).
/// </summary>
public struct ContainerAccessController
{
    private ContainerAccessProfile _profile;
    private float _elapsed;
    private int _actionTag;
    private bool _active;

    public readonly bool IsActive => _active;

    public readonly ContainerAccessState CurrentState => _active
        ? new ContainerAccessState(
            isActive: true,
            ContainerAccessPhase.Reaching,
            _profile.Tier,
            _actionTag,
            _elapsed,
            _profile.AccessDurationSeconds,
            _profile.AllowsSprint,
            _profile.RequiresDisarm,
            _profile.MovementSpeedScale)
        : ContainerAccessState.Idle;

    public bool TryBegin(in ContainerAccessProfile profile, int actionTag, bool isSprinting)
    {
        if (_active || profile.Tier == InventoryContainerTier.None)
            return false;
        if (isSprinting && !profile.AllowsSprint)
            return false;

        _profile = profile;
        _actionTag = actionTag;
        _elapsed = 0f;
        _active = true;
        return true;
    }

    public ContainerAccessState Step(
        float deltaSeconds,
        bool isSprinting,
        bool interrupted,
        out bool completed,
        out int completedActionTag)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        if (!_active)
        {
            completed = false;
            completedActionTag = 0;
            return ContainerAccessState.Idle;
        }

        if (interrupted || (isSprinting && !_profile.AllowsSprint))
        {
            var cancelled = new ContainerAccessState(
                isActive: false,
                ContainerAccessPhase.Cancelled,
                _profile.Tier,
                _actionTag,
                _elapsed,
                _profile.AccessDurationSeconds,
                _profile.AllowsSprint,
                _profile.RequiresDisarm,
                1.0f);
            Cancel();
            completed = false;
            completedActionTag = 0;
            return cancelled;
        }

        _elapsed += deltaSeconds;
        if (_elapsed >= _profile.AccessDurationSeconds)
        {
            var tag = _actionTag;
            var finished = new ContainerAccessState(
                isActive: false,
                ContainerAccessPhase.Completed,
                _profile.Tier,
                tag,
                _profile.AccessDurationSeconds,
                _profile.AccessDurationSeconds,
                _profile.AllowsSprint,
                _profile.RequiresDisarm,
                1.0f);
            Cancel();
            completed = true;
            completedActionTag = tag;
            return finished;
        }

        completed = false;
        completedActionTag = 0;
        return CurrentState;
    }

    public void Cancel()
    {
        _active = false;
        _elapsed = 0f;
        _actionTag = 0;
        _profile = default;
    }
}
