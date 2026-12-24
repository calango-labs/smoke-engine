using Smoke.Graphics.Abstractions;
using Smoke.Platform;
using System.Numerics;

namespace Smoke.Runtime;

/// <summary>Menu palette in linear RGB with straight alpha.</summary>
public readonly record struct RuntimeMenuStyle(
    Vector4 Backdrop, Vector4 Panel, Vector4 Button, Vector4 SelectedButton,
    Vector4 Text, Vector4 Hint, Vector4 Accent)
{
    public static RuntimeMenuStyle Default { get; } = new(
        new(0.006f, 0.011f, 0.014f, 0.68f), new(0.017f, 0.029f, 0.034f, 1),
        new(0.031f, 0.050f, 0.054f, 1), new(0.057f, 0.138f, 0.109f, 1),
        new(0.86f, 0.92f, 0.89f, 1), new(0.36f, 0.47f, 0.43f, 1), new(0.25f, 0.72f, 0.51f, 1));
}

/// <summary>A selectable menu label and its application-defined action.</summary>
public readonly record struct RuntimeMenuItem<TAction>(string Label, TAction Action, string? Value = null)
    where TAction : struct, Enum;

/// <summary>A vertical menu page with optional read-only text, keyboard navigation, and pointer selection.</summary>
public sealed class RuntimeMenuPage<TAction> where TAction : struct, Enum
{
    private const float RowHeight = 48;
    private const float RowStride = 56;
    private const float Padding = 24;
    private const float BodyTop = 80;
    private const float BodyLineHeight = 23;
    private readonly string _title;
    private readonly RuntimeMenuItem<TAction>[] _items;
    private readonly string[] _body;
    private readonly string _hint;
    private readonly RuntimeMenuStyle _style;
    private ViewportOverlayRectangle[] _rectangles = new ViewportOverlayRectangle[256];
    private int _rectangleCount;
    private float _panelWidth;
    private readonly float _panelHeight;
    private readonly float _firstRow;
    private (uint Width, uint Height) _size;
    private Vector2 _origin;
    private float _scale;
    private int _selected;
    private int _pressed = -1;
    private bool _dirty = true;

