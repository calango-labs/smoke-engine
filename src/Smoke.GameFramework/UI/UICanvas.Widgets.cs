using Smoke.Graphics.Abstractions;

namespace Smoke.UI;

public readonly ref partial struct UICanvas
{
    /// <summary>Draws a solid horizontal divider rule.</summary>
    public void DrawHorizontalRule(float x, float y, float width, UIColorRgba color, float thickness = 1f)
    {
        if (width <= 0f || thickness <= 0f)
            return;

        DrawBox(new UIRect(x, y, width, thickness), color, default, 0f);
    }

    /// <summary>Draws a bordered pill/chip button with horizontally and vertically centered text.</summary>
    public void DrawPillButton(
        UIRect rect,
        ReadOnlySpan<char> label,
        UIColorRgba fill,
        UIColorRgba border,
        UIColorRgba textColor,
        float borderThickness = 1f,
        float fontSize = 12f,
        FontRole role = FontRole.TypewriterHeader)
    {
        DrawBox(rect, fill, border, borderThickness);
        if (!label.IsEmpty)
            DrawTextAligned(role, label, rect, fontSize, textColor, UIHorizontalAlign.Center, verticalCenter: true);
    }
}
