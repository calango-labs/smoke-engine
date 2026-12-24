using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Compute-histogram automatic exposure adaptation settings for <see cref="IRenderSettings.AutoExposure"/>.
/// </summary>
public readonly record struct AutoExposureSettings(
    bool Enabled = false,
    float MinLog2Luminance = -8f,
    float MaxLog2Luminance = 4f,
    float TargetKeyValue = 0.18f,
    float AdaptationSpeedUp = 2.0f,
    float AdaptationSpeedDown = 1.0f,
    float MinExposure = 0.25f,
    float MaxExposure = 4.0f)
{
    public static AutoExposureSettings Disabled => default;
    public static AutoExposureSettings Default => new(Enabled: true);

    public void Validate()
    {
        if (!Enabled)
            return;

        ArgumentOutOfRangeException.ThrowIfNotFinite(MinLog2Luminance);
        ArgumentOutOfRangeException.ThrowIfNotFinite(MaxLog2Luminance);
        if (MaxLog2Luminance <= MinLog2Luminance)
            throw new ArgumentOutOfRangeException(nameof(MaxLog2Luminance), "MaxLog2Luminance must be strictly greater than MinLog2Luminance.");
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(TargetKeyValue);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(AdaptationSpeedUp);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(AdaptationSpeedDown);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(MinExposure);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(MaxExposure);
        if (MaxExposure < MinExposure)
            throw new ArgumentOutOfRangeException(nameof(MaxExposure), "MaxExposure must be at or above MinExposure.");
    }
}

/// <summary>
/// Zero-allocation CPU generator for 32×32×32 RGBA8 3D color-grading lookup tables derived from <see cref="ColorGrade"/>.
/// </summary>
public static class ColorLut3DBuilder
{
    public const int LutSize = 32;
    public const int ByteLength = LutSize * LutSize * LutSize * 4;

    public static void FillFromColorGrade(in ColorGrade grade, Span<byte> rgba8)
    {
        if (rgba8.Length < ByteLength)
            throw new ArgumentException($"Destination buffer must hold at least {ByteLength} bytes.", nameof(rgba8));

        const float invMax = 1f / (LutSize - 1);
        var lumaWeights = new Vector3(0.2126f, 0.7152f, 0.0722f);
        var writeIndex = 0;

        for (var b = 0; b < LutSize; b++)
        {
            var blue = b * invMax;
            for (var g = 0; g < LutSize; g++)
            {
                var green = g * invMax;
                for (var r = 0; r < LutSize; r++)
                {
                    var c = new Vector3(r * invMax, green, blue);
                    if (!grade.IsIdentity)
                    {
                        var greenness = MathF.Max(c.Y - MathF.Max(c.X, c.Z), 0f);
                        c.X += greenness * grade.Olive * 0.55f;
                        c.Y -= greenness * grade.Olive * 0.12f;

                        var y = Vector3.Dot(c, lumaWeights);
                        c = Vector3.Lerp(new Vector3(y), c, grade.Saturation);
                        c = Vector3.Max((c - new Vector3(0.35f)) * grade.Contrast + new Vector3(0.35f), Vector3.Zero);

                        y = Vector3.Dot(c, lumaWeights);
                        var t = Math.Clamp((y - 0.08f) / (0.75f - 0.08f), 0f, 1f);
                        var smooth = t * t * (3f - 2f * t);
                        c *= Vector3.Lerp(grade.ShadowTint, grade.HighlightTint, smooth);
                    }

                    c = Vector3.Clamp(c, Vector3.Zero, Vector3.One);
                    rgba8[writeIndex++] = (byte)MathF.Round(c.X * 255f);
                    rgba8[writeIndex++] = (byte)MathF.Round(c.Y * 255f);
                    rgba8[writeIndex++] = (byte)MathF.Round(c.Z * 255f);
                    rgba8[writeIndex++] = 255;
                }
            }
        }
    }
}
