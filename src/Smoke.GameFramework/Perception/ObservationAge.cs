namespace Smoke.Perception;

/// <summary>Queries tick-based observation freshness without unsigned underflow.</summary>
public static class ObservationAge
{
    public static bool IsExpired(uint observationTick, uint currentTick, uint lifetimeTicks) =>
        currentTick > observationTick && currentTick - observationTick > lifetimeTicks;

    public static bool IsContinuous(uint previousTick, uint nextTick, uint continuityTicks) =>
        nextTick >= previousTick && nextTick - previousTick <= continuityTicks;
}
