using Smoke.Extensions;
using System.Numerics;
using Smoke.Graphics.Abstractions;

namespace Smoke.UI;

public enum UIAnchor { TopLeft, Center }

public readonly partial struct UIElement
{
    internal UIElement(UINode node) => Node = node;
    internal UINode Node { get; }
    public UIRect Bounds => Node.Bounds;
}

public readonly partial struct UILabel
{
    private readonly UINode _node;
    internal UILabel(UINode node) => _node = node;
    public static implicit operator UIElement(UILabel label) => new(label._node);
    public UIRect Bounds => _node.Bounds;

    public UIElement Fit() => new UIElement(_node).Fit();
    public void Tint(UIColorRgba color)
    {
        if (_node.Value == null) throw new InvalidOperationException("Reserve a label buffer first.");
        _node.Value.Tint = color;
    }

    public UILabel Style(UITextStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        style.Validate();
        _node.TextStyle = style;
        _node.Owner.Invalidate();
        return this;
    }

    public void SetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_node.Value != null) { SetText(text.AsSpan()); return; }
        if (_node.Owner.LayoutFonts != null && _node.Text != text) _node.Owner.Invalidate();
        _node.Text = text;
    }

    public UILabel Buffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _node.Value = new(capacity);
        SetText(_node.Text);
        return this;
    }

    public void SetText(ReadOnlySpan<char> text)
    {
        var value = _node.Value ?? throw new InvalidOperationException("Call Buffer during construction.");
        if (_node.Owner.LayoutFonts != null && !value.Text.SequenceEqual(text)) _node.Owner.Invalidate();
        value.Set(text, FontRole.FieldReportBody);
    }
}

public readonly partial struct UIButton
{
    private readonly UINode _node;
    internal UIButton(UINode node) => _node = node;
    public static implicit operator UIElement(UIButton button) => new(button._node);
    public UIRect Bounds => _node.Bounds;
    public string Text => _node.Text;
    public bool IsEnabled => !_node.Disabled;
    internal UINode Node => _node;

    public UIButton Style(UIButtonStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(style.Label);
        style.Label.Validate();
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(style.FocusAccentWidth);
        _node.TextStyle = style.Label;
        _node.FixedHeight = style.Label.Height;
        _node.FocusAccentWidth = style.FocusAccentWidth;
        _node.HighlightBorder = style.HighlightBorder;
        _node.Owner.Invalidate();
        return this;
    }

    public void SetText(string text)
    {
        if (_node.Owner.LayoutFonts != null && _node.Text != text) _node.Owner.Invalidate();
        _node.Text = text;
    }
    public void Focus() => _node.Owner.Focus(_node);

    public UIButton Width(float width)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(width);
        _node.Width = _node.Dimension(width);
        return this;
    }

    public UIButton WithValue(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _node.Value = new(capacity);
        return this;
    }

    public void SetValue(ReadOnlySpan<char> value, FontRole role = FontRole.FieldReportBody)
    {
        var buffer = _node.Value ?? throw new InvalidOperationException("Reserve value storage with WithValue during construction.");
        buffer.Set(value, role);
    }

    public UIButton Height(float height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _node.FixedHeight = _node.Dimension(height);
        return this;
    }

    public bool IsFocused => _node.Owner.Focused == _node;
    public UIButton OnActivate(Action action)
    {
        _node.Activate = action ?? throw new ArgumentNullException(nameof(action));
        return this;
    }

    public UIButton Enabled(bool enabled)
    {
        _node.Disabled = !enabled;
        if (!enabled) _node.Owner.Disable(_node);
        return this;
    }

    public UIButton Tooltip(string text)
    {
        (_node.Flex ??= new()).Tooltip = text;
        return this;
    }

    public UIButton DefaultFocus()
    {
        _node.InitialFocus = true;
        return this;
    }
}

