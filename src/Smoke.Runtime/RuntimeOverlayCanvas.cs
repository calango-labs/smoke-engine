using Smoke.Graphics.Abstractions;
using System.Globalization;
using System.Numerics;

namespace Smoke.Runtime;

/// <summary>Horizontal alignment for bitmap text rendered on a <see cref="RuntimeOverlayCanvas"/>.</summary>
public enum RuntimeTextAlign : byte
{
    Left = 0,
    Center = 1,
    Right = 2
}

/// <summary>
/// Zero-allocation reusable 2D overlay builder backed by pre-allocated <see cref="ViewportOverlayRectangle"/>
/// storage and a scratch character buffer for runtime HUD and prompt rendering.
/// </summary>
public sealed class RuntimeOverlayCanvas
{
    public const int GlyphWidth = RuntimeMenuFont.GlyphWidth;
    public const int GlyphHeight = RuntimeMenuFont.GlyphHeight;
    public const int GlyphAdvance = RuntimeMenuFont.GlyphAdvance;

    private ViewportOverlayRectangle[] _rectangles;
    private readonly char[] _scratch;
    private int _count;
    private int _scratchLength;
    private ulong _lastSubmittedSignature;
    private bool _hasSubmitted;

    public RuntimeOverlayCanvas(int initialCapacity = 4096, int scratchCapacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(initialCapacity, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(scratchCapacity, 0);
        _rectangles = new ViewportOverlayRectangle[initialCapacity];
        _scratch = new char[scratchCapacity];
    }

    public uint Width { get; private set; }
    public uint Height { get; private set; }
    public int Count => _count;
    public bool IsDirty { get; private set; } = true;
    public ReadOnlySpan<ViewportOverlayRectangle> Rectangles => _rectangles.AsSpan(0, _count);
    public ReadOnlyMemory<ViewportOverlayRectangle> Memory => _rectangles.AsMemory(0, _count);
    public ReadOnlySpan<char> ScratchText => _scratch.AsSpan(0, _scratchLength);

    public void ClearScratch() => _scratchLength = 0;

    public void AppendScratch(ReadOnlySpan<char> text)
    {
        var available = _scratch.Length - _scratchLength;
        if (available <= 0 || text.IsEmpty)
            return;
        var count = Math.Min(available, text.Length);
        text[..count].CopyTo(_scratch.AsSpan(_scratchLength));
        _scratchLength += count;
    }

    public void AppendScratch(char value)
    {
        if (_scratchLength < _scratch.Length)
            _scratch[_scratchLength++] = value;
    }

    public void AppendScratch(int value)
    {
        if (value.TryFormat(_scratch.AsSpan(_scratchLength), out var written, default, CultureInfo.InvariantCulture))
            _scratchLength += written;
    }

    public void AppendScratch(float value, ReadOnlySpan<char> format = default)
    {
        if (value.TryFormat(_scratch.AsSpan(_scratchLength), out var written, format, CultureInfo.InvariantCulture))
            _scratchLength += written;
    }

    public void Begin(uint width, uint height)
    {
        _count = 0;
        Width = width;
        Height = height;
        IsDirty = true;
    }

    public void Invalidate()
    {
        IsDirty = true;
        _hasSubmitted = false;
    }

    public bool NeedsRebuild(uint width, uint height, ulong stateSignature) =>
        IsDirty || !_hasSubmitted || width != Width || height != Height || stateSignature != _lastSubmittedSignature;

    public void MarkSubmitted(ulong stateSignature)
    {
        _lastSubmittedSignature = stateSignature;
        _hasSubmitted = true;
        IsDirty = false;
    }

    public bool Submit(IViewportRenderer renderer, ulong stateSignature = 0)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (!IsDirty && _hasSubmitted && stateSignature == _lastSubmittedSignature)
            return false;
        renderer.SetOverlayRectangles(_rectangles.AsMemory(0, _count));
        MarkSubmitted(stateSignature);
        return true;
    }

    public void ClearOverlay(IViewportRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (_hasSubmitted)
        {
            renderer.SetOverlayRectangles(default);
            _hasSubmitted = false;
        }
        _count = 0;
        IsDirty = true;
    }

