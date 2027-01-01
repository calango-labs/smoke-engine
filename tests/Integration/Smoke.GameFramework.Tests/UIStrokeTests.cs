using Smoke.Graphics.Abstractions;
using Smoke.UI;
using System.Numerics;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed class UIStrokeTests
{
    private static readonly UIColorRgba Opaque = new(255, 200, 40);
    private static readonly UIColorRgba Translucent = new(255, 200, 40, 128);
    private static readonly MsdfFontAtlasSet Fonts = MsdfFontAtlasSet.CreateMonospaceFallback();

    private static UIDrawList Draw(Action<UICanvas> draw)
    {
        var list = new UIDrawList();
        draw(new UICanvas(list, Fonts));
        return list;
    }

    // The two ends of a segment quad's centreline, after its rotation about its centre.
    private static (Vector2 From, Vector2 To, float Width) Segment(in UIPanelQuad quad)
    {
        var center = (quad.MinPosition + quad.MaxPosition) * 0.5f;
        var size = quad.MaxPosition - quad.MinPosition;
        var (sine, cosine) = MathF.SinCos(quad.RotationRadians);
        var half = new Vector2(cosine, sine) * (size.X * 0.5f);
        return (center - half, center + half, size.Y);
    }

    [Fact]
    public void LineBecomesOneRotatedQuadWithSoftEdgesWhenOpaque()
    {
        var list = Draw(ui => ui.DrawLine(new(10, 10), new(10, 60), Opaque, 4f));
        var quad = Assert.Single(list.Panels.ToArray());
        var (from, to, width) = Segment(in quad);
        Assert.True(Vector2.Distance(from, new(10, 10)) < 1e-3f);
        Assert.True(Vector2.Distance(to, new(10, 60)) < 1e-3f);
        Assert.Equal(5f, width, 3);
        Assert.Equal(0.5f, quad.BorderThickness);
        Assert.Equal(Opaque.WithAlpha(0), quad.BorderColor);

        var hard = Assert.Single(Draw(ui => ui.DrawLine(new(10, 10), new(10, 60), Translucent, 4f)).Panels.ToArray());
        Assert.Equal(0f, hard.BorderThickness);
        Assert.Equal(4f, Segment(in hard).Width, 3);
    }

    [Fact]
    public void PolylineFillsOpaqueCornersAndKeepsTranslucentSegmentsAbutting()
    {
        Vector2[] corner = [new(0, 0), new(50, 0), new(50, 50)];

        var opaque = Draw(ui => ui.DrawPolyline(corner, Opaque, 10f));
        Assert.Equal(2, opaque.PanelCount);
        Assert.Equal(55.5f, Segment(in opaque.Panels[0]).To.X, 3);
        Assert.Equal(-5.5f, Segment(in opaque.Panels[1]).From.Y, 3);

        var translucent = Draw(ui => ui.DrawPolyline(corner, Translucent, 10f));
        Assert.Equal(50f, Segment(in translucent.Panels[0]).To.X, 3);
        Assert.Equal(0f, Segment(in translucent.Panels[1]).From.Y, 3);
    }

    [Fact]
    public void ClosedPolylineJoinsTheEndsAndSkipsDegeneratePoints()
    {
        Vector2[] square = [new(0, 0), new(0, 0), new(20, 0), new(float.NaN, 3), new(20, 20), new(0, 20), new(0, 0)];
        var list = Draw(ui => ui.DrawPolyline(square, Opaque, 2f, closed: true));
        Assert.Equal(4, list.PanelCount);
        Assert.Contains(list.Panels.ToArray(), static q => Vector2.Distance(Segment(in q).From, new(-1.5f, 0f)) < 1e-3f);

        Assert.Equal(1, Draw(ui => ui.DrawPolyline([new(0, 0), new(9, 0)], Opaque, 2f, closed: true)).PanelCount);
    }

    [Fact]
    public void DegenerateInputDrawsNothing()
    {
        var list = Draw(ui =>
        {
            ui.DrawLine(new(1, 1), new(1, 1), Opaque);
            ui.DrawLine(new(float.NaN, 1), new(5, 1), Opaque);
            ui.DrawLine(new(0, 1), new(float.PositiveInfinity, 1), Opaque);
            ui.DrawLine(new(0, 0), new(5, 0), Opaque, 0f);
            ui.DrawLine(new(0, 0), new(5, 0), Opaque.WithAlpha(0));
            ui.DrawPolyline([], Opaque);
            ui.DrawPolyline([new(3, 3)], Opaque);
            ui.DrawArc(new(5, 5), 0f, 0f, 1f, Opaque);
            ui.DrawArc(new(5, 5), 10f, 0f, 0f, Opaque);
            ui.DrawArc(new(5, 5), float.NaN, 0f, 1f, Opaque);
            ui.DrawArc(new(float.NaN, 5), 10f, 0f, 1f, Opaque);
            ui.DrawLine(new(0, 0), new(5, 0), Opaque, clip: new UIRect(100, 100, 10, 10));
        });
        Assert.Equal(0, list.PanelCount);
    }

    [Theory]
    [InlineData(2f, 2f, 12)]
    [InlineData(100f, 10f, 45)]
    [InlineData(100f, 40f, 126)]
    [InlineData(100000f, 2f, 128)]
    public void ArcSegmentCountFollowsRadiusAndStaysBounded(float radius, float thickness, int perTurn)
    {
        var full = Draw(ui => ui.DrawArc(new(0, 0), radius, 0f, 20f, Opaque, thickness));
        Assert.Equal(perTurn, full.PanelCount);
        var quarter = Draw(ui => ui.DrawArc(new(0, 0), radius, 0f, -MathF.PI * 0.5f, Opaque, thickness));
        Assert.InRange(quarter.PanelCount, perTurn / 4, perTurn / 4 + 1);
    }

    [Fact]
    public void ArcRunsClockwiseOnScreenFromTheStartAngle()
    {
        var list = Draw(ui => ui.DrawArc(new(100, 100), 50f, 0f, MathF.PI * 0.5f, Translucent, 6f));
        Assert.True(Vector2.Distance(Segment(in list.Panels[0]).From, new(150, 100)) < 1e-3f);
        Assert.True(Vector2.Distance(Segment(in list.Panels[^1]).To, new(100, 150)) < 1e-3f);
        for (var i = 1; i < list.PanelCount; i++)
            Assert.True(Vector2.Distance(Segment(in list.Panels[i - 1]).To, Segment(in list.Panels[i]).From) < 1e-3f);
    }

    [Fact]
    public void ClipKeepsTheStrokeInsideTheRectangle()
    {
        var clip = new UIRect(0, 0, 100, 100);
        var list = Draw(ui => ui.DrawLine(new(-500, 50), new(500, 50), Opaque, 10f, clip));
        var (from, to, _) = Segment(in list.Panels[0]);
        Assert.Equal(5f, from.X, 3);
        Assert.Equal(95f, to.X, 3);
    }

    [Fact]
    public void StrokesDoNotAllocate()
    {
        var list = new UIDrawList(maxPanels: 1024);
        Vector2[] route = [new(0, 0), new(40, 10), new(60, 50), new(10, 80)];
        DrawFrame(list, route);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            DrawFrame(list, route);
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());

        static void DrawFrame(UIDrawList list, Vector2[] route)
        {
            list.Begin();
            var ui = new UICanvas(list, Fonts);
            ui.DrawLine(new(0, 0), new(5, 5), Opaque, 2f);
            ui.DrawPolyline(route, Translucent, 3f, closed: true, clip: new UIRect(0, 0, 50, 50));
            ui.DrawArc(new(50, 50), 40f, 2f, 4f, Opaque, 8f);
        }
    }
}