public readonly struct UIGroup
{
    private readonly UINode _node;
    internal UIGroup(UINode node) => _node = node;
    public static implicit operator UIElement(UIGroup group) => new(group._node);
    public UIElement Height(float height) => new UIElement(_node).Height(height);
    public UIElement Grow(float weight = 1) => new UIElement(_node).Grow(weight);
    public UIGroup Spacing(float value)
    {
        _node.Gap = _node.Dimension(value);
        return this;
    }
}

public readonly struct UIPanel
{
    private readonly UINode _node;
    internal UIPanel(UINode node) => _node = node;
    public static implicit operator UIElement(UIPanel panel) => new(panel._node);
    public UIPanel Style(UIPanelStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(style.Width);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(style.HorizontalPadding);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(style.VerticalPadding);
        _node.Width = style.Width;
        _node.PaddingX = style.HorizontalPadding;
        _node.PaddingY = style.VerticalPadding;
        _node.BackgroundAlpha = style.BackgroundAlpha;
        _node.Owner.Invalidate();
        return this;
    }

    public UIElement Height(float height) => new UIElement(_node).Height(height);
    public UIElement Grow(float weight = 1) => new UIElement(_node).Grow(weight);
    public UIElement Percent(float fraction) => new UIElement(_node).Percent(fraction);
    public UIPanel Border(float thickness)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(thickness);
        (_node.Flex ??= new()).BorderThickness = thickness;
        return this;
    }

    public UIPanel Width(float value)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
        _node.Width = _node.Dimension(value);
        return this;
    }

    public UIPanel Padding(float value)
    {
        _node.PaddingX = _node.PaddingY = _node.Dimension(value);
        return this;
    }

    public UIPanel Anchor(UIAnchor anchor)
    {
        _node.Owner.Invalidate();
        _node.Anchor = anchor;
        return this;
    }
}

internal enum UIKind { Panel, Column, Row, Heading, Label, Button, Spacer, Tab, KeyHint, Stack, Surface, Widget }

internal sealed partial class UINode(UIScreen owner, UIKind kind, string text)
{
    internal readonly UIScreen Owner = owner;
    internal readonly UIKind Kind = kind;
    internal string Text = text;
    internal UITextStyle? TextStyle;
    internal UIValueBuffer? Value;
    internal object? Detail;
    internal int Index = -1;
    internal bool Selected;
    internal byte? BackgroundAlpha;
    internal float FocusAccentWidth;
    internal bool HighlightBorder = true;
    internal UINode? First, Next;
    internal bool Attached, Disabled, InitialFocus;
    internal Action? Activate;
    internal UIAnchor Anchor;
    internal float Width, PaddingX, PaddingY, Gap, Height;
    internal float FixedHeight = 44;
    internal int Count;
    internal UIRect Bounds;

