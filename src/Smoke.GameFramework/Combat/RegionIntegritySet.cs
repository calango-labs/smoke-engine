namespace Smoke.Combat;

/// <summary>Consumer-defined specification for a single localized region's integrity or accumulation state.</summary>
public readonly record struct RegionIntegritySpec(
    int RegionId,
    float MaxIntegrity,
    float Threshold = 0f,
    float RecoveryRatePerSecond = 0f,
    float RecoveryDelaySeconds = 0f,
    bool Enabled = true);

/// <summary>Exact state transition produced by applying an impact to a region.</summary>
public readonly record struct RegionImpactDelta(
    int RegionId,
    float PreviousValue,
    float CurrentValue,
    float AppliedAmount,
    bool CrossedThreshold,
    bool BecameDepleted,
    bool IsDepleted);

/// <summary>Exact state transition produced by recovering integrity on a region.</summary>
public readonly record struct RegionRecoveryDelta(
    int RegionId,
    float PreviousValue,
    float CurrentValue,
    float RecoveredAmount,
    bool ClearedThreshold,
    bool RecoveredFromDepletion);

/// <summary>
/// Opt-in, allocation-free (after construction) container for consumer-defined per-region integrity,
/// threshold transitions, depletion, and timed recovery. Imposes no anatomy, no automatic link to global
/// health, no damage multipliers, and no automatic death rules.
/// </summary>
public sealed class RegionIntegritySet
{
    private struct RegionSlot
    {
        public int RegionId;
        public float Current;
        public float Max;
        public float Threshold;
        public float RecoveryRatePerSecond;
        public float RecoveryDelaySeconds;
        public float RecoveryDelayRemaining;
        public bool Enabled;
        public bool ThresholdReached;
    }

    private readonly RegionSlot[] _slots;

    public RegionIntegritySet(ReadOnlySpan<RegionIntegritySpec> specs)
    {
        if (specs.IsEmpty)
            throw new ArgumentException("At least one region specification is required.", nameof(specs));

        _slots = new RegionSlot[specs.Length];
        for (var i = 0; i < specs.Length; i++)
        {
            ref readonly var spec = ref specs[i];
            if (!float.IsFinite(spec.MaxIntegrity) || spec.MaxIntegrity <= 0f)
                throw new ArgumentOutOfRangeException(nameof(specs), $"Region {spec.RegionId} requires a finite positive MaxIntegrity.");
            if (!float.IsFinite(spec.Threshold) || spec.Threshold < 0f || spec.Threshold > spec.MaxIntegrity)
                throw new ArgumentOutOfRangeException(nameof(specs), $"Region {spec.RegionId} threshold must lie in [0, MaxIntegrity].");
            if (!float.IsFinite(spec.RecoveryRatePerSecond) || spec.RecoveryRatePerSecond < 0f)
                throw new ArgumentOutOfRangeException(nameof(specs), $"Region {spec.RegionId} recovery rate must be finite and non-negative.");
            if (!float.IsFinite(spec.RecoveryDelaySeconds) || spec.RecoveryDelaySeconds < 0f)
                throw new ArgumentOutOfRangeException(nameof(specs), $"Region {spec.RegionId} recovery delay must be finite and non-negative.");

            for (var j = 0; j < i; j++)
            {
                if (_slots[j].RegionId == spec.RegionId)
                    throw new ArgumentException($"Duplicate RegionId {spec.RegionId}.", nameof(specs));
            }

            _slots[i] = new RegionSlot
            {
                RegionId = spec.RegionId,
                Current = spec.MaxIntegrity,
                Max = spec.MaxIntegrity,
                Threshold = spec.Threshold,
                RecoveryRatePerSecond = spec.RecoveryRatePerSecond,
                RecoveryDelaySeconds = spec.RecoveryDelaySeconds,
                RecoveryDelayRemaining = 0f,
                Enabled = spec.Enabled,
                ThresholdReached = spec.MaxIntegrity <= spec.Threshold
            };
        }
    }

    public int RegionCount => _slots.Length;

    /// <summary>
    /// Applies <paramref name="amount"/> of integrity loss to <paramref name="regionId"/>.
    /// Returns <c>false</c> when the region does not exist, is disabled, or <paramref name="amount"/> is non-finite or non-positive.
    /// </summary>
    public bool TryApplyImpact(int regionId, float amount, out RegionImpactDelta delta)
    {
        delta = default;
        if (!float.IsFinite(amount) || amount <= 0f)
            return false;

        var index = FindIndex(regionId);
        if (index < 0)
            return false;

        ref var slot = ref _slots[index];
        if (!slot.Enabled)
            return false;

        var prev = slot.Current;
        var next = MathF.Max(0f, prev - amount);
        var applied = prev - next;
        slot.Current = next;
        slot.RecoveryDelayRemaining = slot.RecoveryDelaySeconds;

        var crossedThreshold = false;
        if (!slot.ThresholdReached && next <= slot.Threshold)
        {
            slot.ThresholdReached = true;
            crossedThreshold = true;
        }

        var becameDepleted = prev > 0f && next == 0f;
        delta = new RegionImpactDelta(
            regionId,
            prev,
            next,
            applied,
            crossedThreshold,
            becameDepleted,
            next == 0f);
        return true;
    }

