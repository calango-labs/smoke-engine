namespace Smoke.Platform;

/// <summary>Moves a configurable input setting through sorted values.</summary>
public static class DiscreteInputValue
{
    public static float Step(ReadOnlySpan<float> steps, float current, int direction, float defaultValue, float tolerance)
    {
        var value = float.IsFinite(current) ? Math.Clamp(current, steps[0], steps[^1]) : defaultValue;
        if (direction > 0)
        {
            foreach (var step in steps)
            {
                if (step > value + tolerance)
                    return step;
            }
            return steps[^1];
        }

        if (direction < 0)
        {
            for (var i = steps.Length - 1; i >= 0; i--)
            {
                if (steps[i] < value - tolerance)
                    return steps[i];
            }
            return steps[0];
        }

        return value;
    }
}