    internal float Dimension(float value)
    {
        if (!float.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value));
        Owner.Invalidate();
        return value;
    }

    internal float Measure()
    {
        float height = Kind switch
        {
            UIKind.Button or UIKind.Tab or UIKind.KeyHint or UIKind.Widget or UIKind.Spacer => FixedHeight,
            UIKind.Heading => TextStyle?.Height ?? 36,
            UIKind.Label => TextStyle?.Height ?? 28,
            _ => 0
        };
        for (var child = First; child != null; child = child.Next)
        {
            float h = child.Measure();
            height = Kind is UIKind.Row or UIKind.Stack ? Math.Max(height, h) : height + h;
        }
        if (Kind == UIKind.Column) height += Gap * Math.Max(0, Count - 1);
        return Height = Flex?.Height ?? (height + 2 * PaddingY);
    }

    internal void Arrange(UIRect area)
    {
        ArrangeChildren(area);
    }

    internal void DrawText(UICanvas canvas)
    {
        var style = TextStyle;
        bool heading = Kind == UIKind.Heading;
        var role = style?.Role ?? (heading ? FontRole.TypewriterHeader : FontRole.FieldReportBody);
        float size = style?.FontSize ?? (heading ? 22 : 16);
        var bounds = Bounds.Inset(style?.HorizontalPadding ?? 0, 0);
        if (bounds.IsEmpty) return;
        if (style?.TopInset is float top) bounds = bounds with { Y = bounds.Y + top };
        var color = (Disabled ? UITextTone.Muted : style?.Tone) switch
        {
            UITextTone.Accent => canvas.Theme.TextAccent,
            UITextTone.Muted => canvas.Theme.TextMuted,
            _ => canvas.Theme.TextPrimary
        };
        ReadOnlySpan<char> label = Kind != UIKind.Button && Value != null ? Value.Text : Text;
        if ((Value?.Tint ?? style?.Color) is { } tint) color = tint;
        if (style?.Truncate != false)
            label = canvas.TruncateToFit(role, label, bounds.Width, size, canvas.GetScratchSpan());
        canvas.DrawTextAligned(role, label, bounds, size, color,
            style?.Align ?? UIHorizontalAlign.Center, verticalCenter: style?.TopInset == null);
    }

    internal void Draw(UICanvas canvas)
    {
        if (Bounds.IsEmpty) return;
        if (Kind == UIKind.Widget) ((UIWidget)Detail!).Draw(canvas, Bounds);
        if (Kind == UIKind.Surface) ((UISurface)Detail!).Draw(canvas, Bounds);
        if (Kind == UIKind.Panel) canvas.DrawPanel(Bounds, BackgroundAlpha, Flex?.BorderThickness);
        if (Kind == UIKind.Tab) UITab.Draw(canvas, this, (UITabStyle)Detail!);
        if (Kind == UIKind.KeyHint) UIKeyHint.Draw(canvas, this, (UIKeyHintStyle)Detail!);
        if (Kind == UIKind.Button) Owner.DrawButton(canvas, new UIButton(this));
        if (Kind is UIKind.Label or UIKind.Heading) DrawText(canvas);
        for (var child = First; child != null; child = child.Next)
            child.Draw(canvas);
    }
}

/// <summary>Retained menu. Call Layout before processing input and Draw on the same thread.</summary>
public abstract partial class UIScreen
{
    private int _buttonCount;
    private readonly List<UINode> _buttons = [];
    private List<UINode>? _tabs;
    private UINode? _root, _pressed;
    private UIRect _viewport;
    private bool _dirty = true;
    private UIScreen? _modal;
    private UINode? _hover;
    internal UINode? Focused { get; private set; }

    protected abstract UIElement Build();

    /// <summary>Override to draw a button using the same bounds and focus used for input.</summary>
    protected internal virtual void DrawButton(UICanvas canvas, UIButton button)
    {
        var theme = canvas.Theme;
        var bounds = button.Bounds;
        var node = button.Node;
        canvas.DrawBox(bounds, button.IsFocused ? theme.RowSelectedBackground : theme.RowBackground,
            button.IsFocused && node.HighlightBorder ? theme.RowSelectedBorder : theme.RowBorder, theme.RowBorderThickness);
        if (button.IsFocused && node.FocusAccentWidth > 0)
            canvas.DrawBox(bounds with { Width = Math.Min(bounds.Width, node.FocusAccentWidth) },
                theme.SelectionAccent, theme.SelectionAccent, 0);
        node.DrawText(canvas);
        if (node.Value is { } value && !value.Text.IsEmpty)
        {
            var inner = bounds.Inset(node.TextStyle?.HorizontalPadding ?? 0, 0);
            canvas.DrawTextAligned(value.Role, value.Text, inner, node.TextStyle?.FontSize ?? 16,
                button.IsFocused ? theme.TextAccent : theme.TextPrimary, UIHorizontalAlign.Right);
        }
    }

