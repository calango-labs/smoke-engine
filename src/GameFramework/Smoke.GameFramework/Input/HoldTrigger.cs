namespace Smoke.GameFramework.Input;

/// <summary>Triggers once per continuous hold that reaches the supplied duration.</summary>
public struct HoldTrigger
{
    private bool _fired;
    public float ElapsedSeconds { get; private set; }

    public bool Update(bool held, float deltaSeconds, float thresholdSeconds)
    {
        if (!held)
        {
            this = default;
            return false;
        }

        if (_fired)
            return false;

        ElapsedSeconds += deltaSeconds;
        _fired = ElapsedSeconds >= thresholdSeconds;
        return _fired;
    }
}
