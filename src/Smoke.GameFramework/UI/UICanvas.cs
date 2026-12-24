using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.UI;

public enum UIHorizontalAlign : byte
{
    Left = 0,
    Center = 1,
    Right = 2
}

/// <summary>
/// Allocation-free immediate-mode UI drawing facade over <see cref="UIDrawList"/>,
/// <see cref="MsdfFontAtlasSet"/>, and <see cref="UITheme"/>.
/// </summary>
public readonly ref partial struct UICanvas
{
    private readonly UIDrawList _ui;
    private readonly MsdfFontAtlasSet _fonts;
    private readonly UITheme _theme;

    public UICanvas(UIDrawList ui, MsdfFontAtlasSet fonts, UITheme? theme = null)
    {
        _ui = ui;
        _fonts = fonts;
        _theme = theme ?? UITheme.Default;
    }

    public UIDrawList DrawList => _ui;
    public MsdfFontAtlasSet Fonts => _fonts;
    public UITheme Theme => _theme;

    public Span<char> GetScratchSpan() => _ui.GetScratchSpan();

    public float MeasureText(FontRole role, ReadOnlySpan<char> text, float fontSize) =>
        UITextMetrics.Measure(text, fontSize, _fonts.GetMetrics(role));

    public ReadOnlySpan<char> TruncateToFit(FontRole role, ReadOnlySpan<char> text, float maxWidth, float fontSize, Span<char> scratch) =>
        UITextMetrics.TruncateToFit(text, maxWidth, fontSize, _fonts.GetMetrics(role), scratch);

    public void DrawBox(UIRect rect, UIColorRgba fill, UIColorRgba border, float borderThickness = 1f) =>
        _ui.TryAddPanel(new UIPanelQuad(rect.Min, rect.Max, fill, border, borderThickness));

    public void DrawPanel(UIRect rect, byte? backgroundAlpha = null, float? borderThickness = null)
    {
        var bg = backgroundAlpha is { } alpha ? _theme.PanelBackground.WithAlpha(alpha) : _theme.PanelBackground;
        DrawBox(rect, bg, _theme.PanelBorder, borderThickness ?? _theme.PanelBorderThickness);
    }

    /// <summary>Draws a framed panel with a title header and returns the remaining inner content bounds.</summary>
    public void DrawTitledPanel(
        UIRect rect,
        ReadOnlySpan<char> title,
        out UIRect contentArea,
        bool drawHeaderBar = true,
        float headerHeight = 44f,
        float headerFontSize = 18f,
        float paddingX = 20f,
        byte? backgroundAlpha = null,
        float? borderThickness = null)
    {
        DrawPanel(rect, backgroundAlpha, borderThickness);
        var headerRect = rect.SliceTop(headerHeight, out var bodyRect);
        if (drawHeaderBar)
            DrawBox(headerRect, _theme.HeaderBackground, _theme.PanelBorder, 1f);

        DrawTextAligned(
            FontRole.TypewriterHeader,
            title,
            headerRect.Inset(paddingX, 0f),
            headerFontSize,
            _theme.TextPrimary,
            UIHorizontalAlign.Left,
            verticalCenter: true);

        contentArea = bodyRect.Inset(paddingX, 12f);
    }

    public void DrawText(FontRole role, ReadOnlySpan<char> text, Vector2 position, float fontSize, UIColorRgba color) =>
        _ui.AddText(role, text, position, fontSize, color, _fonts.GetMetrics(role));

    public void DrawTextAligned(
        FontRole role,
        ReadOnlySpan<char> text,
        UIRect bounds,
        float fontSize,
        UIColorRgba color,
        UIHorizontalAlign align = UIHorizontalAlign.Left,
        bool verticalCenter = true)
    {
        var x = align switch
        {
            UIHorizontalAlign.Center => bounds.X + (bounds.Width - MeasureText(role, text, fontSize)) * 0.5f,
            UIHorizontalAlign.Right => bounds.Right - MeasureText(role, text, fontSize),
            _ => bounds.X
        };
        var y = verticalCenter ? bounds.Y + (bounds.Height - fontSize) * 0.5f : bounds.Y;
        DrawText(role, text, new Vector2(x, y), fontSize, color);
    }

    /// <summary>Draws a standard selectable list row with optional left accent bar and right-aligned value.</summary>
    public void DrawSelectableRow(
        UIRect rect,
        ReadOnlySpan<char> label,
        bool isSelected,
        ReadOnlySpan<char> rightValue = default,
        FontRole rightRole = FontRole.FieldReportBody,
        float fontSize = 16f,
        bool showLeftAccentBar = true,
        bool highlightSelectedBorder = false,
        bool accentLabelWhenSelected = false,
        float horizontalPadding = 16f)
    {
        var fill = isSelected ? _theme.RowSelectedBackground : _theme.RowBackground;
        var border = isSelected && highlightSelectedBorder ? _theme.RowSelectedBorder : _theme.RowBorder;
        var borderThickness = isSelected && highlightSelectedBorder ? 2f : _theme.RowBorderThickness;
        DrawBox(rect, fill, border, borderThickness);

        if (isSelected && showLeftAccentBar)
            DrawBox(new UIRect(rect.X, rect.Y, 4f, rect.Height), _theme.SelectionAccent, _theme.SelectionAccent, 0f);

        var inner = rect.Inset(horizontalPadding, 0f);
        var labelColor = isSelected && accentLabelWhenSelected ? _theme.TextAccent : _theme.TextPrimary;
        DrawTextAligned(FontRole.FieldReportBody, label, inner, fontSize, labelColor, UIHorizontalAlign.Left);

        if (!rightValue.IsEmpty)
        {
            var valueColor = isSelected ? _theme.TextAccent : _theme.TextPrimary;
            DrawTextAligned(rightRole, rightValue, inner, fontSize, valueColor, UIHorizontalAlign.Right);
        }
    }

    /// <summary>Draws a horizontal progress bar clamped to [0, 1].</summary>
    public void DrawProgressBar(
        UIRect rect,
        float fillRatio,
        UIColorRgba? fillColor = null,
        UIColorRgba? trackColor = null,
        UIColorRgba? borderColor = null)
    {
        var clamped = Math.Clamp(fillRatio, 0f, 1f);
        DrawBox(rect, trackColor ?? _theme.ProgressTrack, borderColor ?? _theme.RowBorder, 1f);
        var inner = rect.Inset(1f);
        if (clamped > 0f && !inner.IsEmpty)
        {
            var fill = fillColor ?? _theme.ProgressFill;
            DrawBox(new UIRect(inner.X, inner.Y, inner.Width * clamped, inner.Height), fill, fill, 0f);
        }
    }
}
