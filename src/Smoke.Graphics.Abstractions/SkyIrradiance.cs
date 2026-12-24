using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Diffuse sky lighting as nine spherical-harmonic coefficients, replacing the two-colour hemisphere ambient. The sky is a
/// radiance function of direction built from the atmosphere and the sun (sky dome above, ground bounce below, a warm band on
/// the horizon around the sun's azimuth, and a lobe toward the sun), projected on the first three SH bands and convolved with
/// the cosine lobe. A surface then reads the irradiance for its normal, so faces toward the sun and toward the opposite horizon
/// get different colours, which a hemisphere gradient cannot give.
/// </summary>
/// <remarks>
/// Coefficients are real SH in the order L00, L1-1 (y), L10 (z), L11 (x), L2-2 (xy), L2-1 (yz), L20 (3z²-1), L21 (xz), L22 (x²-y²),
/// on the world axes, already multiplied by the cosine-lobe factors (1, 2/3, 1/4) so <see cref="Evaluate"/> returns irradiance
/// divided by π: the colour a uniform sky of that colour would give. Allocation-free.
/// </remarks>
public static class SkyIrradiance
{
    /// <summary>Number of SH coefficients (bands 0 to 2).</summary>
    public const int CoefficientCount = 9;

    private const int Azimuths = 24;
    private const int Polars = 12;

    /// <summary>Fills <paramref name="coefficients"/> (nine entries) for the atmosphere and light.</summary>
    public static void Compute(ViewportAtmosphere atmosphere, in DirectionalLight light, Span<Vector3> coefficients)
    {
        if (coefficients.Length < CoefficientCount)
            throw new ArgumentException($"Nine coefficients are required, got {coefficients.Length}.", nameof(coefficients));

        coefficients[..CoefficientCount].Clear();
        var sun = light.DirectionToLight;
        var lowSun = 1f - Smooth(0.08f, 0.60f, sun.Y);
        var sunTint = light.Color * light.Intensity;
        var sunHorizontal = new Vector2(sun.X, sun.Z);
        var sunAzimuth = sunHorizontal.LengthSquared() > 1e-6f ? Vector2.Normalize(sunHorizontal) : Vector2.UnitX;

        Span<float> basis = stackalloc float[CoefficientCount];
        var weightSum = 0f;
        for (var p = 0; p < Polars; p++)
        {
            // Equal-area bands in cos(theta) keep the polar caps from being over-weighted.
            var cosTheta = 1f - 2f * (p + 0.5f) / Polars;
            var sinTheta = MathF.Sqrt(MathF.Max(1f - cosTheta * cosTheta, 0f));
            for (var a = 0; a < Azimuths; a++)
            {
                var phi = (a + 0.5f) / Azimuths * 2f * MathF.PI;
                var direction = new Vector3(sinTheta * MathF.Cos(phi), cosTheta, sinTheta * MathF.Sin(phi));
                var radiance = Radiance(atmosphere, direction, sun, sunTint, sunAzimuth, lowSun);
                Basis(direction, basis);
                for (var k = 0; k < CoefficientCount; k++)
                    coefficients[k] += radiance * basis[k];
                weightSum += 1f;
            }
        }

        // Every sample covers the same solid angle: 4π / (Polars * Azimuths).
        var solidAngle = 4f * MathF.PI / weightSum;
        for (var k = 0; k < CoefficientCount; k++)
            coefficients[k] *= solidAngle * CosineLobe(k);
    }

    /// <summary>Irradiance divided by π for a unit normal, from coefficients made by <see cref="Compute"/>. Never negative.</summary>
    public static Vector3 Evaluate(ReadOnlySpan<Vector3> coefficients, Vector3 normal)
    {
        Span<float> basis = stackalloc float[CoefficientCount];
        Basis(normal, basis);
        var sum = Vector3.Zero;
        for (var k = 0; k < CoefficientCount; k++)
            sum += coefficients[k] * basis[k];
        return Vector3.Max(sum, Vector3.Zero);
    }

    /// <summary>The sky's radiance toward a unit direction, in the same units as the atmosphere's ambient colours.</summary>
    public static Vector3 Radiance(ViewportAtmosphere atmosphere, Vector3 direction, Vector3 sun, Vector3 sunTint,
        Vector2 sunAzimuth, float lowSun)
    {
        var up = direction.Y;
        var sky = atmosphere.SkyAmbientColor;
        var ground = atmosphere.GroundAmbientColor;
        var nearHorizon = Vector3.Lerp(sky, atmosphere.HorizonColor, 0.35f);

        // Dome: tinted toward the horizon colour near the horizon, the ambient sky colour higher up, the ground bounce below.
        var dome = Vector3.Lerp(nearHorizon, sky, Smooth(0f, 0.55f, up));
        var radiance = Vector3.Lerp(dome, ground, Smooth(0f, -0.35f, up));

        // A warm band on the horizon on the sun's side, strongest with a low sun: this is what tints one face of a rock and
        // not the other at dawn and dusk.
        var horizontal = new Vector2(direction.X, direction.Z);
        var facing = horizontal.LengthSquared() > 1e-6f ? Vector2.Dot(Vector2.Normalize(horizontal), sunAzimuth) : 0f;
        var band = MathF.Exp(-up * up * 14f);
        radiance += atmosphere.HorizonColor * (0.34f * lowSun * band * MathF.Max(facing, 0f));

        // Forward scatter around the sun itself.
        var toSun = MathF.Max(Vector3.Dot(direction, sun), 0f);
        radiance += sunTint * (0.05f * toSun * toSun * toSun * Smooth(-0.1f, 0.2f, sun.Y));
        return radiance;
    }

    private static float CosineLobe(int coefficient) => coefficient switch
    {
        0 => 1f,
        < 4 => 2f / 3f,
        _ => 0.25f
    };

    private static void Basis(Vector3 n, Span<float> basis)
    {
        basis[0] = 0.282095f;
        basis[1] = 0.488603f * n.Y;
        basis[2] = 0.488603f * n.Z;
        basis[3] = 0.488603f * n.X;
        basis[4] = 1.092548f * n.X * n.Y;
        basis[5] = 1.092548f * n.Y * n.Z;
        basis[6] = 0.315392f * (3f * n.Z * n.Z - 1f);
        basis[7] = 1.092548f * n.X * n.Z;
        basis[8] = 0.546274f * (n.X * n.X - n.Y * n.Y);
    }

    private static float Smooth(float edge0, float edge1, float value)
    {
        var t = Math.Clamp((value - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
