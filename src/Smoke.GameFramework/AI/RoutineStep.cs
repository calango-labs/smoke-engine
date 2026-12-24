using System.Numerics;

namespace Smoke.AI;

/// <summary>A timed activity and its destination in a recurring agent routine.</summary>
public readonly record struct RoutineStep<TActivity>(TActivity Activity, Vector3 Destination, float DurationSeconds)
    where TActivity : struct, Enum
{
    public void Apply(ref TActivity activity, ref Vector3 destination, ref float remainingSeconds)
    {
        activity = Activity;
        destination = Destination;
        remainingSeconds = DurationSeconds;
    }
}
