namespace Smoke.Combat;

/// <summary>Tracks the anticipation and recovery phases of an attack.</summary>
public struct AttackTiming
{
    private float _windup;
    private float _recovery;

    public readonly bool IsPreparing => _windup > 0f;
    public readonly bool IsRecovering => _recovery > 0f;

    public void Begin(float seconds) => _windup = seconds;

    public bool AdvanceWindup(float seconds)
    {
        _windup = MathF.Max(0f, _windup - seconds);
        return !IsPreparing;
    }

    public void Recover(float seconds) => _recovery = seconds;

    public void AdvanceRecovery(float seconds) => _recovery = MathF.Max(0f, _recovery - seconds);

    public bool Interrupt(float deltaSeconds, float interruptedRecoverySeconds)
    {
        if (!IsPreparing)
        {
            AdvanceRecovery(deltaSeconds);
            return false;
        }

        _windup = 0f;
        Recover(interruptedRecoverySeconds);
        return true;
    }
}
