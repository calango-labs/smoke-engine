using Smoke.Hosting;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.UI;

/// <summary>
/// Reusable, zero-allocation live engine profiler overlay displaying CPU FPS/ms,
/// draw calls/triangles, GPU pass timings, and retained VRAM/managed heap usage.
/// </summary>
public sealed class UIProfilerOverlayWidget : IHudWidget
{
    private readonly FpsMetricsSubsystem _metrics;
    private readonly IViewportRendererDiagnostics? _rendererDiagnostics;

    public UIProfilerOverlayWidget(
        FpsMetricsSubsystem metrics,
        IViewportRendererDiagnostics? rendererDiagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        _metrics = metrics;
        _rendererDiagnostics = rendererDiagnostics;
    }

    public int Order => 1010;
    public bool VisibleInOverlays => true;
    public bool Enabled { get; set; }

    public void Draw(ref UICanvas canvas, GameContext context, float width, float height) =>
        Draw(ref canvas, width, height);

    public void Draw(ref UICanvas canvas, float width, float height)
    {
        if (!Enabled)
            return;

        var box = new UIRect(14f, 14f, 296f, 100f);
        canvas.DrawBox(box, canvas.Theme.PanelBackground.WithAlpha(210), canvas.Theme.PanelBorder, borderThickness: 1.5f);

        var scratch = canvas.GetScratchSpan();
        var writer = new UISpanWriter(scratch);
        var x = box.X + 10f;
        var y = box.Y + 10f;
        const float lineHeight = 20f;
        const float fontSize = 13f;

        // Line 1: CPU FPS & frame time
        writer.Append("CPU  ");
        writer.AppendInt(_metrics.DisplayedFps);
        writer.Append(" FPS  ");
        writer.AppendFloat(_metrics.DisplayedFrameMs, "F2");
        writer.Append(" ms");
        canvas.DrawText(FontRole.AnalogTabularNumber, writer.WrittenSpan, new Vector2(x, y), fontSize, canvas.Theme.TextAccent);

        y += lineHeight;
        writer.Clear();
        if (_rendererDiagnostics is { } diag)
        {
            var stats = diag.LastPresentedFrameStats;
            writer.Append("DRAW ");
            writer.AppendInt(stats.DrawCalls);
            writer.Append("  VIS ");
            writer.AppendInt(stats.VisiblePoses);
            writer.Append("  TRI ");
            writer.AppendInt((int)Math.Clamp(stats.SubmittedTriangles / 1000L, 0L, int.MaxValue));
            writer.Append('k');
            canvas.DrawText(FontRole.AnalogTabularNumber, writer.WrittenSpan, new Vector2(x, y), fontSize, canvas.Theme.TextPrimary);

            y += lineHeight;
            writer.Clear();
            if (diag.LastCompletedGpuTiming is { } gpu)
            {
                writer.Append("GPU  ");
                writer.AppendDouble(gpu.Milliseconds, "F2");
                writer.Append(" ms (S ");
                writer.AppendDouble(gpu.ShadowMilliseconds, "F1");
                writer.Append(')');
            }
            else
            {
                writer.Append("GPU  -- ms");
            }
            canvas.DrawText(FontRole.AnalogTabularNumber, writer.WrittenSpan, new Vector2(x, y), fontSize, canvas.Theme.TextPrimary);

            y += lineHeight;
            writer.Clear();
            var mem = diag.GetMemorySnapshot();
            var vramMb = mem.RetainedDeviceLocalBytes / (1024f * 1024f);
            var heapMb = GC.GetTotalMemory(forceFullCollection: false) / (1024f * 1024f);
            writer.Append("MEM  VRAM ");
            writer.AppendFloat(vramMb, "F1");
            writer.Append(" MB  GC ");
            writer.AppendFloat(heapMb, "F1");
            writer.Append(" MB");
            canvas.DrawText(FontRole.AnalogTabularNumber, writer.WrittenSpan, new Vector2(x, y), fontSize, canvas.Theme.TextMuted);
        }
        else
        {
            var heapMb = GC.GetTotalMemory(forceFullCollection: false) / (1024f * 1024f);
            writer.Append("MEM  GC ");
            writer.AppendFloat(heapMb, "F1");
            writer.Append(" MB");
            canvas.DrawText(FontRole.AnalogTabularNumber, writer.WrittenSpan, new Vector2(x, y), fontSize, canvas.Theme.TextMuted);
        }
    }
}
