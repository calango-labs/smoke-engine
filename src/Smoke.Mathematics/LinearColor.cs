using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Mathematics;

/// <summary>
/// Portable linear RGB / RGBA color value and color-science conversions (sRGB transfer function, Kelvin correlated
/// color temperature, and perceptual Oklab interpolation) for shaders, lighting presets, and materials.
/// </summary>
public readonly record struct LinearColor
{
    public static LinearColor Black => new(0f, 0f, 0f, 1f);
    public static LinearColor White => new(1f, 1f, 1f, 1f);

    public float R { get; }
    public float G { get; }
    public float B { get; }
    public float A { get; }

    public LinearColor(float r, float g, float b, float a = 1f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(r);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(g);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(b);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(a);

        R = r;
        G = g;
        B = b;
        A = a;
    }

    public LinearColor(Vector3 rgb, float a = 1f)
        : this(rgb.X, rgb.Y, rgb.Z, a)
    {
    }

    public Vector3 ToVector3() => new(R, G, B);
    public Vector4 ToVector4() => new(R, G, B, A);

    /// <summary>Clamps RGB components to [0, 1] for bounded SDR contracts.</summary>
    public LinearColor Clamp01() =>
        new(Math.Clamp(R, 0f, 1f), Math.Clamp(G, 0f, 1f), Math.Clamp(B, 0f, 1f), Math.Clamp(A, 0f, 1f));

    /// <summary>Converts an 8-bit sRGB color (0..255 per channel) to linear RGB using the exact IEC 61966-2-1 transfer function.</summary>
    public static LinearColor FromSrgb8(byte r, byte g, byte b, byte a = 255) =>
        new(SrgbToLinear(r / 255f), SrgbToLinear(g / 255f), SrgbToLinear(b / 255f), a / 255f);

    /// <summary>Converts a normalized sRGB color in [0, 1] to linear RGB using the exact IEC 61966-2-1 transfer function.</summary>
    public static LinearColor FromSrgb(float r, float g, float b, float a = 1f)
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(r);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(g);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(b);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(a);

        return new(SrgbToLinear(r), SrgbToLinear(g), SrgbToLinear(b), a);
    }

    /// <summary>Converts a 24-bit sRGB hex value (0xRRGGBB) to linear RGB.</summary>
    public static LinearColor FromSrgbHex(uint rgbHex, float alpha = 1f)
    {
        if (rgbHex > 0xFFFFFFu)
            throw new ArgumentOutOfRangeException(nameof(rgbHex), "Expected a 24-bit 0xRRGGBB value.");
        var r = (byte)((rgbHex >> 16) & 0xFF);
        var g = (byte)((rgbHex >> 8) & 0xFF);
        var b = (byte)(rgbHex & 0xFF);
        return new(SrgbToLinear(r / 255f), SrgbToLinear(g / 255f), SrgbToLinear(b / 255f), alpha);
    }

    /// <summary>Converts this linear color to normalized sRGB [0, 1] using the exact IEC 61966-2-1 transfer function.</summary>
    public Vector4 ToSrgb() =>
        new(LinearToSrgb(R), LinearToSrgb(G), LinearToSrgb(B), A);

    /// <summary>
    /// Computes a linear RGB light color from a correlated color temperature in Kelvin (1000 K to 40000 K),
    /// useful for physically grounded sunlight, golden hour, overcast sky, and artificial beacons.
    /// </summary>
    public static LinearColor FromKelvin(float kelvin)
    {
        ArgumentOutOfRangeException.ThrowIfNotInRange(kelvin, 1000f, 40000f);

        var temp = kelvin / 100f;
        float r, g, b;
        if (temp <= 66f)
        {
            r = 1f;
            g = Math.Clamp((99.4708025861f * MathF.Log(temp) - 161.1195681661f) / 255f, 0f, 1f);
            b = temp <= 19f
                ? 0f
                : Math.Clamp((138.5177312231f * MathF.Log(temp - 10f) - 305.0447927307f) / 255f, 0f, 1f);
        }
        else
        {
            r = Math.Clamp(329.698727446f * MathF.Pow(temp - 60f, -0.1332047592f) / 255f, 0f, 1f);
            g = Math.Clamp(288.1221695283f * MathF.Pow(temp - 60f, -0.0755148492f) / 255f, 0f, 1f);
            b = 1f;
        }
        return FromSrgb(r, g, b);
    }

    /// <summary>
    /// Interpolates between two linear colors in Björn Ottosson's perceptual Oklab color space, avoiding the muddy
    /// grey midpoint of direct RGB lerping during time-of-day and horizon transitions.
    /// </summary>
    public static LinearColor LerpOklab(LinearColor from, LinearColor to, float t)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(t);
        var clamped = Math.Clamp(t, 0f, 1f);
        var labA = LinearToOklab(from.ToVector3());
        var labB = LinearToOklab(to.ToVector3());
        var lab = Vector3.Lerp(labA, labB, clamped);
        var rgb = OklabToLinear(lab);
        return new LinearColor(
            MathF.Max(0f, rgb.X),
            MathF.Max(0f, rgb.Y),
            MathF.Max(0f, rgb.Z),
            float.Lerp(from.A, to.A, clamped));
    }

    public static float SrgbToLinear(float srgb)
    {
        var c = Math.Clamp(srgb, 0f, 1f);
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    public static float LinearToSrgb(float linear)
    {
        var c = Math.Clamp(linear, 0f, 1f);
        return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
    }

    private static Vector3 LinearToOklab(Vector3 c)
    {
        var l = MathF.Cbrt(0.4122214708f * c.X + 0.5363325363f * c.Y + 0.0514459929f * c.Z);
        var m = MathF.Cbrt(0.2119034982f * c.X + 0.6806995451f * c.Y + 0.1073969566f * c.Z);
        var s = MathF.Cbrt(0.0883024619f * c.X + 0.2817188376f * c.Y + 0.6299787005f * c.Z);
        return new Vector3(
            0.2104542553f * l + 0.7936177850f * m - 0.0040720468f * s,
            1.9779984951f * l - 2.4285922050f * m + 0.4505937099f * s,
            0.0259040371f * l + 0.7827717662f * m - 0.8086757660f * s);
    }

    private static Vector3 OklabToLinear(Vector3 lab)
    {
        var l_ = lab.X + 0.3963377774f * lab.Y + 0.2158037573f * lab.Z;
        var m_ = lab.X - 0.1055613458f * lab.Y - 0.0638541728f * lab.Z;
        var s_ = lab.X - 0.0894841775f * lab.Y - 1.2914855480f * lab.Z;
        var l = l_ * l_ * l_;
        var m = m_ * m_ * m_;
        var s = s_ * s_ * s_;
        return new Vector3(
            +4.0767416621f * l - 3.3077115913f * m + 0.2309699292f * s,
            -1.2684380046f * l + 2.6097574011f * m - 0.3413193965f * s,
            -0.0041960863f * l - 0.7034186147f * m + 1.7076147010f * s);
    }
}
