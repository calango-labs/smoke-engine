using System.Numerics;

namespace Smoke.Combat;

/// <summary>Samples a gameplay trajectory under constant vertical acceleration.</summary>
public static class ParabolicArc
{
    /// <summary>Evaluates the exact closed-form parabolic position at flight time <paramref name="timeSeconds"/>.</summary>
    public static Vector3 Sample(Vector3 throwOrigin, Vector3 initialVelocity, float timeSeconds, float gravity) =>
        throwOrigin + initialVelocity * timeSeconds + new Vector3(0f, -0.5f * gravity * timeSeconds * timeSeconds, 0f);

    /// <summary>
    /// Solves the exact quadratic flight time until the projectile descends to <paramref name="groundY"/>
    /// (<c>y0 + vy·t - 0.5·g·t² = groundY</c>).
    /// </summary>
    public static float TimeToHeight(float originY, float verticalVelocity, float groundY, float gravity)
    {
        var deltaH = originY - groundY;
        var discriminant = verticalVelocity * verticalVelocity + 2f * gravity * deltaH;
        if (discriminant <= 0f)
            return MathF.Max(0f, verticalVelocity / gravity);

        var t = (verticalVelocity + MathF.Sqrt(discriminant)) / gravity;
        return MathF.Max(0f, t);
    }
}
