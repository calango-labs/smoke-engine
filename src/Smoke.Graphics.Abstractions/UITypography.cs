using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Abstractions;

/// <summary>Semantic MSDF font roles aligned with the default UI theme.</summary>
public enum FontRole : byte
{
    /// <summary>Oswald (SemiBold/Bold) — chapter titles, inventory/craft headers, location banners, and main objectives.</summary>
    TypewriterHeader = 0,

    /// <summary>IBM Plex Sans (Regular/Medium/SemiBold) — item descriptions, field notes, subtitles, dialogues, and tooltips.</summary>
    FieldReportBody = 1,

    /// <summary>IBM Plex Mono (Regular/Medium) — tabular HUD readouts (ammo, inventory kg, coordinates, timers).</summary>
    AnalogTabularNumber = 2,

    /// <summary>HUD status icons drawn as 1 x 1 em MSDF glyphs.</summary>
    HudIcon = 3
}

public static class FontRoleExtensions
{
    public static string GetFontFamilyName(this FontRole role) => role switch
    {
        FontRole.TypewriterHeader => "Oswald",
        FontRole.FieldReportBody => "IBM Plex Sans",
        FontRole.AnalogTabularNumber => "IBM Plex Mono",
        FontRole.HudIcon => "HUD Icons",
        _ => "IBM Plex Sans"
    };
}

/// <summary>Packed 8-bit sRGB/alpha UI color convertible to linear shader floats.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct UIColorRgba(byte R, byte G, byte B, byte A = 255)
{
    public static UIColorRgba FromHexRgb(uint rgb, byte alpha = 255) =>
        new((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF), alpha);

    public UIColorRgba WithAlpha(byte alpha) => new(R, G, B, alpha);

    public Vector4 ToLinearVector4() =>
        new(ToLinear(R / 255f), ToLinear(G / 255f), ToLinear(B / 255f), A / 255f);

    private static float ToLinear(float srgb) =>
        srgb <= 0.04045f ? srgb / 12.92f : MathF.Pow((srgb + 0.055f) / 1.055f, 2.4f);
}

/// <summary>Official UI color palette for overlays and menus.</summary>
public static class UIPalette
{
    /// <summary>Lona / carvão fosco (#181A1B).</summary>
    public static readonly UIColorRgba CharcoalCanvas = UIColorRgba.FromHexRgb(0x181A1B);

    /// <summary>Papel envelhecido (#D8D2C5).</summary>
    public static readonly UIColorRgba AgedPaper = UIColorRgba.FromHexRgb(0xD8D2C5);

    /// <summary>Verde-oliva gasto (#4A5342).</summary>
    public static readonly UIColorRgba WornOlive = UIColorRgba.FromHexRgb(0x4A5342);

    /// <summary>Âmbar de alerta (#D98A2B).</summary>
    public static readonly UIColorRgba AlertAmber = UIColorRgba.FromHexRgb(0xD98A2B);
}

/// <summary>Per-glyph MSDF layout and atlas UV bounds in normalized font em coordinates.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct MsdfGlyphMetrics
{
    public MsdfGlyphMetrics(
        float advanceEm,
        float planeMinX,
        float planeMinY,
        float planeMaxX,
        float planeMaxY,
        float uvMinX,
        float uvMinY,
        float uvMaxX,
        float uvMaxY,
        bool isValid = true)
    {
        AdvanceEm = advanceEm;
        PlaneMinX = planeMinX;
        PlaneMinY = planeMinY;
        PlaneMaxX = planeMaxX;
        PlaneMaxY = planeMaxY;
        UvMinX = uvMinX;
        UvMinY = uvMinY;
        UvMaxX = uvMaxX;
        UvMaxY = uvMaxY;
        IsValid = isValid;
    }

    public float AdvanceEm { get; }
    public float PlaneMinX { get; }
    public float PlaneMinY { get; }
    public float PlaneMaxX { get; }
    public float PlaneMaxY { get; }
    public float UvMinX { get; }
    public float UvMinY { get; }
    public float UvMaxX { get; }
    public float UvMaxY { get; }
    public bool IsValid { get; }
}

/// <summary>
/// Allocation-free MSDF glyph lookup covering ASCII and Portuguese Latin-1 codepoints (U+0000..U+00FF).
/// </summary>
public sealed class MsdfFontMetricsTable
{
    public const int CodepointTableSize = 256;

    private readonly MsdfGlyphMetrics[] _glyphs = new MsdfGlyphMetrics[CodepointTableSize];
    private readonly MsdfGlyphMetrics _fallback;

    public MsdfFontMetricsTable(float pixelRange = 4f, MsdfGlyphMetrics? fallback = null)
    {
        if (!float.IsFinite(pixelRange) || pixelRange <= 0f)
            throw new ArgumentOutOfRangeException(nameof(pixelRange));

        PixelRange = pixelRange;
        _fallback = fallback ?? new MsdfGlyphMetrics(0.6f, 0f, 0f, 0.52f, 0.8f, 0f, 0f, 1f / 16f, 1f / 16f);
    }

