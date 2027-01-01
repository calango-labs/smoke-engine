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

        if (scratch.Length >= 4)
        {
            var len = Math.Min(text.Length, scratch.Length - 3);
            while (len > 0)
            {
                text[..len].CopyTo(scratch);
                scratch[len] = '.';
                scratch[len + 1] = '.';
                scratch[len + 2] = '.';
                if (Measure(scratch[..(len + 3)], fontSize, metrics) <= maxWidth)
                    return scratch[..(len + 3)];
                len--;
            }
        }

        if (scratch.Length >= 3)
        {
            scratch[0] = '.';
            scratch[1] = '.';
            scratch[2] = '.';
            if (Measure(scratch[..3], fontSize, metrics) <= maxWidth)
                return scratch[..3];
        }

        return text[..Math.Min(1, text.Length)];
    }
}
