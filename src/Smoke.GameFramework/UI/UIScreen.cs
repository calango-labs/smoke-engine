using System.Numerics;
using Smoke.Graphics.Abstractions;

namespace Smoke.UI;

public enum UIAnchor { TopLeft, Center }

public readonly struct UIElement
{
    internal UIElement(UINode node) => Node = node;
    internal UINode Node { get; }
    public UIRect Bounds => Node.Bounds;
}

public readonly struct UIButton
{
    private readonly UINode _node;
    internal UIButton(UINode node) => _node = node;
    public static implicit operator UIElement(UIButton button) => new(button._node);
    public UIRect Bounds => _node.Bounds;
    public string Text => _node.Text;
    public bool IsEnabled => !_node.Disabled;
    public UIButton Height(float height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _node.ButtonHeight = _node.Dimension(height);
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
    public UIPanel Width(float value)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
        _node.Width = _node.Dimension(value);
        return this;
    }

    public UIPanel Padding(float value)
    {
        _node.Padding = _node.Dimension(value);
        return this;
    }

    public UIPanel Anchor(UIAnchor anchor)
    {
        _node.Owner.Invalidate();
        _node.Anchor = anchor;
        return this;
    }
}

internal enum UIKind { Panel, Column, Row, Heading, Label, Button }

internal sealed class UINode(UIScreen owner, UIKind kind, string text)
{
    internal readonly UIScreen Owner = owner;
    internal readonly UIKind Kind = kind;
    internal readonly string Text = text;
    internal UINode? First, Next;
    internal bool Attached, Disabled, InitialFocus;
    internal Action? Activate;
    internal UIAnchor Anchor;
    internal float Width, Padding, Gap, Height;
    internal float ButtonHeight = 44;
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
            UIKind.Button => ButtonHeight,
            UIKind.Heading => 36,
            UIKind.Label => 28,
            _ => 0
        };
        for (var child = First; child != null; child = child.Next)
        {
            float h = child.Measure();
            height = Kind == UIKind.Row ? Math.Max(height, h) : height + h;
        }
        if (Kind == UIKind.Column) height += Gap * Math.Max(0, Count - 1);
        return Height = height + 2 * Padding;
    }

    internal void Arrange(UIRect area)
    {
        float width = Width > 0 ? Math.Min(area.Width, Width) : area.Width;
        Bounds = Anchor == UIAnchor.Center
            ? new(area.Center.X - width / 2, area.Center.Y - Height / 2, width, Height)
            : new(area.X, area.Y, width, Height);
        if (First == null) return;

        var inner = Bounds.Inset(Padding);
        bool row = Kind == UIKind.Row;
        float cell = row ? Math.Max(0, inner.Width - Gap * (Count - 1)) / Count : inner.Width;
        float x = inner.X, y = inner.Y;
        for (var child = First; child != null; child = child.Next)
        {
            child.Arrange(new(x, y, cell, child.Height));
            if (row) x += cell + Gap;
            else y += child.Height + Gap;
        }
    }

    internal void Draw(UICanvas canvas)
    {
        if (Bounds.IsEmpty) return;
        var theme = canvas.Theme;
        if (Kind == UIKind.Panel) canvas.DrawPanel(Bounds);
        if (Kind == UIKind.Button) Owner.DrawButton(canvas, new UIButton(this));
        if (Kind is UIKind.Label or UIKind.Heading)
        {
            bool heading = Kind == UIKind.Heading;
            var role = heading ? FontRole.TypewriterHeader : FontRole.FieldReportBody;
            float size = heading ? 22 : 16;
            var label = canvas.TruncateToFit(role, Text, Bounds.Width, size, canvas.GetScratchSpan());
            canvas.DrawTextAligned(role, label, Bounds, size,
                theme.TextPrimary, UIHorizontalAlign.Center);
        }
        for (var child = First; child != null; child = child.Next)
            child.Draw(canvas);
    }
}

/// <summary>Retained menu. Call Layout before processing input and Draw on the same thread.</summary>
public abstract class UIScreen
{
    private readonly List<UINode> _buttons = [];
    private UINode? _root, _pressed;
    private UIRect _viewport;
    private bool _dirty = true;
    internal UINode? Focused { get; private set; }

    protected abstract UIElement Build();

    /// <summary>Override to draw a button using the same bounds and focus used for input.</summary>
    protected internal virtual void DrawButton(UICanvas canvas, UIButton button)
    {
        var theme = canvas.Theme;
        var bounds = button.Bounds;
        canvas.DrawBox(bounds, button.IsFocused ? theme.RowSelectedBackground : theme.RowBackground,
            button.IsFocused ? theme.RowSelectedBorder : theme.RowBorder, theme.RowBorderThickness);
        const FontRole role = FontRole.FieldReportBody;
        var label = canvas.TruncateToFit(role, button.Text, bounds.Width, 16, canvas.GetScratchSpan());
        canvas.DrawTextAligned(role, label, bounds, 16,
            button.IsEnabled ? theme.TextPrimary : theme.TextMuted, UIHorizontalAlign.Center);
    }

    protected UIButton Button(string text) => new(new(this, UIKind.Button, text));
    protected UIElement Heading(string text) => new(new(this, UIKind.Heading, text));
    protected UIElement Label(string text) => new(new(this, UIKind.Label, text));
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
        if (node.Kind == UIKind.Button) _buttons.Add(node);
        for (var child = node.First; child != null; child = child.Next)
            Register(child);
    }

    internal void Invalidate() => _dirty = true;

    internal void Disable(UINode node)
    {
        if (_pressed == node) _pressed = null;
        if (Focused == node) MoveFocus(1);
    }

    /// <summary>Builds once, then recomputes geometry only after layout or viewport changes.</summary>
    public void Layout(UIRect viewport)
    {
        if (_root == null)
        {
            var root = Build().Node;
            Attach(root);
            _root = root;
            Register(root);
        }
        if (_dirty || viewport != _viewport)
        {
            _viewport = viewport;
            _root.Measure();
            _root.Arrange(viewport);
            _dirty = false;
        }
        if (Focused == null) ResetFocus();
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
        if (direction == 0) return;
        int index = Focused == null ? (direction > 0 ? -1 : 0) : _buttons.IndexOf(Focused);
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

    public void Activate() => Focused?.Activate?.Invoke();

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
        _pressed = Hit(point);
        if (_pressed != null) Focused = _pressed;
    }

    /// <summary>Discard an unfinished press when the screen or window loses focus.</summary>
    public void CancelPointer() => _pressed = null;

    public void PointerUp(Vector2 point)
    {
        var pressed = _pressed;
        _pressed = null;
        if (pressed != null && pressed == Hit(point)) pressed.Activate?.Invoke();
    }

    public void Draw(UICanvas canvas) => _root?.Draw(canvas);
}
