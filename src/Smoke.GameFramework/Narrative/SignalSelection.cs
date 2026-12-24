namespace Smoke.Narrative;

/// <summary>Resolves the first authored signal in range and the distance to the nearest signal when none match.</summary>
public static class SignalSelection
{
    public static int Find<TSignal>(ReadOnlySpan<TSignal> signals, float value, float tolerance,
        Func<TSignal, float> frequency, out float distance)
    {
        distance = float.PositiveInfinity;
        for (var i = 0; i < signals.Length; i++)
        {
            var gap = MathF.Abs(value - frequency(signals[i]));
            if (gap <= tolerance)
            {
                distance = gap;
                return i;
            }

            distance = MathF.Min(distance, gap);
        }

        return -1;
    }
}