    /// <summary>Labels use the built-in uppercase bitmap font, covering ASCII letters, digits and basic punctuation.</summary>
    public RuntimeMenuPage(string title, ReadOnlySpan<RuntimeMenuItem<TAction>> items, string hint = "UP / DOWN   ENTER",
        RuntimeMenuStyle? style = null, ReadOnlySpan<string> body = default, TAction? escapeAction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(hint);
        if (items.IsEmpty)
            throw new ArgumentException("A menu needs at least one item.", nameof(items));
        _title = title;
        _items = items.ToArray();
        _body = body.ToArray();
        _hint = hint;
        _style = style ?? RuntimeMenuStyle.Default;
        EscapeAction = escapeAction;

        var contentWidth = Math.Max(title.Length * 24f, hint.Length * 12f);
        foreach (var item in _items)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(item.Label, nameof(items));
            contentWidth = Math.Max(contentWidth, ItemWidth(item));
        }
        foreach (var line in _body)
        {
            ArgumentNullException.ThrowIfNull(line, nameof(body));
            contentWidth = Math.Max(contentWidth, line.Length * 12f);
        }
        _panelWidth = Math.Max(360, contentWidth + Padding * 2);
        _firstRow = BodyTop + 6 + _body.Length * BodyLineHeight;
        _panelHeight = _firstRow + RowStride * _items.Length + 44;
    }

    internal TAction? EscapeAction { get; }

    /// <summary>Updates the value shown beside each row with this action while preserving the selection.</summary>
    public void SetValue(TAction action, string? value)
    {
        for (var index = 0; index < _items.Length; index++)
        {
            var item = _items[index];
            if (!EqualityComparer<TAction>.Default.Equals(item.Action, action) || item.Value == value)
                continue;
            item = item with { Value = value };
            _items[index] = item;
            var requiredWidth = ItemWidth(item) + Padding * 2;
            if (requiredWidth > _panelWidth)
            {
                _panelWidth = requiredWidth;
                _pressed = -1;
            }
            _dirty = true;
        }
    }

    private static float ItemWidth(RuntimeMenuItem<TAction> item) =>
        item.Label.Length * 18f + 36 + (string.IsNullOrEmpty(item.Value) ? 0 : 24 + Math.Max(3, item.Value.Length) * 12f);

    internal void Activate(bool resetSelection)
    {
        if (resetSelection)
            _selected = 0;
        _pressed = -1;
        _scale = 0;
        _dirty = true;
    }

    internal TAction? ProcessNavigationAction(RuntimeMenuInputAction menuAction)
    {
        switch (menuAction)
        {
            case RuntimeMenuInputAction.NavigateUp:
                Select(_selected == 0 ? _items.Length - 1 : _selected - 1);
                break;
            case RuntimeMenuInputAction.NavigateDown:
                Select((_selected + 1) % _items.Length);
                break;
            case RuntimeMenuInputAction.Confirm:
                _pressed = -1;
                return _items[_selected].Action;
        }
        return null;
    }

    internal TAction? ProcessPointerOrFocusInput(in InputEvent input)
    {
        switch (input.Kind)
        {
            case InputEventKind.Focus when !input.IsDown:
                _pressed = -1;
                break;
            case InputEventKind.MousePosition:
                var hovered = HitTest(input.X, input.Y);
                if (hovered >= 0)
                    Select(hovered);
                break;
            case InputEventKind.MouseButton when RuntimeMenuBindings.IsPointerPrimaryButton(in input):
                var target = HitTest(input.X, input.Y);
                if (input.IsDown)
                {
                    _pressed = target;
                    if (target >= 0)
                        Select(target);
                }
                else
                {
                    var activated = target >= 0 && target == _pressed;
                    _pressed = -1;
                    if (activated)
                        return _items[target].Action;
                }
                break;
        }
        return null;
    }

    internal void Draw(IViewportRenderer renderer, uint width, uint height)
    {
        if (width == 0 || height == 0)
        {
            _scale = 0;
            _pressed = -1;
            _dirty = true;
            return;
        }
        if (!_dirty && _size == (width, height))
            return;
        if (_size != (width, height))
            _pressed = -1;

        _size = (width, height);
        _scale = MathF.Min(height / 620f, MathF.Min(width * 0.90f / _panelWidth, height * 0.90f / _panelHeight));
        _origin = (new Vector2(width, height) - new Vector2(_panelWidth, _panelHeight) * _scale) * 0.5f;
        _rectangleCount = 0;
        AddRectangle(new Vector4(0, 0, width, height), _style.Backdrop);
        AddRectangle(0, 0, _panelWidth, _panelHeight, _style.Panel);
        AddRectangle(0, 0, _panelWidth, 3, _style.Accent);
        AddText(_title, Padding, 30, 4, _style.Text);
        for (var index = 0; index < _body.Length; index++)
            AddText(_body[index], Padding, BodyTop + index * BodyLineHeight, 2, _style.Text);
        for (var index = 0; index < _items.Length; index++)
        {
            var y = _firstRow + index * RowStride;
            var selected = index == _selected;
            AddRectangle(Padding, y, _panelWidth - Padding * 2, RowHeight,
                selected ? _style.SelectedButton : _style.Button);
            if (selected)
                AddRectangle(Padding, y, 3, RowHeight, _style.Accent);
            AddText(_items[index].Label, Padding + 18, y + 13, 3, _style.Text);
            if (_items[index].Value is { } value)
                AddText(value, _panelWidth - Padding - 18 - value.Length * 12f, y + 17, 2, _style.Text);
        }
        AddText(_hint, Padding, _panelHeight - 33, 2, _style.Hint);
        renderer.SetOverlayRectangles(_rectangles.AsMemory(0, _rectangleCount));
        _dirty = false;
    }

    private void Select(int index)
    {
        if (_selected == index)
            return;
        _selected = index;
        _dirty = true;
    }

    private int HitTest(float x, float y)
    {
        if (_scale == 0)
            return -1;
        var position = (new Vector2(x, y) - _origin) / _scale;
        var row = position.Y - _firstRow;
        if (!(position.X >= Padding && position.X < _panelWidth - Padding && row >= 0 && row < _items.Length * RowStride))
            return -1;
        var index = (int)(row / RowStride);
        return row - index * RowStride < RowHeight ? index : -1;
    }

    private void AddText(string text, float x, float y, int pixel, Vector4 color)
    {
        foreach (var character in text)
        {
            var rows = RuntimeMenuFont.GetGlyph(character);
            for (var row = 0; row < rows.Length; row++)
            {
                for (var column = 0; column < 5; column++)
                {
                    if ((rows[row] & (16 >> column)) != 0)
                        AddRectangle(x + column * pixel, y + row * pixel, pixel, pixel, color);
                }
            }
            x += 6 * pixel;
        }
    }

    private void AddRectangle(float x, float y, float width, float height, Vector4 color) =>
        AddRectangle(new Vector4(_origin.X + x * _scale, _origin.Y + y * _scale, width * _scale, height * _scale), color);

    private void AddRectangle(Vector4 bounds, Vector4 color)
    {
        if (_rectangleCount == _rectangles.Length)
            Array.Resize(ref _rectangles, _rectangleCount * 2);
        _rectangles[_rectangleCount++] = new(bounds, color);
    }
}
