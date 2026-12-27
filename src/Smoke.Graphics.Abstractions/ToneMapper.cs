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
    Hable,

    /// <summary>
    /// <see cref="Hable"/> in the shadows and midtones, with a long shoulder in place of its white point at 1: bright clouds, water
    /// glints and lamps keep their shape and drift toward white instead of clipping. Grades like <see cref="Hable"/>.
    /// </summary>
    Filmic
}
