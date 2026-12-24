namespace Smoke.AI;

/// <summary>Accumulates proximity and pressure indicators for the caller's defense policy.</summary>
public struct ThreatSummary
{
    private float _nearestDistanceSquared;
    private int _nearestIndex;

    public int Count { get; private set; }
    public int PressingCount { get; private set; }
    public bool HasHeavyThreat { get; private set; }
    public readonly int NearestIndex => Count == 0 ? -1 : _nearestIndex;

    public void Observe(int index, float distanceSquared, float scanRadiusSquared, float pressRadiusSquared, bool isHeavy)
    {
        if (distanceSquared > scanRadiusSquared)
            return;

        if (distanceSquared < (Count == 0 || _nearestIndex < 0 ? float.MaxValue : _nearestDistanceSquared))
        {
            _nearestDistanceSquared = distanceSquared;
            _nearestIndex = index;
        }
        else if (Count == 0)
        {
            _nearestIndex = -1;
        }

        Count++;
        if (distanceSquared <= pressRadiusSquared)
            PressingCount++;
        HasHeavyThreat |= isHeavy;
    }
}
