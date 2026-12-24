using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Display-referred colour grading applied after tone mapping.</summary>
/// <param name="Saturation">1 keeps colours; below 1 desaturates.</param>
/// <param name="Contrast">1 keeps contrast; contrast pivots around mid grey.</param>
/// <param name="Olive">0..1: pulls saturated greens toward olive and khaki.</param>
/// <param name="ShadowTint">Multiplier for dark tones.</param>
/// <param name="HighlightTint">Multiplier for bright tones.</param>
public readonly record struct ColorGrade(float Saturation, float Contrast, float Olive, Vector3 ShadowTint, Vector3 HighlightTint)
{
    /// <summary>No grading.</summary>
    public static ColorGrade None => new(1f, 1f, 0f, Vector3.One, Vector3.One);

    public bool IsIdentity => this == None;
}
