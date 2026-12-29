using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.UI;

public abstract class UIWidget
{
    public UIRect Bounds { get; internal set; }
    public abstract void Draw(UICanvas canvas, UIRect bounds);
}

public sealed class UIProgressBar : UIWidget
{
    public float Fraction { get; set; }
    public UIColorRgba? Fill { get; set; }
    public UIColorRgba? Track { get; set; }
    public UIColorRgba? Border { get; set; }
    public bool Borderless { get; set; }

    public override void Draw(UICanvas canvas, UIRect bounds)
    {
        if (!Borderless)
        {
            canvas.DrawProgressBar(bounds, Fraction, Fill, Track, Border);
            return;
        }
        var track = Track ?? canvas.Theme.ProgressTrack;
        var fill = Fill ?? canvas.Theme.ProgressFill;
        canvas.DrawBox(bounds, track, track, 0);
        if (Fraction > 0)
            canvas.DrawBox(bounds with { Width = bounds.Width * Math.Min(1, Fraction) }, fill, fill, 0);
    }
}

public sealed class UIImage : UIWidget
{
    public Vector4 Uv { get; set; } = new(0, 0, 1, 1);
    public UIColorRgba Tint { get; set; } = new(255, 255, 255);
    public float AspectRatio { get; set; } = 1;
    public bool Rotated { get; set; }
    public float Padding { get; set; }
    public override void Draw(UICanvas canvas, UIRect bounds) =>
        UISprite.TryDraw(canvas.DrawList, Uv, AspectRatio, bounds.X, bounds.Y, bounds.Width, bounds.Height, Rotated, Tint, Padding);
}

public sealed class UITextBox : UIWidget
{
    public UITextInputBuffer Buffer { get; }
    public bool Editing { get; set; }
    public UITextBox(int capacity = 256) => Buffer = new(capacity);
    public override void Draw(UICanvas canvas, UIRect bounds)
    {
        const FontRole role = FontRole.FieldReportBody;
        var theme = canvas.Theme;
        canvas.DrawBox(bounds, theme.RowBackground, Editing ? theme.RowSelectedBorder : theme.RowBorder);
        var inner = bounds.Inset(8, 0);
        var text = Buffer.WrittenSpan;
        int start = 0;
        int cursor = Buffer.CursorIndex;
        while (start < cursor && canvas.MeasureText(role, text[start..cursor], 16) > inner.Width) start++;
        int end = text.Length;
        while (end > cursor && canvas.MeasureText(role, text[start..end], 16) > inner.Width) end--;
        canvas.DrawTextAligned(role, text[start..end], inner, 16, theme.TextPrimary);
        if (Editing)
        {
            float x = inner.X + canvas.MeasureText(role, text[start..cursor], 16);
            canvas.DrawBox(new(x, inner.Center.Y - 9, 1, 18), theme.SelectionAccent, default, 0);
        }
    }
}

/// <summary>Scroll in complete rows. Only fully visible rows are submitted to the draw list.</summary>
public abstract class UIScrollView(float rowHeight) : UIWidget
{
    private UIScrollViewport _scroll;
    private int _count;
    public float RowHeight { get; } = Validate(rowHeight);
    public int Count
    {
        get => _count;
        set { ArgumentOutOfRangeException.ThrowIfNegative(value); _count = value; }
    }
    private static float Validate(float height)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(height);
        return height;
    }

    public int FirstVisible => (int)MathF.Round(_scroll.ScrollOffset / RowHeight);
    public int VisibleCount => Math.Min(Count, (int)MathF.Floor(Bounds.Height / RowHeight));

    private void Configure() => _scroll.Configure(VisibleCount * RowHeight, Count * RowHeight);

    public void ScrollBy(int rows)
    {
        Configure();
        _scroll.ScrollBy(rows * RowHeight);
    }

    public void EnsureVisible(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
        Configure();
        _scroll.EnsureVisible(index * RowHeight, RowHeight);
    }

    public int HitTest(Vector2 point)
    {
        if (Bounds.IsEmpty || !Bounds.Contains(point)) return -1;
        Configure();
        int row = (int)((point.Y - Bounds.Y) / RowHeight);
        return row < VisibleCount ? FirstVisible + row : -1;
    }

    public override void Draw(UICanvas canvas, UIRect bounds)
    {
        Bounds = bounds;
        Configure();
        int first = FirstVisible;
        int visible = VisibleCount;
        for (int i = 0; i < visible; i++)
            DrawRow(canvas, new(bounds.X, bounds.Y + i * RowHeight, bounds.Width, RowHeight), first + i);
    }

    protected abstract void DrawRow(UICanvas canvas, UIRect bounds, int index);
}

public sealed class UIListView(float rowHeight, Func<int, string> label) : UIScrollView(rowHeight)
{
    public int SelectedIndex { get; set; } = -1;
    protected override void DrawRow(UICanvas canvas, UIRect bounds, int index) =>
        canvas.DrawSelectableRow(bounds, label(index), SelectedIndex == index);
}

internal sealed class UIAdjustment(Action<int> onStep)
{
    internal void Step(int direction) => onStep(direction);
}

public readonly partial struct UIButton
{
    public UIButton OnAdjust(Action<int> onStep)
    {
        ArgumentNullException.ThrowIfNull(onStep);
        _node.Detail = new UIAdjustment(onStep);
        return this;
    }
}

public abstract partial class UIScreen
{
    protected UIElement Widget(UIWidget widget, float height)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(height);
        return new(new UINode(this, UIKind.Widget, string.Empty) { Detail = widget, FixedHeight = height });
    }

    protected UIButton ValueSelector(string label, Action<int> step, int capacity = 32) =>
        Button(label).WithValue(capacity).OnAdjust(step).OnActivate(() => step(1));

    protected UIButton Toggle(string label, Action toggle, int capacity = 32) =>
        Button(label).WithValue(capacity).OnAdjust(_ => toggle()).OnActivate(toggle);

    protected UIButton Slider(string label, Func<float> value, float min, float max, float step, Action<float> changed)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(changed);
        ArgumentOutOfRangeException.ThrowIfNotFinite(min);
        ArgumentOutOfRangeException.ThrowIfNotFinite(max);
        ArgumentOutOfRangeException.ThrowIfLessThan(max, min);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(step);
        return ValueSelector(label, direction => changed(Math.Clamp(value() + direction * step, min, max)));
    }
}
