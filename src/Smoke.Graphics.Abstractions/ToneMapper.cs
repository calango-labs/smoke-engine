namespace Smoke.Graphics.Abstractions;

/// <summary>Curve that brings linear scene colour into display range.</summary>
public enum ToneMapper
{
    /// <summary>ACES fit with the renderer's own split tone. <see cref="ColorGrade"/> works on the linear colour.</summary>
    Aces,

    /// <summary>
    /// Hable filmic curve per channel, with no split tone of its own. <see cref="ColorGrade"/> works on the sRGB-encoded colour,
    /// so its contrast, saturation and tints act on what the screen shows.
    /// </summary>
    Hable
}
