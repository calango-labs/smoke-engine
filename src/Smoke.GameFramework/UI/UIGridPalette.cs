using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.UI;

/// <summary>
/// Reusable visual palette for spatial grid inventories and container transfer screens, derived from <see cref="UITheme"/>.
/// </summary>
public readonly record struct UIGridPalette(
    UIColorRgba Paper,
    UIColorRgba PaperDim,
    UIColorRgba PaperFaint,
    UIColorRgba Amber,
    UIColorRgba Olive,
    UIColorRgba Rule,
    UIColorRgba CellFill,
    UIColorRgba ItemFill,
    UIColorRgba SelectedFill,
    UIColorRgba HoverFill,
    UIColorRgba CellBorder,
    UIColorRgba SpriteWhite,
    UIColorRgba DropValidFill,
    UIColorRgba DropInvalidFill,
    UIColorRgba DropInvalidBorder)
{
    public static UIGridPalette FromTheme(UITheme theme) => new(
        Paper: theme.TextPrimary,
        PaperDim: theme.TextPrimary.WithAlpha(165),
        PaperFaint: theme.TextPrimary.WithAlpha(100),
        Amber: theme.TextAccent,
        Olive: theme.PanelBorder,
        Rule: UIColorRgba.FromHexRgb(0x77715A, 150),
        CellFill: UIColorRgba.FromHexRgb(0x1E211D, 224),
        ItemFill: UIColorRgba.FromHexRgb(0x272B24, 240),
        SelectedFill: UIColorRgba.FromHexRgb(0x3A2F20, 245),
        HoverFill: UIColorRgba.FromHexRgb(0x30362C, 242),
        CellBorder: UIColorRgba.FromHexRgb(0x6E6A5C, 165),
        SpriteWhite: new UIColorRgba(255, 255, 255, 255),
        DropValidFill: theme.PanelBorder.WithAlpha(125),
        DropInvalidFill: UIColorRgba.FromHexRgb(0x8C3326, 135),
        DropInvalidBorder: UIColorRgba.FromHexRgb(0xE05A47, 240));

    /// <summary>Draws a compact horizontal condition/durability bar inside an inventory cell or card.</summary>
    public static void DrawConditionBar(UIDrawList ui, float x, float y, float w, float ratio, bool highlight, UITheme theme)
    {
        var clamped = Math.Clamp(ratio, 0f, 1f);
        ui.TryAddPanel(new UIPanelQuad(new Vector2(x, y), new Vector2(x + w, y + 2f), theme.TextPrimary.WithAlpha(25), default, 0f));
        var color = clamped < 0.35f ? UIColorRgba.FromHexRgb(0xD9534F, 240)
            : (highlight ? theme.TextAccent : theme.PanelBorder);
        ui.TryAddPanel(new UIPanelQuad(new Vector2(x, y), new Vector2(x + w * clamped, y + 2f), color, default, 0f));
    }
}
