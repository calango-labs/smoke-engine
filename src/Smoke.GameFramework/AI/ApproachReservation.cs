using System.Numerics;

namespace Smoke.AI;

/// <summary>Tests whether two planned approaches overlap near a common destination.</summary>
public static class ApproachReservation
{
    public static bool Overlaps(Vector3 first, Vector3 second, float clearance)
    {
        var x = first.X - second.X;
        var z = first.Z - second.Z;
        return x * x + z * z < clearance * clearance;
    }
}
