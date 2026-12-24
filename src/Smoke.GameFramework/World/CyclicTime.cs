namespace Smoke.World;

/// <summary>Wraps and advances a cyclic simulation value.</summary>
public static class CyclicTime
{
    public static float Wrap(float value, float period)
    {
        var wrapped = value % period;
        return wrapped < 0f ? wrapped + period : wrapped;
    }

    public static float Advance(float value, float deltaSeconds, float cycleSeconds, float period) =>
        Wrap(value + (deltaSeconds / cycleSeconds) * period, period);
}
