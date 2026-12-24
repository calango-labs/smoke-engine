using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Physics;

/// <summary>Continuous collision queries for axis-aligned boxes under linear displacement.</summary>
public static class BoxSweep
{
    /// <summary>Finds the first blocking contact between a moving box and a stationary obstacle.</summary>
    /// <remarks>
    /// A strict initial overlap reports a hit at fraction zero with a zero normal.
    /// A touching box may move away or along the obstacle. A path that would enter the obstacle
    /// reports its entry face, including at the start or end of the sweep. A path that only grazes
    /// the obstacle does not block. Simultaneous entry faces prefer X, then Y, then Z.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// A box has zero volume or a component of <paramref name="displacement"/> is nonfinite.
    /// </exception>
    public static bool TryHit(BoundingBox3 moving, Vector3 displacement, BoundingBox3 obstacle, out BoxSweepHit hit)
    {
        ValidateVolume(moving, nameof(moving));
        ValidateVolume(obstacle, nameof(obstacle));
        if (!float.IsFinite(displacement.X) || !float.IsFinite(displacement.Y) || !float.IsFinite(displacement.Z))
            throw new ArgumentException("Displacement must be finite.", nameof(displacement));

        hit = default;
        var entry = double.NegativeInfinity;
        var exit = double.PositiveInfinity;
        var normal = Vector3.Zero;

        for (var axis = 0; axis < 3; axis++)
        {
            var axisDisplacement = displacement[axis];
            if (axisDisplacement == 0)
            {
                if (moving.Max[axis] <= obstacle.Min[axis] || moving.Min[axis] >= obstacle.Max[axis])
                    return false;
                continue;
            }

            // A double face difference stays finite even for opposite float extrema.
            var axisEntry = ((double)obstacle.Min[axis] - moving.Max[axis]) / axisDisplacement;
            var axisExit = ((double)obstacle.Max[axis] - moving.Min[axis]) / axisDisplacement;
            if (axisDisplacement < 0)
                (axisEntry, axisExit) = (axisExit, axisEntry);

            if (axisEntry > entry)
            {
                entry = axisEntry;
                normal = Vector3.Zero;
                normal[axis] = axisDisplacement > 0 ? -1 : 1;
            }

            exit = Math.Min(exit, axisExit);
        }

        // The box interiors overlap on the open interval (entry, exit).
        if (entry >= exit || exit <= 0 || entry > 1)
            return false;

        hit = entry < 0
            ? new BoxSweepHit(0, Vector3.Zero, StartsOverlapping: true)
            : new BoxSweepHit((float)Math.Max(0, entry), normal, StartsOverlapping: false);
        return true;
    }

    private static void ValidateVolume(BoundingBox3 box, string parameterName)
    {
        if (box.Min.X >= box.Max.X || box.Min.Y >= box.Max.Y || box.Min.Z >= box.Max.Z)
            throw new ArgumentException("A sweep box must have positive volume.", parameterName);
    }
}
