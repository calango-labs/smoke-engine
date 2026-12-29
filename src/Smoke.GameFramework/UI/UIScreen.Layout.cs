using Smoke.Extensions;
using Smoke.Graphics.Abstractions;

namespace Smoke.UI;

public enum UIAlign { Start, Center, End }

internal sealed class UIFlex
{
    internal float? Height, Percent, BorderThickness;
    internal float Weight, Minimum, Maximum = float.MaxValue;
    internal UIAlign Align;
    internal string? Tooltip;
    internal bool Fit;
}

public readonly partial struct UIElement
{
    private UIFlex Flex
    {
        get
        {
            Node.Owner.Invalidate();
            return Node.Flex ??= new();
        }
    }

    public UIElement Width(float width)
    {
        Node.Width = Node.Dimension(width);
        Node.Owner.Invalidate();
        return this;
    }

    public UIElement Height(float value)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(value);
        Flex.Height = value;
        return this;
    }

    public UIElement Grow(float weight = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(weight);
        Flex.Weight = weight;
        return this;
    }

    /// <summary>Width as a fraction of the parent content width, in the range 0 to 1.</summary>
    public UIElement Percent(float fraction)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(fraction);
        ArgumentOutOfRangeException.ThrowIfNegative(fraction);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fraction, 1f);
        Flex.Percent = fraction;
        Flex.Fit = false;
        return this;
    }

    public UIElement Fit()
    {
        Flex.Percent = null;
        Flex.Fit = true;
        return this;
    }

    public UIElement MinWidth(float width)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(width);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, Flex.Maximum);
        Flex.Minimum = width;
        return this;
    }

    public UIElement MaxWidth(float width)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(width);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, Flex.Minimum);
        Flex.Maximum = width;
        return this;
    }

    public UIElement Align(UIAlign align)
    {
        Flex.Align = align;
        return this;
    }
}

internal sealed partial class UINode
{
    internal UIFlex? Flex;

    private float NaturalWidth()
    {
        if (Width > 0) return Width;
        float result = 0;
        for (var child = First; child != null; child = child.Next)
        {
            var w = child.NaturalWidth();
            result = Kind == UIKind.Row ? result + w : Math.Max(result, w);
        }
        if (Kind == UIKind.Row) result += Gap * Math.Max(Count - 1, 0);
        if (Kind is UIKind.Heading or UIKind.Label or UIKind.Button)
        {
            var fonts = Owner.LayoutFonts ?? throw new InvalidOperationException("Text fit requires font metrics in Layout.");
            bool heading = Kind == UIKind.Heading;
            var metrics = fonts.GetMetrics(TextStyle?.Role ?? (heading ? FontRole.TypewriterHeader : FontRole.FieldReportBody));
            ReadOnlySpan<char> label = Kind == UIKind.Button || Value == null ? Text : Value.Text;
            result = UITextMetrics.Measure(label, TextStyle?.FontSize ?? (heading ? 22 : 16), metrics)
                + 2 * (TextStyle?.HorizontalPadding ?? 0);
        }
        return result + 2 * PaddingX;
    }

    private float ResolveWidth(float available)
    {
        float w = Width > 0 ? Width : available;
        if (Flex is { } flex)
        {
            if (flex.Percent is float fraction) w = fraction * available;
            if (flex.Fit) w = NaturalWidth();
            w = Math.Clamp(w, flex.Minimum, flex.Maximum);
        }
        return Math.Min(available, w);
    }

    private bool IsFlexibleWidth => Flex?.Weight > 0 || (Width == 0 && Flex?.Percent == null && Flex?.Fit != true);
    private float RowWeight => Flex?.Weight > 0 ? Flex.Weight : 1;

    // Only constrained rows need a search. Total width is monotonic in the width per weight unit.
    private float ConstrainedUnit(float available)
    {
        float low = 0, high = available;
        for (var c = First; c != null; c = c.Next)
            if (c.IsFlexibleWidth) high = Math.Max(high, available / c.RowWeight);
        for (int i = 0; i < 32; i++)
        {
            float unit = low + (high - low) / 2;
            if (unit == low || unit == high) break;
            float total = 0;
            for (var c = First; c != null; c = c.Next)
            {
                if (!c.IsFlexibleWidth) continue;
                float width = unit * c.RowWeight;
                total += c.Flex is { } flex ? Math.Clamp(width, flex.Minimum, flex.Maximum) : width;
            }
            if (total == available) return unit;
            if (total > available) high = unit;
            else low = unit;
        }
        return low;
    }

