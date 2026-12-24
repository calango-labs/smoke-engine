using System.Numerics;

namespace Smoke.Characters;

/// <summary>Radial limits around a joint, expressed in the same space as the requested hand position.</summary>
public readonly record struct HandReach(Vector3 Center, float Minimum, float Maximum)
{
    internal Vector3 Project(Vector3 point, Vector3 fallback)
    {
        var delta = point - Center;
        var squared = delta.LengthSquared();
        if (squared > Maximum * Maximum)
            return Center + delta * (Maximum / MathF.Sqrt(squared));
        if (squared < Minimum * Minimum)
            return Center + (squared > 1e-12f ? delta / MathF.Sqrt(squared) : fallback) * Minimum;
        return point;
    }
}

public static class HeldObjectReach
{
    /// <summary>Best-effort rigid translation. Incompatible limits prioritize the main hand before blending and capping.</summary>
    public static Vector3 Fit(Vector3 requested, in HandReach main, in HandReach support,
        Vector3 supportFromMain, float supportWeight, float maxCorrection)
    {
        var relative = support with { Center = support.Center - supportFromMain };
        var target = requested;
        for (var i = 0; i < 4; i++)
        {
            target = relative.Project(target, -Vector3.UnitZ);
            target = main.Project(target, -Vector3.UnitZ);
        }
        var budget = new HandReach(requested, 0f, MathF.Max(0f, maxCorrection));
        return budget.Project(Vector3.Lerp(requested, target, Math.Clamp(supportWeight, 0f, 1f)), -Vector3.UnitZ);
    }
}
