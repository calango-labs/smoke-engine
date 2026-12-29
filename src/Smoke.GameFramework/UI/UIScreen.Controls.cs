using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.UI;

/// <summary>Storage is reserved at construction so formatted spans can be reused immediately.</summary>
internal sealed class UIValueBuffer(int capacity)
{
    private readonly char[] _buffer = new char[capacity];
    private int _length;
    internal UIColorRgba? Tint;
    internal FontRole Role { get; private set; }
    internal ReadOnlySpan<char> Text => _buffer.AsSpan(0, _length);

    internal void Set(ReadOnlySpan<char> text, FontRole role)
    {
        text.CopyTo(_buffer);
        _length = text.Length;
        Role = role;
    }
}

public sealed record UITabStyle(float Height, float FontSize, float BorderThickness, float SelectedBorderThickness);

/// <summary>A tab is selected independently of keyboard focus in the page content.</summary>
public readonly struct UITab
{
    private readonly UINode _node;
    internal UITab(UINode node) => _node = node;
    public static implicit operator UIElement(UITab tab) => new(tab._node);
    public UIRect Bounds => _node.Bounds;
    public void SetText(string text) => _node.Text = text;
    public UITab OnActivate(Action action)
    {
        _node.Activate = action;
        return this;
    }
    public void Select(bool selected) => _node.Selected = selected;

    internal static void Draw(UICanvas canvas, UINode node, UITabStyle style)
    {
        var theme = canvas.Theme;
        canvas.DrawBox(node.Bounds, node.Selected ? theme.RowSelectedBackground : theme.RowBackground,
            node.Selected ? theme.TextAccent : theme.RowBorder,
            node.Selected ? style.SelectedBorderThickness : style.BorderThickness);
        canvas.DrawTextAligned(FontRole.TypewriterHeader, node.Text, node.Bounds, style.FontSize,
            node.Selected ? theme.TextAccent : theme.TextPrimary, UIHorizontalAlign.Center);
    }
}

public sealed record UIKeyHintStyle(
    float Height, float HorizontalPadding, float VerticalPadding, float MinimumKeyWidth,
    float KeyPadding, float Gap, float KeyFontSize, float DescriptionFontSize,
    float DescriptionTop, UIColorRgba KeyColor, byte BorderAlpha);

/// <summary>A measured key cap followed by a description. Empty slots retain their grid position.</summary>
public readonly struct UIKeyHint
{
    private readonly UINode _node;
    internal UIKeyHint(UINode node) => _node = node;
    public static implicit operator UIElement(UIKeyHint hint) => new(hint._node);
    public void Set(ReadOnlySpan<char> key, string description)
    {
        _node.Value!.Set(key, FontRole.AnalogTabularNumber);
        _node.Text = description;
    }

    public void Clear() => _node.Text = string.Empty;

    internal static void Draw(UICanvas canvas, UINode node, UIKeyHintStyle style)
    {
        if (node.Text.Length == 0) return;
        var theme = canvas.Theme;
        var cell = node.Bounds;
        var key = node.Value!;
        canvas.DrawBox(cell, theme.RowBackground, theme.RowBorder.WithAlpha(style.BorderAlpha), 1);
        float width = Math.Max(style.MinimumKeyWidth,
            canvas.MeasureText(key.Role, key.Text, style.KeyFontSize) + 2 * style.KeyPadding);
        var inner = cell.Inset(style.HorizontalPadding, style.VerticalPadding);
        if (inner.IsEmpty) return;
        var cap = inner with { Width = Math.Min(width, inner.Width) };
        canvas.DrawBox(cap, theme.TextPrimary, theme.TextPrimary, 0);
        var keyText = canvas.TruncateToFit(key.Role, key.Text, cap.Width, style.KeyFontSize, canvas.GetScratchSpan());
        canvas.DrawTextAligned(key.Role, keyText, cap, style.KeyFontSize, style.KeyColor, UIHorizontalAlign.Center);
        float x = cap.Right + style.Gap;
        if (x >= inner.Right) return;
        const FontRole body = FontRole.FieldReportBody;
        var text = canvas.TruncateToFit(body, node.Text, inner.Right - x, style.DescriptionFontSize, canvas.GetScratchSpan());
        canvas.DrawText(body, text, new Vector2(x, cell.Y + style.DescriptionTop), style.DescriptionFontSize, theme.TextPrimary);
    }
}

public abstract partial class UIScreen
{
    protected UIElement Spacer(float height)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(height);
        return new(new UINode(this, UIKind.Spacer, string.Empty) { FixedHeight = height });
    }

    protected UITab Tab(string text, UITabStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(style.Height);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(style.FontSize);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(style.BorderThickness);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(style.SelectedBorderThickness);
        return new(new UINode(this, UIKind.Tab, text) { FixedHeight = style.Height, Detail = style });
    }

    protected UIKeyHint KeyHint(UIKeyHintStyle style, int keyCapacity)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keyCapacity);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(style.Height);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(style.KeyFontSize);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(style.DescriptionFontSize);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(style.HorizontalPadding);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(style.VerticalPadding);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(style.MinimumKeyWidth);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(style.KeyPadding);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(style.Gap);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(style.DescriptionTop);
        return new(new UINode(this, UIKind.KeyHint, string.Empty)
        {
            FixedHeight = style.Height, Detail = style, Value = new(keyCapacity)
        });
    }

    /// <summary>Fill equal-width columns from top to bottom, retaining the order of the supplied elements.</summary>
    protected UIGroup Grid(int rowsPerColumn, float columnGap, float rowGap, params ReadOnlySpan<UIElement> children)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowsPerColumn);
        var columns = new UIElement[children.IsEmpty ? 0 : 1 + (children.Length - 1) / rowsPerColumn];
        for (int i = 0; i < columns.Length; i++)
        {
            var remaining = children[(i * rowsPerColumn)..];
            columns[i] = Column(remaining[..Math.Min(rowsPerColumn, remaining.Length)]).Spacing(rowGap);
        }
        return Row(columns).Spacing(columnGap);
    }
}