    protected UIButton Button(string text)
    {
        _buttonCount++;
        return new(new(this, UIKind.Button, text));
    }
    protected UILabel Heading(string text) => new(new(this, UIKind.Heading, text));
    protected UILabel Label(string text) => new(new(this, UIKind.Label, text));
    protected UIElement Surface(UISurface surface, UIElement child)
    {
        var node = Group(UIKind.Surface, [child]);
        node.Detail = surface;
        return new(node);
    }

    protected UIPanel Panel(UIElement child) => new(Group(UIKind.Panel, [child]));
    protected UIGroup Row(params ReadOnlySpan<UIElement> children) => new(Group(UIKind.Row, children));
    protected UIGroup Column(params ReadOnlySpan<UIElement> children) => new(Group(UIKind.Column, children));

    private UINode Group(UIKind kind, ReadOnlySpan<UIElement> children)
    {
        var group = new UINode(this, kind, string.Empty);
        UINode? last = null;
        foreach (var element in children)
        {
            var child = element.Node;
            Attach(child);
            if (last == null) group.First = child;
            else last.Next = child;
            last = child;
            group.Count++;
        }
        return group;
    }

    private void Attach(UINode node)
    {
        if (node == null || node.Owner != this || node.Attached)
            throw new InvalidOperationException("Each element must appear once in its own screen.");
        node.Attached = true;
    }

    private void Register(UINode node)
    {
        if (node.Kind == UIKind.Button)
        {
            node.Index = _buttons.Count;
            _buttons.Add(node);
        }
        if (node.Kind == UIKind.Tab)
        {
            _tabs ??= [];
            node.Index = _tabs.Count;
            _tabs.Add(node);
        }
        for (var child = node.First; child != null; child = child.Next)
            Register(child);
    }

    internal void Invalidate() => _dirty = true;

    internal void Focus(UINode node)
    {
        if (!node.Disabled && node.Index >= 0) Focused = node;
    }

    internal void Disable(UINode node)
    {
        if (_pressed == node) _pressed = null;
        if (_hover == node) _hover = null;
        if (Focused == node) MoveFocus(1);
    }

    /// <summary>Builds once, then recomputes geometry only after layout or viewport changes.</summary>
    public void Layout(UIRect viewport, MsdfFontAtlasSet? fonts = null)
    {
        if (fonts != LayoutFonts)
        {
            LayoutFonts = fonts;
            _dirty = true;
        }
        if (_root == null)
        {
            var root = Build().Node;
            Attach(root);
            _root = root;
            _buttons.EnsureCapacity(_buttonCount);
            Register(root);
        }
        if (_dirty || viewport != _viewport)
        {
            _viewport = viewport;
            _root.Measure();
            _root.Arrange(viewport);
            _dirty = false;
        }
        if (Focused == null && _buttons.Count != 0) ResetFocus();
        _modal?.Layout(viewport, fonts);
    }

    public void ResetFocus()
    {
        CancelPointer();
        Focused = _buttons.Find(static b => b.InitialFocus && !b.Disabled)
            ?? _buttons.Find(static b => !b.Disabled);
    }

    /// <summary>Move in declaration order, wrapping past either end and skipping disabled buttons.</summary>
    public void MoveFocus(int direction)
    {
        if (_modal != null) { _modal.MoveFocus(direction); return; }
        if (direction == 0) return;
        int index = Focused == null ? (direction > 0 ? -1 : 0) : Focused.Index;
        Focused = null;
        for (int i = 0; i < _buttons.Count; i++)
        {
            index = SelectionNavigation.Wrap(index, Math.Sign(direction), _buttons.Count);
            if (!_buttons[index].Disabled)
            {
                Focused = _buttons[index];
                break;
            }
        }
    }

    public void Activate() { if (_modal != null) _modal.Activate(); else Focused?.Activate?.Invoke(); }

    public int FocusedIndex => _modal?.FocusedIndex ?? Focused?.Index ?? -1;
    public int HitTest(Vector2 point) => _modal?.HitTest(point) ?? Hit(point)?.Index ?? -1;

