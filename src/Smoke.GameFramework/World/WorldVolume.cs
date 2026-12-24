using System.Numerics;

namespace Smoke.World;

/// <summary>Axis-aligned authored volume with optional downward reach.</summary>
public static class WorldVolume
{
    public static bool Contains(Vector3 center, Vector3 size, Vector3 point, float reachBelow = 0f)
    {
        var half = size * 0.5f;
        return MathF.Abs(point.X - center.X) <= half.X &&
               MathF.Abs(point.Z - center.Z) <= half.Z &&
               point.Y >= center.Y - half.Y - reachBelow &&
               point.Y <= center.Y + half.Y;
    }
}
