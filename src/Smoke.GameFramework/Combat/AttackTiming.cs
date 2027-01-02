namespace Smoke.Combat;

/// <summary>Tracks the anticipation and recovery phases of an attack. Drive animation from each phase's remaining and total time.</summary>
public struct AttackTiming
{
    /// <summary>Whether the attack is still being anticipated.</summary>
    public readonly bool IsPreparing => WindupRemainingSeconds > 0f;
    /// <summary>Whether the attacker is still recovering.</summary>
    public readonly bool IsRecovering => RecoveryRemainingSeconds > 0f;

    /// <summary>Time left before the attack lands, or 0 when it is not being prepared.</summary>
    public float WindupRemainingSeconds { get; private set; }
    /// <summary>Length given to the last <see cref="Begin"/>. It is kept after the phase ends.</summary>
    public float WindupTotalSeconds { get; private set; }
    /// <summary>Time left in the recovery, or 0 when there is none.</summary>
    public float RecoveryRemainingSeconds { get; private set; }
    /// <summary>Length of the last recovery, including one started by <see cref="Interrupt"/>. It is kept after the phase ends.</summary>
    public float RecoveryTotalSeconds { get; private set; }

    /// <summary>Starts the anticipation phase.</summary>
    public void Begin(float seconds) => WindupRemainingSeconds = WindupTotalSeconds = seconds;

    /// <summary>Advances the anticipation. Returns true once it has ended.</summary>
    public bool AdvanceWindup(float seconds)
    {
        WindupRemainingSeconds = MathF.Max(0f, WindupRemainingSeconds - seconds);
        return !IsPreparing;
    }

    /// <summary>Starts the recovery phase.</summary>
    public void Recover(float seconds) => RecoveryRemainingSeconds = RecoveryTotalSeconds = seconds;

    /// <summary>Advances the recovery.</summary>
    public void AdvanceRecovery(float seconds) => RecoveryRemainingSeconds = MathF.Max(0f, RecoveryRemainingSeconds - seconds);

    /// <summary>Cancels an anticipation and starts the given recovery. Without one, advances the current recovery and returns false.</summary>
    public bool Interrupt(float deltaSeconds, float interruptedRecoverySeconds)
    {
        if (!IsPreparing)
        {
            AdvanceRecovery(deltaSeconds);
            return false;
        }

        WindupRemainingSeconds = 0f;
        Recover(interruptedRecoverySeconds);
        return true;
    }
}
