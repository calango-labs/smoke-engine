using Smoke.Hosting;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.UI;

/// <summary>
/// Reusable top-right FPS and frame-time HUD widget backed by <see cref="FpsMetricsSubsystem"/>.
/// Remains visible over active overlays and draws without managed allocations.
/// </summary>
public sealed class FpsOverlayWidget : IHudWidget
{
    private readonly FpsMetricsSubsystem _metrics;

    public FpsOverlayWidget(FpsMetricsSubsystem metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        _metrics = metrics;
    }

    public int Order => 1000;
    public bool VisibleInOverlays => true;
    public bool Enabled { get; set; }

    public void Draw(ref UICanvas canvas, GameContext context, float width, float height)
    {
        if (!Enabled)
            return;

        var writer = new UISpanWriter(canvas.GetScratchSpan());
        writer.AppendInt(_metrics.DisplayedFps);
        writer.Append(" FPS  ");
        writer.AppendFloat(_metrics.DisplayedFrameMs, "F1");
        writer.Append(" ms");

        var box = new UIRect(width - 166f - 14f, 14f, 166f, 28f);
        canvas.DrawBox(box, canvas.Theme.PanelBackground.WithAlpha(195), canvas.Theme.PanelBorder, borderThickness: 1.5f);
        canvas.DrawText(
            FontRole.AnalogTabularNumber,
            writer.WrittenSpan,
            new Vector2(box.X + 12f, 21f),
            14f,
            canvas.Theme.TextAccent);
    }
}
