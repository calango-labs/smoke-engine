namespace Smoke.Animation;

/// <summary>
/// Allocation-free (after construction) per-slot temporal envelope controller for physical influence weights in [0, 1].
/// Supports independent attack, hold, release, smooth fade, interruption, and re-triggering without coupling visual
/// blend weights, motor strength, or dynamic body mode.
/// </summary>
public sealed class PhysicalInfluenceTrack
{
    private enum Phase : byte
    {
        Idle = 0,
        Attack = 1,
        Hold = 2,
        Release = 3,
        FadeTo = 4
    }

    private struct Slot
    {
        public Phase Phase;
        public float StartWeight;
        public float PeakWeight;
        public float EndWeight;
        public float AttackSeconds;
        public float HoldSeconds;
        public float ReleaseSeconds;
        public float Elapsed;
    }

    private readonly Slot[] _slots;
    private readonly float[] _weights;

    public PhysicalInfluenceTrack(int slotCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotCount);
        _slots = new Slot[slotCount];
        _weights = new float[slotCount];
    }

    public int SlotCount => _weights.Length;
    public ReadOnlySpan<float> Weights => _weights;

    /// <summary>True when any slot has a non-zero weight or an active envelope transition.</summary>
    public bool HasActiveWeights
    {
        get
        {
            for (var i = 0; i < _weights.Length; i++)
                if (_weights[i] > 0f || _slots[i].Phase != Phase.Idle)
                    return true;
            return false;
        }
    }

    /// <summary>Triggers an attack-hold-release influence envelope on <paramref name="slot"/> starting from its current weight.</summary>
    public void Trigger(int slot, float peakWeight, float attackSeconds, float holdSeconds, float releaseSeconds)
    {
        ValidateSlot(slot);
        ValidateNormalized(peakWeight, nameof(peakWeight));
        ValidateNonNegative(attackSeconds, nameof(attackSeconds));
        ValidateNonNegative(holdSeconds, nameof(holdSeconds));
        ValidateNonNegative(releaseSeconds, nameof(releaseSeconds));

        var current = _weights[slot];
        ref var s = ref _slots[slot];
        s.StartWeight = current;
        s.PeakWeight = peakWeight;
        s.EndWeight = 0f;
        s.AttackSeconds = attackSeconds;
        s.HoldSeconds = holdSeconds;
        s.ReleaseSeconds = releaseSeconds;
        s.Elapsed = 0f;

        if (attackSeconds > 0f)
        {
            s.Phase = Phase.Attack;
        }
        else if (holdSeconds > 0f)
        {
            _weights[slot] = peakWeight;
            s.Phase = Phase.Hold;
        }
        else if (releaseSeconds > 0f)
        {
            _weights[slot] = peakWeight;
            s.Phase = Phase.Release;
        }
        else
        {
            _weights[slot] = 0f;
            s.Phase = Phase.Idle;
        }
    }

    /// <summary>Smoothly fades <paramref name="slot"/> from its current weight to <paramref name="targetWeight"/> over <paramref name="durationSeconds"/>.</summary>
    public void BeginFadeTo(int slot, float targetWeight, float durationSeconds)
    {
        ValidateSlot(slot);
        ValidateNormalized(targetWeight, nameof(targetWeight));
        ValidateNonNegative(durationSeconds, nameof(durationSeconds));

        ref var s = ref _slots[slot];
        if (durationSeconds <= 0f)
        {
            _weights[slot] = targetWeight;
            s = default;
            return;
        }

        s = new Slot
        {
            Phase = Phase.FadeTo,
            StartWeight = _weights[slot],
            EndWeight = targetWeight,
            AttackSeconds = durationSeconds,
            Elapsed = 0f
        };
    }

    /// <summary>Immediately sets <paramref name="slot"/> to <paramref name="weight"/> and cancels any running envelope.</summary>
    public void SetImmediate(int slot, float weight)
    {
        ValidateSlot(slot);
        ValidateNormalized(weight, nameof(weight));
        _weights[slot] = weight;
        _slots[slot] = default;
    }

    /// <summary>Cancels any running envelope on <paramref name="slot"/> while preserving its current weight.</summary>
    public void Interrupt(int slot)
    {
        ValidateSlot(slot);
        _slots[slot] = default;
    }

    /// <summary>Resets all slots to zero weight and idle phase.</summary>
    public void Reset()
    {
        Array.Clear(_slots);
        Array.Clear(_weights);
    }

    /// <summary>Advances all active slot envelopes by <paramref name="deltaSeconds"/> (handles multi-phase steps cleanly).</summary>
    public void Step(float deltaSeconds)
    {
        ValidateNonNegative(deltaSeconds, nameof(deltaSeconds));
        if (deltaSeconds == 0f)
            return;

        for (var i = 0; i < _slots.Length; i++)
        {
            ref var s = ref _slots[i];
            if (s.Phase == Phase.Idle)
                continue;

            var remaining = deltaSeconds;
            while (remaining > 0f && s.Phase != Phase.Idle)
            {
                switch (s.Phase)
                {
                    case Phase.Attack:
                    {
                        var needed = s.AttackSeconds - s.Elapsed;
                        if (remaining < needed)
                        {
                            s.Elapsed += remaining;
                            var t = SmoothStep(s.Elapsed / s.AttackSeconds);
                            _weights[i] = s.StartWeight + (s.PeakWeight - s.StartWeight) * t;
                            remaining = 0f;
                        }
                        else
                        {
                            remaining -= needed;
                            _weights[i] = s.PeakWeight;
                            s.Elapsed = 0f;
                            s.Phase = s.HoldSeconds > 0f ? Phase.Hold : s.ReleaseSeconds > 0f ? Phase.Release : Phase.Idle;
                            if (s.Phase == Phase.Idle)
                                _weights[i] = 0f;
                        }
                        break;
                    }
                    case Phase.Hold:
                    {
                        var needed = s.HoldSeconds - s.Elapsed;
                        if (remaining < needed)
                        {
                            s.Elapsed += remaining;
                            _weights[i] = s.PeakWeight;
                            remaining = 0f;
                        }
                        else
                        {
                            remaining -= needed;
                            s.Elapsed = 0f;
                            s.Phase = s.ReleaseSeconds > 0f ? Phase.Release : Phase.Idle;
                            if (s.Phase == Phase.Idle)
                                _weights[i] = 0f;
                        }
                        break;
                    }
                    case Phase.Release:
                    {
                        var needed = s.ReleaseSeconds - s.Elapsed;
                        if (remaining < needed)
                        {
                            s.Elapsed += remaining;
                            var t = SmoothStep(s.Elapsed / s.ReleaseSeconds);
                            _weights[i] = s.PeakWeight * (1f - t);
                            remaining = 0f;
                        }
                        else
                        {
                            remaining -= needed;
                            _weights[i] = 0f;
                            s = default;
                        }
                        break;
                    }
                    case Phase.FadeTo:
                    {
                        var needed = s.AttackSeconds - s.Elapsed;
                        if (remaining < needed)
                        {
                            s.Elapsed += remaining;
                            var t = SmoothStep(s.Elapsed / s.AttackSeconds);
                            _weights[i] = s.StartWeight + (s.EndWeight - s.StartWeight) * t;
                            remaining = 0f;
                        }
                        else
                        {
                            remaining -= needed;
                            _weights[i] = s.EndWeight;
                            s = default;
                        }
                        break;
                    }
                }
            }
        }
    }

    private void ValidateSlot(int slot)
    {
        if ((uint)slot >= (uint)_weights.Length)
            throw new ArgumentOutOfRangeException(nameof(slot));
    }

    private static void ValidateNormalized(float value, string paramName)
    {
        if (!float.IsFinite(value) || value < 0f || value > 1f)
            throw new ArgumentOutOfRangeException(paramName, "Value must be finite and in [0, 1].");
    }

    private static void ValidateNonNegative(float value, string paramName)
    {
        if (!float.IsFinite(value) || value < 0f)
            throw new ArgumentOutOfRangeException(paramName, "Value must be finite and non-negative.");
    }

    private static float SmoothStep(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
