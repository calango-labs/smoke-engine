using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.UI;

// Lines and arcs are rotated panel quads, one per segment, drawn with the other panels: beneath all text, in submission
// order, and clipped only where a clip rectangle is passed. Each segment uses one of the draw list's panels.
//
// Opaque strokes are antialiased: the quad grows by half a pixel on each side and a transparent border ramps to the
// colour, and joined segments overlap to fill the outer corner. Translucent strokes would darken wherever quads overlap,
// so their segments abut with hard edges: a sharp corner shows a notch outside and a darker patch inside, and a wide
// translucent arc shows faint radial stripes where its segments meet. Prefer opaque colours for thick gauges.
public readonly ref partial struct UICanvas
{
    private const int MaximumSegmentsPerTurn = 128;
    private const float MinimumSegmentsPerTurn = 12f;

    /// <summary>Draws a straight stroke with flat ends.</summary>
    /// <param name="clip">Keeps the stroke inside this rectangle, for example a minimap.</param>
    public void DrawLine(Vector2 from, Vector2 to, UIColorRgba color, float thickness = 1f, UIRect? clip = null)
    {
        if (!IsVisibleStroke(color, thickness) || !TryDirection(from, to, out var direction))
            return;

        AddSegment(from, to, direction, color, thickness, 0f, 0f, clip);
    }

    /// <summary>
    /// Draws connected segments. Repeated and non-finite points are skipped. <paramref name="closed"/> also joins the
    /// last point to the first.
    /// </summary>
    public void DrawPolyline(ReadOnlySpan<Vector2> points, UIColorRgba color, float thickness = 1f,
        bool closed = false, UIRect? clip = null)
    {
        if (!IsVisibleStroke(color, thickness))
            return;

        var stroke = new StrokePath(color, thickness, clip);
        if (closed && TryGetClosingDirection(points, out var closing))
        {
            stroke.Closed = true;
            stroke.Direction = closing;
        }

        foreach (var point in points)
            Extend(ref stroke, point);
        Finish(ref stroke);
    }

    /// <summary>
    /// Draws a circular arc stroke centred on <paramref name="radius"/>. Angles are in radians from +X and grow
    /// clockwise on screen; the sweep is limited to one turn. A wide stroke makes a ring gauge.
    /// </summary>
    public void DrawArc(Vector2 center, float radius, float startRadians, float sweepRadians, UIColorRgba color,
        float thickness = 1f, UIRect? clip = null)
    {
        if (!IsVisibleStroke(color, thickness) || !float.IsFinite(radius) || radius <= 0f ||
            !float.IsFinite(center.X) || !float.IsFinite(center.Y) ||
            !float.IsFinite(startRadians) || !float.IsFinite(sweepRadians))
            return;

        var sweep = Math.Clamp(sweepRadians, -MathF.Tau, MathF.Tau);
        if (MathF.Abs(sweep) * radius < 0.01f)
            return;

        var segments = ArcSegmentCount(radius, sweep, thickness);
        var closed = MathF.Abs(sweep) >= MathF.Tau;
        var stroke = new StrokePath(color, thickness, clip);
        var points = closed ? segments : segments + 1;
        if (closed)
        {
            var (lastSine, lastCosine) = MathF.SinCos(startRadians + sweep * (segments - 1) / segments);
            var (firstSine, firstCosine) = MathF.SinCos(startRadians);
            stroke.Closed = TryDirection(new Vector2(lastCosine, lastSine) * radius,
                new Vector2(firstCosine, firstSine) * radius, out stroke.Direction);
        }

        for (var i = 0; i < points; i++)
        {
            var (sine, cosine) = MathF.SinCos(startRadians + sweep * i / segments);
            Extend(ref stroke, center + new Vector2(cosine, sine) * radius);
        }

        Finish(ref stroke);
    }

    // Enough segments that chords stay within a quarter pixel of the circle and the outer corner between two segments
    // stays about a pixel, bounded so large radii cannot flood the draw list.
    private static int ArcSegmentCount(float radius, float sweep, float thickness)
    {
        var sagittaStep = 2f * MathF.Acos(Math.Clamp(1f - 0.25f / radius, -1f, 1f));
        var cornerStep = 2f / MathF.Max(thickness, 1f);
        var step = Math.Clamp(MathF.Min(sagittaStep, cornerStep),
            MathF.Tau / MaximumSegmentsPerTurn, MathF.Tau / MinimumSegmentsPerTurn);
        return Math.Max(1, (int)MathF.Ceiling(MathF.Abs(sweep) / step));
    }

    // One segment of look-behind: a segment is emitted once the next one, and so the joint angle, is known. A closed
    // path starts with the direction of its closing segment, so its first joint needs no special case.
    private struct StrokePath(UIColorRgba color, float thickness, UIRect? clip)
    {
        public readonly UIColorRgba Color = color;
        public readonly float Thickness = thickness;
        public readonly UIRect? Clip = clip;
        public bool Closed;
        public Vector2 First;
        public Vector2 Start;
        public Vector2 End;
        public Vector2 Direction;
        public Vector2 FirstDirection;
        public float StartExtension;
        public bool Started;
        public bool HasSegment;
    }

    private void Extend(ref StrokePath stroke, Vector2 point)
    {
        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y))
            return;

        if (!stroke.Started)
        {
            stroke.First = stroke.End = point;
            stroke.Started = true;
            return;
        }

        if (!TryDirection(stroke.End, point, out var direction))
            return;

        var extension = stroke.HasSegment || stroke.Closed
            ? JointExtension(in stroke, stroke.Direction, direction)
            : 0f;
        if (stroke.HasSegment)
            AddSegment(stroke.Start, stroke.End, stroke.Direction, stroke.Color, stroke.Thickness,
                stroke.StartExtension, extension, stroke.Clip);
        else
            stroke.FirstDirection = direction;

        stroke.Start = stroke.End;
        stroke.End = point;
        stroke.Direction = direction;
        stroke.StartExtension = extension;
        stroke.HasSegment = true;
    }

    private void Finish(ref StrokePath stroke)
    {
        if (stroke.Closed)
            Extend(ref stroke, stroke.First);
        if (!stroke.HasSegment)
            return;

        var extension = stroke.Closed ? JointExtension(in stroke, stroke.Direction, stroke.FirstDirection) : 0f;
        AddSegment(stroke.Start, stroke.End, stroke.Direction, stroke.Color, stroke.Thickness,
            stroke.StartExtension, extension, stroke.Clip);
    }

    // The direction from the last point back to the first. Fewer than three distinct points do not make a loop.
    private static bool TryGetClosingDirection(ReadOnlySpan<Vector2> points, out Vector2 direction)
    {
        direction = default;
        var first = -1;
        for (var i = 0; i < points.Length && first < 0; i++)
        {
            if (float.IsFinite(points[i].X) && float.IsFinite(points[i].Y))
                first = i;
        }

        if (first < 0)
            return false;

        for (var last = points.Length - 1; last > first; last--)
        {
            if (!TryDirection(points[last], points[first], out direction))
                continue;
            for (var middle = first + 1; middle < last; middle++)
            {
                if (TryDirection(points[first], points[middle], out _) && TryDirection(points[middle], points[last], out _))
                    return true;
            }

            return false;
        }

        return false;
    }

    // How far each of two joined opaque segments runs past the shared point to fill the outer corner.
    private static float JointExtension(in StrokePath stroke, Vector2 incoming, Vector2 outgoing)
    {
        if (stroke.Color.A < byte.MaxValue)
            return 0f;

        var halfWidth = stroke.Thickness * 0.5f;
        var cosine = Math.Clamp(Vector2.Dot(incoming, outgoing), -1f, 1f);
        var tangentOfHalfTurn = MathF.Sqrt((1f - cosine) / MathF.Max(1f + cosine, 1e-6f));
        // The half pixel also overlaps the antialiased ends of collinear segments, which would otherwise leave a seam.
        return halfWidth * MathF.Min(tangentOfHalfTurn, 1f) + 0.5f;
    }

    private void AddSegment(Vector2 from, Vector2 to, Vector2 direction, UIColorRgba color, float thickness,
        float startExtension, float endExtension, UIRect? clip)
    {
        from -= direction * startExtension;
        to += direction * endExtension;
        if (clip is { } bounds && !TryClip(bounds.Inset(thickness * 0.5f), ref from, ref to))
            return;

        var antialiased = color.A == byte.MaxValue;
        var half = new Vector2(Vector2.Distance(from, to) * 0.5f, thickness * 0.5f + (antialiased ? 0.5f : 0f));
        var center = (from + to) * 0.5f;
        _ui.TryAddPanel(new UIPanelQuad(center - half, center + half, color,
            antialiased ? color.WithAlpha(0) : default, antialiased ? 0.5f : 0f,
            MathF.Atan2(direction.Y, direction.X)));
    }

    // Liang-Barsky clipping of the centreline.
    private static bool TryClip(UIRect bounds, ref Vector2 from, ref Vector2 to)
    {
        if (bounds.IsEmpty)
            return false;

        var delta = to - from;
        var enter = 0f;
        var leave = 1f;
        if (!Clip(-delta.X, from.X - bounds.X) || !Clip(delta.X, bounds.Right - from.X) ||
            !Clip(-delta.Y, from.Y - bounds.Y) || !Clip(delta.Y, bounds.Bottom - from.Y) || enter >= leave)
            return false;

        (from, to) = (from + delta * enter, from + delta * leave);
        return true;

        bool Clip(float rate, float room)
        {
            if (rate == 0f)
                return room >= 0f;
            var at = room / rate;
            if (rate < 0f)
                enter = MathF.Max(enter, at);
            else
                leave = MathF.Min(leave, at);
            return true;
        }
    }

    private static bool IsVisibleStroke(UIColorRgba color, float thickness) =>
        color.A > 0 && float.IsFinite(thickness) && thickness > 0f;

    private static bool TryDirection(Vector2 from, Vector2 to, out Vector2 direction)
    {
        var delta = to - from;
        var length = delta.Length();
        direction = delta / length;
        return float.IsFinite(length) && length > 0.01f;
    }
}