    public float PixelRange { get; }

    public void SetGlyph(char codepoint, in MsdfGlyphMetrics metrics)
    {
        if (codepoint < CodepointTableSize)
            _glyphs[codepoint] = metrics;
    }

    public MsdfGlyphMetrics GetGlyph(char codepoint)
    {
        var mapped = codepoint is '\u2014' or '\u2013' ? '-' : codepoint;
        if (mapped < CodepointTableSize)
        {
            var entry = _glyphs[mapped];
            if (entry.IsValid)
                return entry;
        }
        return _fallback;
    }

    public static MsdfFontMetricsTable CreateMonospaceFallback(float advanceEm = 0.6f, float pixelRange = 4f)
    {
        var table = new MsdfFontMetricsTable(pixelRange);
        const int cols = 16;
        const float cellUv = 1f / cols;
        for (var i = 32; i < CodepointTableSize; i++)
        {
            var col = i % cols;
            var row = i / cols;
            var uvMinX = col * cellUv;
            var uvMinY = row * cellUv;
            var isWhitespace = i == ' ' || i == '\u00A0';
            table.SetGlyph((char)i, new MsdfGlyphMetrics(
                advanceEm,
                planeMinX: 0f,
                planeMinY: -0.15f,
                planeMaxX: isWhitespace ? 0f : advanceEm * 0.88f,
                planeMaxY: isWhitespace ? 0f : 0.78f,
                uvMinX,
                uvMinY,
                uvMinX + cellUv,
                uvMinY + cellUv));
        }
        return table;
    }
}

/// <summary>GPU-ready textured MSDF glyph quad emitted into pre-allocated draw lists.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct UIGlyphQuad
{
    public UIGlyphQuad(
        Vector2 minPosition,
        Vector2 maxPosition,
        Vector2 minUv,
        Vector2 maxUv,
        UIColorRgba color,
        FontRole font,
        float pixelRange)
    {
        MinPosition = minPosition;
        MaxPosition = maxPosition;
        MinUv = minUv;
        MaxUv = maxUv;
        Color = color;
        Font = font;
        PixelRange = pixelRange;
    }

    public Vector2 MinPosition { get; }
    public Vector2 MaxPosition { get; }
    public Vector2 MinUv { get; }
    public Vector2 MaxUv { get; }
    public UIColorRgba Color { get; }
    public FontRole Font { get; }
    public float PixelRange { get; }
}

/// <summary>A solid or image-backed UI panel emitted alongside MSDF glyph quads.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct UIPanelQuad
{
    public UIPanelQuad(
        Vector2 minPosition,
        Vector2 maxPosition,
        UIColorRgba fillColor,
        UIColorRgba borderColor,
        float borderThickness)
        : this(minPosition, maxPosition, fillColor, borderColor, borderThickness, 0f, null, false, 0)
    {
    }

    public UIPanelQuad(Vector2 minPosition, Vector2 maxPosition, UIColorRgba fillColor, float rotationRadians)
        : this(minPosition, maxPosition, fillColor, default, 0f, rotationRadians, null, false, 0)
    {
    }

    /// <summary>A solid panel rotated about its centre, with a border blended in over the pixels inside its edges.</summary>
    public UIPanelQuad(Vector2 minPosition, Vector2 maxPosition, UIColorRgba fillColor, UIColorRgba borderColor,
        float borderThickness, float rotationRadians)
        : this(minPosition, maxPosition, fillColor, borderColor, borderThickness, rotationRadians, null, false, 0)
    {
    }

    /// <summary>Samples the UI image in a normalized UV rectangle (min U, min V, max U, max V).</summary>
    public UIPanelQuad(Vector2 minPosition, Vector2 maxPosition, Vector4 imageUv, UIColorRgba borderColor,
        float borderThickness, bool circular = false)
        : this(minPosition, maxPosition, default, borderColor, borderThickness, 0f, imageUv, circular, 0)
    {
    }

    /// <summary>Samples the UI sprite atlas in a normalized UV rectangle (min U, min V, max U, max V) with tint and optional rotation.</summary>
    public static UIPanelQuad CreateSprite(
        Vector2 minPosition,
        Vector2 maxPosition,
        Vector4 uvRect,
        UIColorRgba tintColor,
        float rotationRadians = 0f) =>
        new(minPosition, maxPosition, tintColor, default, 0f, rotationRadians, uvRect, false, 1);

    private UIPanelQuad(Vector2 minPosition, Vector2 maxPosition, UIColorRgba fillColor, UIColorRgba borderColor,
        float borderThickness, float rotationRadians, Vector4? imageUv, bool circular, byte imageSlot)
    {
        MinPosition = minPosition;
        MaxPosition = maxPosition;
        FillColor = fillColor;
        BorderColor = borderColor;
        BorderThickness = borderThickness;
        RotationRadians = rotationRadians;
        ImageUv = imageUv;
        Circular = circular;
        ImageSlot = imageSlot;
    }

    public Vector2 MinPosition { get; }
    public Vector2 MaxPosition { get; }
    public UIColorRgba FillColor { get; }
    public UIColorRgba BorderColor { get; }
    public float BorderThickness { get; }
    public float RotationRadians { get; }
    public Vector4? ImageUv { get; }
    public bool Circular { get; }
    public byte ImageSlot { get; }

    internal UIPanelQuad Scale(float scale) => new(MinPosition * scale, MaxPosition * scale, FillColor,
        BorderColor, BorderThickness * scale, RotationRadians, ImageUv, Circular, ImageSlot);
}

