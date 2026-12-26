namespace Smoke.Combat;

public enum DischargeResult : byte
{
    Fired,
    Empty,
    Jammed,
    Busy,
    Broken
}

/// <summary>Magazine, condition and timed actions for a weapon with a finite ammunition supply.</summary>
public struct FirearmCycle(byte capacity, byte rounds, float condition, bool jammed = false,
    float reloadSeconds = 0f, float clearJamSeconds = 0f, uint attempts = 0)
{
    private float _shellDuration;

    public readonly byte Capacity = capacity;
    public byte Rounds { get; private set; } = Math.Min(rounds, capacity);
    public float Condition { get; private set; } = condition;
    public bool IsJammed { get; private set; } = jammed;
    public float ReloadSeconds { get; private set; } = reloadSeconds;
    public float ClearJamSeconds { get; private set; } = clearJamSeconds;
    public uint Attempts { get; private set; } = attempts;
    public readonly bool IsBusy => ReloadSeconds > 0f || ClearJamSeconds > 0f;
    public readonly bool IsShellByShellReload => _shellDuration > 0f && ReloadSeconds > 0f;

    public bool TryStartReload(float duration, int availableRounds, bool shellByShell = false)
    {
        if (IsBusy || IsJammed || Rounds >= Capacity || availableRounds <= 0 ||
            !float.IsFinite(duration) || duration <= 0f)
            return false;

        if (shellByShell)
        {
            var perShell = Math.Clamp(duration / MathF.Max(1, Capacity), 0.20f, 0.85f);
            _shellDuration = perShell;
            ReloadSeconds = perShell;
        }
        else
        {
            _shellDuration = 0f;
            ReloadSeconds = duration;
        }

        return true;
    }

    public bool TryStartClearingJam(float duration)
    {
        if (IsBusy || !IsJammed || Condition <= 0f || !float.IsFinite(duration) || duration <= 0f)
            return false;

        ClearJamSeconds = duration;
        return true;
    }

    /// <summary>Returns the number of rounds requested from external storage when a reload (or shell) completes.</summary>
    public int Step(float seconds)
    {
        if (!float.IsFinite(seconds) || seconds <= 0f)
            return 0;
        if (ClearJamSeconds > 0f)
        {
            ClearJamSeconds = MathF.Max(0f, ClearJamSeconds - seconds);
            if (ClearJamSeconds == 0f)
                IsJammed = false;
        }
        if (ReloadSeconds <= 0f)
            return 0;

        ReloadSeconds = MathF.Max(0f, ReloadSeconds - seconds);
        if (ReloadSeconds > 0f)
            return 0;

        return _shellDuration > 0f ? 1 : Capacity - Rounds;
    }

    public void Load(int suppliedRounds) => Load(suppliedRounds, 0);

    public void Load(int suppliedRounds, int remainingReserveAfterLoad)
    {
        var clamped = Math.Clamp(suppliedRounds, 0, Capacity - Rounds);
        Rounds = (byte)(Rounds + clamped);
        if (_shellDuration > 0f)
        {
            if (clamped > 0 && Rounds < Capacity && remainingReserveAfterLoad > 0)
                ReloadSeconds = _shellDuration;
            else
                _shellDuration = 0f;
        }
    }

    /// <summary>Interrupts a shell-by-shell reload early when at least one shell is chambered.</summary>
    public bool TryCancelReload()
    {
        if (!IsShellByShellReload || Rounds == 0)
            return false;

        ReloadSeconds = 0f;
        _shellDuration = 0f;
        return true;
    }

    public DischargeResult TryDischarge(float wear, bool jamOnAttempt)
    {
        if (IsBusy)
            return DischargeResult.Busy;
        if (IsJammed)
            return DischargeResult.Jammed;
        if (Rounds == 0)
            return DischargeResult.Empty;
        if (Condition <= 0f)
        {
            IsJammed = true;
            return DischargeResult.Broken;
        }

        Attempts++;
        if (jamOnAttempt)
        {
            IsJammed = true;
            return DischargeResult.Jammed;
        }

        Rounds--;
        Condition = MathF.Max(0f, Condition - wear);
        IsJammed = Condition <= 0f;
        return DischargeResult.Fired;
    }

    public void Repair(float amount)
    {
        Condition = Math.Clamp(Condition + amount, 0f, 1f);
        IsJammed = false;
        ClearJamSeconds = 0f;
    }
}
