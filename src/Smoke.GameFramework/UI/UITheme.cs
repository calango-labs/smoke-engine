using Smoke.Graphics.Abstractions;

namespace Smoke.UI;

/// <summary>
/// Extensible visual theme consumed by <see cref="UICanvas"/>.
/// Games can subclass or configure an instance and register it in <see cref="Hosting.GameServiceRegistry"/>.
/// </summary>
public class UITheme
{
    public static UITheme Default { get; } = new();

    public UIColorRgba PanelBackground { get; init; } = UIPalette.CharcoalCanvas.WithAlpha(240);
    public UIColorRgba PanelBorder { get; init; } = UIPalette.WornOlive;
    public UIColorRgba HeaderBackground { get; init; } = UIPalette.WornOlive.WithAlpha(120);
    public UIColorRgba RowBackground { get; init; } = UIPalette.CharcoalCanvas;
    public UIColorRgba RowSelectedBackground { get; init; } = UIPalette.WornOlive.WithAlpha(175);
    public UIColorRgba RowBorder { get; init; } = UIPalette.WornOlive;
    public UIColorRgba RowSelectedBorder { get; init; } = UIPalette.AlertAmber;
    public UIColorRgba SelectionAccent { get; init; } = UIPalette.AlertAmber;
    public UIColorRgba TextPrimary { get; init; } = UIPalette.AgedPaper;
    public UIColorRgba TextMuted { get; init; } = UIPalette.AgedPaper.WithAlpha(190);
    public UIColorRgba TextAccent { get; init; } = UIPalette.AlertAmber;
    public UIColorRgba ProgressTrack { get; init; } = UIPalette.CharcoalCanvas;
    public UIColorRgba ProgressFill { get; init; } = UIPalette.AlertAmber;
    public float PanelBorderThickness { get; init; } = 2f;
    public float RowBorderThickness { get; init; } = 1f;
}
