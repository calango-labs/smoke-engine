using System.Numerics;

namespace Smoke.UI;

/// <summary>Axis-aligned 2D rectangle in virtual HUD pixels shared by layout, drawing, and hit-testing.</summary>
public readonly record struct UIRect(float X, float Y, float Width, float Height)
{
    public float Left => X;
    public float Top => Y;
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public Vector2 Min => new(X, Y);
    public Vector2 Max => new(X + Width, Y + Height);
    public Vector2 Size => new(Width, Height);
    public Vector2 Center => new(X + Width * 0.5f, Y + Height * 0.5f);
    public bool IsEmpty => Width <= 0f || Height <= 0f;

    public static UIRect FromMinMax(Vector2 min, Vector2 max) =>
        new(min.X, min.Y, MathF.Max(0f, max.X - min.X), MathF.Max(0f, max.Y - min.Y));

    /// <summary>Creates a rectangle centered within a viewport of the given size.</summary>
    public static UIRect Centered(float viewportWidth, float viewportHeight, float width, float height) =>
        new((viewportWidth - width) * 0.5f, (viewportHeight - height) * 0.5f, width, height);

    /// <summary>Creates a clamped, centered rectangle that respects minimum horizontal/vertical margins.</summary>
    public static UIRect CenteredClamped(
        float viewportWidth, float viewportHeight, float maxWidth, float maxHeight,
        float horizontalMargin = 64f, float verticalMargin = 48f)
    {
        var w = MathF.Max(0f, MathF.Min(maxWidth, viewportWidth - horizontalMargin));
        var h = MathF.Max(0f, MathF.Min(maxHeight, viewportHeight - verticalMargin));
        return Centered(viewportWidth, viewportHeight, w, h);
    }

    public UIRect Inset(float all) => Inset(all, all, all, all);

    public UIRect Inset(float horizontal, float vertical) => Inset(horizontal, vertical, horizontal, vertical);

    public UIRect Inset(float left, float top, float right, float bottom) =>
        new(X + left, Y + top, MathF.Max(0f, Width - left - right), MathF.Max(0f, Height - top - bottom));

    public UIRect SliceTop(float height, out UIRect remainder, float gap = 0f)
    {
        var taken = MathF.Min(height, Height);
        var slice = new UIRect(X, Y, Width, taken);
        var nextY = Y + taken + gap;
        remainder = new UIRect(X, nextY, Width, MathF.Max(0f, Bottom - nextY));
        return slice;
    }

    public UIRect SliceBottom(float height, out UIRect remainder, float gap = 0f)
    {
        var taken = MathF.Min(height, Height);
        var sliceY = Bottom - taken;
        var slice = new UIRect(X, sliceY, Width, taken);
        remainder = new UIRect(X, Y, Width, MathF.Max(0f, Height - taken - gap));
        return slice;
    }

    public UIRect SliceLeft(float width, out UIRect remainder, float gap = 0f)
    {
        var taken = MathF.Min(width, Width);
        var slice = new UIRect(X, Y, taken, Height);
        var nextX = X + taken + gap;
        remainder = new UIRect(nextX, Y, MathF.Max(0f, Right - nextX), Height);
        return slice;
    }

    public UIRect SliceRight(float width, out UIRect remainder, float gap = 0f)
    {
        var taken = MathF.Min(width, Width);
        var sliceX = Right - taken;
        var slice = new UIRect(sliceX, Y, taken, Height);
        remainder = new UIRect(X, Y, MathF.Max(0f, Width - taken - gap), Height);
        return slice;
    }

    public void SplitHorizontal(float leftRatio, out UIRect left, out UIRect right, float gap = 0f)
    {
        var clamped = Math.Clamp(leftRatio, 0f, 1f);
        var usable = MathF.Max(0f, Width - gap);
        var leftW = usable * clamped;
        left = new UIRect(X, Y, leftW, Height);
        right = new UIRect(X + leftW + gap, Y, MathF.Max(0f, usable - leftW), Height);
    }

    public void SplitVertical(float topRatio, out UIRect top, out UIRect bottom, float gap = 0f)
    {
        var clamped = Math.Clamp(topRatio, 0f, 1f);
        var usable = MathF.Max(0f, Height - gap);
        var topH = usable * clamped;
        top = new UIRect(X, Y, Width, topH);
        bottom = new UIRect(X, Y + topH + gap, Width, MathF.Max(0f, usable - topH));
    }

    public bool Contains(Vector2 point) =>
        point.X >= X && point.X <= Right && point.Y >= Y && point.Y <= Bottom;
}

/// <summary>Zero-allocation vertical layout cursor that slices rows sequentially from a parent <see cref="UIRect"/>.</summary>
public ref struct UIVerticalStack
{
    private UIRect _remaining;
    private readonly float _defaultGap;

    public UIVerticalStack(UIRect bounds, float defaultGap = 0f)
    {
        _remaining = bounds;
        _defaultGap = defaultGap;
    }

    public readonly UIRect Remaining => _remaining;

    public UIRect Next(float height, float? gap = null) =>
        _remaining.SliceTop(height, out _remaining, gap ?? _defaultGap);

    public void Space(float height) =>
        _ = _remaining.SliceTop(height, out _remaining, 0f);
}

/// <summary>Uniform cell grid layout with shared geometry for rendering and pointer hit-testing.</summary>
public readonly struct UIGridLayout
{
    public UIGridLayout(UIRect originBounds, int columns, int rows, float cellWidth, float cellHeight, float gapX = 0f, float gapY = 0f)
    {
        OriginX = originBounds.X;
        OriginY = originBounds.Y;
        Columns = columns;
        Rows = rows;
        CellWidth = cellWidth;
        CellHeight = cellHeight;
        GapX = gapX;
        GapY = gapY;
    }

    public float OriginX { get; }
    public float OriginY { get; }
    public int Columns { get; }
    public int Rows { get; }
    public float CellWidth { get; }
    public float CellHeight { get; }
    public float GapX { get; }
    public float GapY { get; }

    public UIRect Cell(int column, int row) =>
        new(
            OriginX + column * (CellWidth + GapX),
            OriginY + row * (CellHeight + GapY),
            CellWidth,
            CellHeight);

    public bool TryHitTest(Vector2 point, out int column, out int row)
    {
        var dx = point.X - OriginX;
        var dy = point.Y - OriginY;
        if (dx < 0f || dy < 0f)
        {
            column = -1;
            row = -1;
            return false;
        }

        var strideX = CellWidth + GapX;
        var strideY = CellHeight + GapY;
        var c = (int)(dx / strideX);
        var r = (int)(dy / strideY);
        if (c >= 0 && c < Columns && r >= 0 && r < Rows &&
            (dx - c * strideX) <= CellWidth &&
            (dy - r * strideY) <= CellHeight)
        {
            column = c;
            row = r;
            return true;
        }

        column = -1;
        row = -1;
        return false;
    }
}