/// <summary>
/// Pre-allocated, zero-allocation per-frame UI draw list collecting MSDF glyph quads and panel rectangles
/// alongside a fixed scratch character buffer for dynamic tabular numbers.
/// </summary>
public sealed class UIDrawList
{
    private readonly UIGlyphQuad[] _glyphs;
    private readonly UIPanelQuad[] _panels;
    private readonly char[] _scratch;
    private int _glyphCount;
    private int _panelCount;

    public UIDrawList(int maxGlyphs = 4096, int maxPanels = 512, int scratchCapacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxGlyphs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPanels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scratchCapacity);

        _glyphs = new UIGlyphQuad[maxGlyphs];
        _panels = new UIPanelQuad[maxPanels];
        _scratch = new char[scratchCapacity];
    }

    public int GlyphCapacity => _glyphs.Length;
    public int PanelCapacity => _panels.Length;
    public int GlyphCount => _glyphCount;
    public int PanelCount => _panelCount;

    public ReadOnlySpan<UIGlyphQuad> Glyphs => _glyphs.AsSpan(0, _glyphCount);
    public ReadOnlySpan<UIPanelQuad> Panels => _panels.AsSpan(0, _panelCount);

    public Span<char> GetScratchSpan() => _scratch;

    public void Begin()
    {
        _glyphCount = 0;
        _panelCount = 0;
    }

    public bool TryAddPanel(in UIPanelQuad panel)
    {
        if (_panelCount >= _panels.Length)
            return false;
        _panels[_panelCount++] = panel;
        return true;
    }

    /// <summary>
    /// Scales the glyphs and panels added after the given counts about the screen origin. Screens laid out
    /// at a virtual resolution call this once to map their quads to the real swapchain size.
    /// </summary>
    public void ScaleSince(int glyphStart, int panelStart, float scale)
    {
        if (!float.IsFinite(scale) || scale <= 0f)
            throw new ArgumentOutOfRangeException(nameof(scale));

        for (var i = Math.Max(glyphStart, 0); i < _glyphCount; i++)
        {
            ref readonly var g = ref _glyphs[i];
            _glyphs[i] = new UIGlyphQuad(g.MinPosition * scale, g.MaxPosition * scale, g.MinUv, g.MaxUv, g.Color, g.Font, g.PixelRange);
        }

        for (var i = Math.Max(panelStart, 0); i < _panelCount; i++)
        {
            _panels[i] = _panels[i].Scale(scale);
        }
    }

    public bool TryAddGlyph(in UIGlyphQuad quad)
    {
        if (_glyphCount >= _glyphs.Length)
            return false;
        _glyphs[_glyphCount++] = quad;
        return true;
    }

    public float AddText(
        FontRole font,
        ReadOnlySpan<char> text,
        Vector2 origin,
        float fontSizePx,
        UIColorRgba color,
        MsdfFontMetricsTable metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        if (!float.IsFinite(fontSizePx) || fontSizePx <= 0f)
            throw new ArgumentOutOfRangeException(nameof(fontSizePx));

        var cursorX = origin.X;
        var cursorY = origin.Y;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\n')
            {
                cursorX = origin.X;
                cursorY += fontSizePx * 1.25f;
                continue;
            }

            if (ch == '\r')
                continue;

            var glyph = metrics.GetGlyph(ch);
            var quadW = (glyph.PlaneMaxX - glyph.PlaneMinX) * fontSizePx;
            var quadH = (glyph.PlaneMaxY - glyph.PlaneMinY) * fontSizePx;
            if (quadW > 0f && quadH > 0f)
            {
                var minPos = new Vector2(
                    cursorX + glyph.PlaneMinX * fontSizePx,
                    cursorY + (1f - glyph.PlaneMaxY) * fontSizePx);
                var maxPos = new Vector2(minPos.X + quadW, minPos.Y + quadH);

                if (!TryAddGlyph(new UIGlyphQuad(
                    minPos,
                    maxPos,
                    new Vector2(glyph.UvMinX, glyph.UvMinY),
                    new Vector2(glyph.UvMaxX, glyph.UvMaxY),
                    color,
                    font,
                    metrics.PixelRange)))
                {
                    break;
                }
            }

            cursorX += glyph.AdvanceEm * fontSizePx;
        }

        return cursorX - origin.X;
    }

    public int CopyGlyphsTo(Span<UIGlyphQuad> destination)
    {
        var count = Math.Min(_glyphCount, destination.Length);
        _glyphs.AsSpan(0, count).CopyTo(destination);
        return count;
    }
}