    public void AddRectangle(float x, float y, float width, float height, Vector4 color) =>
        AddRectangle(new Vector4(x, y, width, height), color);

    public void AddRectangle(Vector4 bounds, Vector4 color)
    {
        if (!float.IsFinite(bounds.X) || !float.IsFinite(bounds.Y) ||
            !float.IsFinite(bounds.Z) || !float.IsFinite(bounds.W) ||
            bounds.Z <= 0f || bounds.W <= 0f ||
            !float.IsFinite(color.W) || color.W <= 0f)
            return;

        if (_count == _rectangles.Length)
            Array.Resize(ref _rectangles, _rectangles.Length * 2);
        _rectangles[_count++] = new ViewportOverlayRectangle(bounds, color);
        IsDirty = true;
    }

    public void AddPanel(float x, float y, float width, float height, Vector4 background, Vector4 accentColor,
        float accentThickness = 2f, Vector4? borderColor = null, float borderThickness = 1f, bool accentOnLeft = false)
    {
        if (width <= 0f || height <= 0f)
            return;

        AddRectangle(x, y, width, height, background);
        if (borderColor is { } border && borderThickness > 0f)
            AddBorder(x, y, width, height, border, borderThickness);
        if (accentThickness > 0f && accentColor.W > 0f)
        {
            if (accentOnLeft)
                AddRectangle(x, y, MathF.Min(accentThickness, width), height, accentColor);
            else
                AddRectangle(x, y, width, MathF.Min(accentThickness, height), accentColor);
        }
    }

    public void AddProgressBar(float x, float y, float width, float height, float fraction, Vector4 backgroundColor,
        Vector4 fillColor, Vector4? highlightColor = null, Vector4? borderColor = null, float borderThickness = 1f)
    {
        if (width <= 0f || height <= 0f)
            return;

        var clamped = float.IsFinite(fraction) ? Math.Clamp(fraction, 0f, 1f) : 0f;
        var innerX = x;
        var innerY = y;
        var innerWidth = width;
        var innerHeight = height;

        if (borderColor is { } border && borderThickness > 0f)
        {
            var bt = MathF.Min(borderThickness, MathF.Min(width * 0.5f, height * 0.5f));
            AddBorder(x, y, width, height, border, bt);
            innerX += bt;
            innerY += bt;
            innerWidth = MathF.Max(0f, width - bt * 2f);
            innerHeight = MathF.Max(0f, height - bt * 2f);
        }

        if (innerWidth <= 0f || innerHeight <= 0f)
            return;

        AddRectangle(innerX, innerY, innerWidth, innerHeight, backgroundColor);
        var fillWidth = innerWidth * clamped;
        if (fillWidth > 0f)
        {
            AddRectangle(innerX, innerY, fillWidth, innerHeight, fillColor);
            if (highlightColor is { } highlight && highlight.W > 0f)
            {
                var hlHeight = MathF.Min(MathF.Max(1f, MathF.Round(innerHeight * 0.25f)), innerHeight);
                AddRectangle(innerX, innerY, fillWidth, hlHeight, highlight);
            }
        }
    }