    /// <summary>Applies an explicit recovery amount to <paramref name="regionId"/>.</summary>
    public bool TryRecover(int regionId, float amount, out RegionRecoveryDelta delta)
    {
        delta = default;
        if (!float.IsFinite(amount) || amount <= 0f)
            return false;

        var index = FindIndex(regionId);
        if (index < 0)
            return false;

        ref var slot = ref _slots[index];
        if (!slot.Enabled)
            return false;

        var prev = slot.Current;
        var next = MathF.Min(slot.Max, prev + amount);
        var recovered = next - prev;
        slot.Current = next;

        var clearedThreshold = false;
        if (slot.ThresholdReached && next > slot.Threshold)
        {
            slot.ThresholdReached = false;
            clearedThreshold = true;
        }

        var recoveredFromDepletion = prev == 0f && next > 0f;
        delta = new RegionRecoveryDelta(
            regionId,
            prev,
            next,
            recovered,
            clearedThreshold,
            recoveredFromDepletion);
        return true;
    }

    /// <summary>Advances recovery delay timers and passive recovery for all enabled regions.</summary>
    public void StepRecovery(float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            return;

        for (var i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            if (!slot.Enabled || slot.RecoveryRatePerSecond <= 0f || slot.Current >= slot.Max)
                continue;

            var remainingDt = deltaSeconds;
            if (slot.RecoveryDelayRemaining > 0f)
            {
                if (remainingDt <= slot.RecoveryDelayRemaining)
                {
                    slot.RecoveryDelayRemaining -= remainingDt;
                    continue;
                }
                remainingDt -= slot.RecoveryDelayRemaining;
                slot.RecoveryDelayRemaining = 0f;
            }

            slot.Current = MathF.Min(slot.Max, slot.Current + slot.RecoveryRatePerSecond * remainingDt);
            if (slot.ThresholdReached && slot.Current > slot.Threshold)
                slot.ThresholdReached = false;
        }
    }

    /// <summary>Reads current and maximum integrity for <paramref name="regionId"/>.</summary>
    public bool TryGetIntegrity(int regionId, out float current, out float max)
    {
        var index = FindIndex(regionId);
        if (index >= 0)
        {
            current = _slots[index].Current;
            max = _slots[index].Max;
            return true;
        }
        current = 0f;
        max = 0f;
        return false;
    }

    /// <summary>Returns true if <paramref name="regionId"/> exists and is currently depleted.</summary>
    public bool IsDepleted(int regionId)
    {
        var index = FindIndex(regionId);
        return index >= 0 && _slots[index].Current == 0f;
    }

    /// <summary>Enables or disables a region without altering its stored integrity.</summary>
    public bool SetEnabled(int regionId, bool enabled)
    {
        var index = FindIndex(regionId);
        if (index < 0)
            return false;
        _slots[index].Enabled = enabled;
        return true;
    }

    /// <summary>Updates the maximum integrity of <paramref name="regionId"/>, optionally scaling its current value proportionally.</summary>
    public bool SetMaxIntegrity(int regionId, float maxIntegrity, bool scaleCurrent = false)
    {
        if (!float.IsFinite(maxIntegrity) || maxIntegrity <= 0f)
            throw new ArgumentOutOfRangeException(nameof(maxIntegrity), "MaxIntegrity must be finite and positive.");

        var index = FindIndex(regionId);
        if (index < 0)
            return false;

        ref var slot = ref _slots[index];
        var ratio = slot.Max > 0f ? slot.Current / slot.Max : 1f;
        slot.Max = maxIntegrity;
        slot.Threshold = MathF.Min(slot.Threshold, maxIntegrity);
        slot.Current = scaleCurrent
            ? Math.Clamp(maxIntegrity * ratio, 0f, maxIntegrity)
            : MathF.Min(slot.Current, maxIntegrity);
        slot.ThresholdReached = slot.Current <= slot.Threshold;
        return true;
    }

    /// <summary>Resets a single region to its full maximum integrity and clears threshold/delay state.</summary>
    public bool ResetRegion(int regionId)
    {
        var index = FindIndex(regionId);
        if (index < 0)
            return false;

        ref var slot = ref _slots[index];
        slot.Current = slot.Max;
        slot.RecoveryDelayRemaining = 0f;
        slot.ThresholdReached = slot.Current <= slot.Threshold;
        return true;
    }

    /// <summary>Resets all regions to their full maximum integrity and clears threshold/delay state.</summary>
    public void ResetAll()
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            slot.Current = slot.Max;
            slot.RecoveryDelayRemaining = 0f;
            slot.ThresholdReached = slot.Current <= slot.Threshold;
        }
    }

    private int FindIndex(int regionId)
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].RegionId == regionId)
                return i;
        }
        return -1;
    }
}
