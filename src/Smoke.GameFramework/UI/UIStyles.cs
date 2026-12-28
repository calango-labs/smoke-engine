using Smoke.Extensions;
using Smoke.Graphics.Abstractions;

namespace Smoke.UI;

/// <summary>Resolves the text color from the active canvas theme when drawing.</summary>
public enum UITextTone { Primary, Muted, Accent }

/// <summary>Reusable dimensions in canvas units. A null top inset centers the text vertically.</summary>
public sealed record UITextStyle(
    float Height,
    float FontSize,
    UIHorizontalAlign Align = UIHorizontalAlign.Center,
    float HorizontalPadding = 0,
    float? TopInset = null,
    UITextTone Tone = UITextTone.Primary,
    bool Truncate = true,
    FontRole? Role = null,
    UIColorRgba? Color = null)
{
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(Height);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(FontSize);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(HorizontalPadding);
        if (TopInset is float inset) ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(inset);
    }
}

public sealed record UIButtonStyle(
    UITextStyle Label,
    float FocusAccentWidth = 0,
    bool HighlightBorder = true);

public sealed record UIPanelStyle(
    float Width,
    float HorizontalPadding = 0,
    float VerticalPadding = 0,
    byte? BackgroundAlpha = null);