    public int HitTab(Vector2 point)
    {
        if (_modal != null) return _modal.HitTab(point);
        if (_tabs != null && _viewport.Contains(point))
            foreach (var tab in _tabs)
                if (!tab.Bounds.IsEmpty && tab.Bounds.Contains(point)) return tab.Index;
        return -1;
    }

    public bool ActivateAt(Vector2 point)
    {
        if (_modal != null) return _modal.ActivateAt(point);
        int tab = HitTab(point);
        if (tab >= 0)
        {
            _tabs![tab].Activate?.Invoke();
            return true;
        }
        if (Hit(point) is not { } target) return false;
        Focused = target;
        ActivateAtX(point.X);
        return true;
    }

    public void ActivateAtX(float x)
    {
        if (_modal != null) { _modal.ActivateAtX(x); return; }
        if (Focused?.Detail is UIAdjustment adjustment)
            adjustment.Step(x < Focused.Bounds.Center.X ? -1 : 1);
        else Activate();
    }

    public bool Adjust(int direction)
    {
        if (_modal != null) return _modal.Adjust(direction);
        if (Focused?.Detail is not UIAdjustment adjustment || direction == 0) return false;
        adjustment.Step(Math.Sign(direction));
        return true;
    }

    private UINode? Hit(Vector2 point)
    {
        if (!_viewport.Contains(point) || _viewport.IsEmpty) return null;
        foreach (var button in _buttons)
            if (!button.Disabled && !button.Bounds.IsEmpty && button.Bounds.Contains(point))
                return button;
        return null;
    }

    public void PointerDown(Vector2 point)
    {
        if (_modal != null) { _modal.PointerDown(point); return; }
        int tab = HitTab(point);
        _pressed = tab >= 0 ? _tabs![tab] : Hit(point);
        if (_pressed?.Kind == UIKind.Button) Focused = _pressed;
    }

    /// <summary>Discard an unfinished press when the screen or window loses focus.</summary>
    public void CancelPointer() { _pressed = _hover = null; _modal?.CancelPointer(); }

    public void PointerUp(Vector2 point)
    {
        if (_modal != null) { _modal.PointerUp(point); return; }
        var pressed = _pressed;
        _pressed = null;
        if (pressed == null || pressed.Disabled) return;
        if (pressed.Kind == UIKind.Tab ? HitTab(point) == pressed.Index : pressed == Hit(point))
            ActivateAt(point);
    }

    public void ShowModal(UIScreen? modal)
    {
        for (var current = modal; current != null; current = current._modal)
            if (current == this) throw new ArgumentException("Modal cycle.", nameof(modal));
        CancelPointer();
        _modal = modal;
        _modal?.Layout(_viewport, LayoutFonts);
    }

    public void PointerMove(Vector2 point)
    {
        if (_modal != null) { _modal.PointerMove(point); return; }
        _hover = Hit(point);
        if (_hover != null) Focused = _hover;
    }

    public void Draw(UICanvas canvas)
    {
        _root?.Draw(canvas);
        if (_modal != null) { _modal.Draw(canvas); return; }
        if (_hover?.Flex?.Tooltip is { Length: > 0 } text)
        {
            var bounds = _hover.Bounds;
            var width = Math.Min(_viewport.Width, canvas.MeasureText(FontRole.FieldReportBody, text, 14) + 16);
            float y = bounds.Bottom + 30 <= _viewport.Bottom ? bounds.Bottom : bounds.Top - 30;
            var box = new UIRect(Math.Min(bounds.X, _viewport.Right - width), Math.Max(y, _viewport.Top), width, 30);
            canvas.DrawPanel(box);
            canvas.DrawTextAligned(FontRole.FieldReportBody, text, box, 14, canvas.Theme.TextPrimary, UIHorizontalAlign.Center);
        }
    }

    public void Draw(UIDrawList list, MsdfFontAtlasSet fonts, UITheme? theme = null) =>
        Draw(new UICanvas(list, fonts, theme));
}
