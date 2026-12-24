namespace Smoke.World;

/// <summary>Common lifetime and coverage queries for temporary world areas.</summary>
public static class AreaEffect
{
    public static bool Advance(ref bool active, ref float remainingSeconds, float deltaSeconds)
    {
        if (!active)
            return false;

        remainingSeconds -= deltaSeconds;
        if (remainingSeconds <= 0f)
            active = false;
        return active;
    }
}
