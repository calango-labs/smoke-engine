using Smoke.Graphics.Abstractions;

namespace Smoke.UI;

/// <summary>Shared, allocation-free MSDF text measurement and truncation utilities.</summary>
public static class UITextMetrics
{
    public static float Measure(ReadOnlySpan<char> text, float fontSize, MsdfFontMetricsTable metrics)
    {
        var width = 0f;
        for (var i = 0; i < text.Length; i++)
            width += metrics.GetGlyph(text[i]).AdvanceEm * fontSize;
        return width;
    }

    public static ReadOnlySpan<char> TruncateToFit(
        ReadOnlySpan<char> text,
        float maxWidth,
        float fontSize,
        MsdfFontMetricsTable metrics,
        Span<char> scratch)
    {
        if (Measure(text, fontSize, metrics) <= maxWidth)
            return text;

        var len = Math.Min(text.Length, scratch.Length - 2);
        while (len > 1)
        {
            text[..len].CopyTo(scratch);
            scratch[len] = '…';
            if (Measure(scratch[..(len + 1)], fontSize, metrics) <= maxWidth)
                return scratch[..(len + 1)];
            len--;
        }

        return text[..Math.Min(1, text.Length)];
    }
}