    private void ArrangeChildren(UIRect area, float? resolvedWidth = null)
    {
        float w = resolvedWidth ?? ResolveWidth(area.Width);
        float h = Flex?.Weight > 0 ? area.Height : Height;
        float x = Anchor == UIAnchor.Center || Flex?.Align == UIAlign.Center ? area.Center.X - w / 2 :
            Flex?.Align == UIAlign.End ? area.Right - w : area.X;
        Bounds = new(x, Anchor == UIAnchor.Center ? area.Center.Y - h / 2 : area.Y, w, h);
        if (Kind == UIKind.Widget) ((UIWidget)Detail!).Bounds = Bounds;
        if (First == null) return;
        var inner = Bounds.Inset(PaddingX, PaddingY);
        if (Kind is UIKind.Panel or UIKind.Surface or UIKind.Stack)
        {
            for (var child = First; child != null; child = child.Next)
                child.Arrange(inner);
            return;
        }
        bool row = Kind == UIKind.Row;
        float available = Math.Max(0, (row ? inner.Width : inner.Height) - Gap * (Count - 1));
        float fixedSize = 0, weights = 0;
        for (var c = First; c != null; c = c.Next)
        {
            if (c.Flex?.Weight > 0) weights += c.Flex.Weight;
            else if (!row) fixedSize += c.Height;
            else if (c.Width > 0 || c.Flex?.Percent != null || c.Flex?.Fit == true)
                fixedSize += c.ResolveWidth(available);
            else weights++;
        }
        float unit = weights > 0 ? Math.Max(0, available - fixedSize) / weights : 0;
        float cursor = 0;
        bool equal = row && fixedSize == 0 && weights == Count;
        if (row)
        {
            for (var c = First; c != null; c = c.Next)
            {
                if (c.Flex is not { } flex) continue;
                if (flex.Weight > 0 && flex.Weight != 1) equal = false;
                if (!c.IsFlexibleWidth) continue;
                float target = unit * c.RowWeight;
                if (target >= flex.Minimum && target <= flex.Maximum) continue;
                equal = false;
                unit = ConstrainedUnit(Math.Max(0, available - fixedSize));
                break;
            }
        }
        int index = 0;
        for (var c = First; c != null; c = c.Next)
        {
            float size = c.Flex?.Weight > 0 ? unit * c.Flex.Weight : !row ? c.Height :
                c.Width > 0 || c.Flex?.Percent != null || c.Flex?.Fit == true ? c.ResolveWidth(available) : unit;
            if (row)
            {
                if (c.Flex is { } flex) size = Math.Clamp(size, flex.Minimum, flex.Maximum);
                float start = equal ? index * (unit + Gap) : cursor;
                c.ArrangeChildren(new(inner.X + start, inner.Y, size, inner.Height), size);
            }
            else c.Arrange(new(inner.X, inner.Y + cursor, inner.Width, size));
            cursor += size + Gap;
            index++;
        }
    }
}

public abstract partial class UIScreen
{
    internal MsdfFontAtlasSet? LayoutFonts { get; private set; }
    protected UIElement Stack(params ReadOnlySpan<UIElement> children) => new(Group(UIKind.Stack, children));
    protected UIElement Inset(UIElement child, float horizontal, float vertical = 0)
    {
        var node = Group(UIKind.Stack, [child]);
        node.PaddingX = node.Dimension(horizontal);
        node.PaddingY = node.Dimension(vertical);
        return new(node);
    }

    protected UIElement Spacer() => Spacer(0);
}

public sealed class UISurface
{
    public UIColorRgba Fill { get; set; }
    public UIColorRgba Border { get; set; }
    public float BorderThickness { get; set; }
    internal void Draw(UICanvas canvas, UIRect bounds) => canvas.DrawBox(bounds, Fill, Border, BorderThickness);
}
