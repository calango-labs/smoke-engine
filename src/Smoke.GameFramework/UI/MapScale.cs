namespace Smoke.UI;

/// <summary>Chooses the largest configured scale length that fits the available width.</summary>
public static class MapScale
{
    public static int SelectMeters(float width, float pixelsPerMeter, ReadOnlySpan<int> ascendingDistances)
    {
        var available = width / pixelsPerMeter;
        for (var i = ascendingDistances.Length - 1; i > 0; i--)
            if (available >= ascendingDistances[i])
                return ascendingDistances[i];
        return ascendingDistances[0];
    }
}