    public void AddCrosshair(float centerX, float centerY, float armLength, float gap, float thickness, Vector4 color,
        Vector4? outlineColor = null, float centerDotSize = 0f)
    {
        if ((thickness <= 0f || armLength <= 0f) && centerDotSize <= 0f)
            return;

        var drawArms = armLength > 0f && thickness > 0f;
        var halfT = thickness * 0.5f;
        var halfDot = centerDotSize * 0.5f;

        if (outlineColor is { } outline && outline.W > 0f)
        {
            const float pad = 1f;
            if (drawArms)
            {
                AddRectangle(centerX - gap - armLength - pad, centerY - halfT - pad, armLength + pad * 2f, thickness + pad * 2f, outline);
                AddRectangle(centerX + gap - pad, centerY - halfT - pad, armLength + pad * 2f, thickness + pad * 2f, outline);
                AddRectangle(centerX - halfT - pad, centerY - gap - armLength - pad, thickness + pad * 2f, armLength + pad * 2f, outline);
                AddRectangle(centerX - halfT - pad, centerY + gap - pad, thickness + pad * 2f, armLength + pad * 2f, outline);
            }
            if (centerDotSize > 0f)
                AddRectangle(centerX - halfDot - pad, centerY - halfDot - pad, centerDotSize + pad * 2f, centerDotSize + pad * 2f, outline);
        }

        if (drawArms)
        {
            AddRectangle(centerX - gap - armLength, centerY - halfT, armLength, thickness, color);
            AddRectangle(centerX + gap, centerY - halfT, armLength, thickness, color);
            AddRectangle(centerX - halfT, centerY - gap - armLength, thickness, armLength, color);
            AddRectangle(centerX - halfT, centerY + gap, thickness, armLength, color);
        }
        if (centerDotSize > 0f)
            AddRectangle(centerX - halfDot, centerY - halfDot, centerDotSize, centerDotSize, color);
    }

    public static Vector2 MeasureText(ReadOnlySpan<char> text, float pixelSize)
    {
        if (text.IsEmpty || !float.IsFinite(pixelSize) || pixelSize <= 0f)
            return Vector2.Zero;
        return new Vector2((text.Length * RuntimeMenuFont.GlyphAdvance - 1) * pixelSize,
            RuntimeMenuFont.GlyphHeight * pixelSize);
    }

    public void AddText(ReadOnlySpan<char> text, float x, float y, float pixelSize, Vector4 color,
        RuntimeTextAlign align = RuntimeTextAlign.Left)
    {
        if (text.IsEmpty || !float.IsFinite(pixelSize) || pixelSize <= 0f || !float.IsFinite(color.W) || color.W <= 0f)
            return;

        var textWidth = (text.Length * RuntimeMenuFont.GlyphAdvance - 1) * pixelSize;
        var startX = align switch
        {
            RuntimeTextAlign.Center => x - textWidth * 0.5f,
            RuntimeTextAlign.Right => x - textWidth,
            _ => x
        };
        var penX = MathF.Round(startX);
        var penY = MathF.Round(y);

        for (var i = 0; i < text.Length; i++)
        {
            var rows = RuntimeMenuFont.GetGlyph(text[i]);
            for (var row = 0; row < rows.Length; row++)
            {
                var bits = rows[row];
                if (bits == 0)
                    continue;
                var col = 0;
                while (col < RuntimeMenuFont.GlyphWidth)
                {
                    if ((bits & (16 >> col)) == 0)
                    {
                        col++;
                        continue;
                    }
                    var runStart = col;
                    col++;
                    while (col < RuntimeMenuFont.GlyphWidth && (bits & (16 >> col)) != 0)
                        col++;
                    AddRectangle(penX + runStart * pixelSize, penY + row * pixelSize,
                        (col - runStart) * pixelSize, pixelSize, color);
                }
            }
            penX += RuntimeMenuFont.GlyphAdvance * pixelSize;
        }
    }

    public void AddTextWithShadow(ReadOnlySpan<char> text, float x, float y, float pixelSize, Vector4 color,
        Vector4 shadowColor, RuntimeTextAlign align = RuntimeTextAlign.Left, float shadowOffset = 1f)
    {
        if (shadowColor.W > 0f && shadowOffset != 0f)
            AddText(text, x + shadowOffset, y + shadowOffset, pixelSize, shadowColor, align);
        AddText(text, x, y, pixelSize, color, align);
    }

    private void AddBorder(float x, float y, float width, float height, Vector4 color, float thickness)
    {
        var bt = MathF.Min(thickness, MathF.Min(width * 0.5f, height * 0.5f));
        if (bt <= 0f)
            return;
        AddRectangle(x, y, width, bt, color);
        AddRectangle(x, y + height - bt, width, bt, color);
        var innerHeight = MathF.Max(0f, height - bt * 2f);
        if (innerHeight > 0f)
        {
            AddRectangle(x, y + bt, bt, innerHeight, color);
            AddRectangle(x + width - bt, y + bt, bt, innerHeight, color);
        }
    }
}
