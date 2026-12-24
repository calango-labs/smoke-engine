using Smoke.Extensions;
using Smoke.Graphics.Abstractions;

namespace Smoke.UI;

/// <summary>Zero-allocation wrapped line slice referencing a source <see cref="ReadOnlySpan{T}"/> of characters.</summary>
public readonly record struct UITextLineSlice(int Start, int Length, float Width);

/// <summary>
/// Allocation-free MSDF word wrapper splitting text into <see cref="UITextLineSlice"/> ranges.
/// </summary>
public static class UITextWrapper
{
    /// <summary>
    /// Wraps <paramref name="text"/> to fit within <paramref name="maxWidth"/> pixels at <paramref name="fontSize"/>,
    /// honoring explicit <c>\n</c> line breaks and writing into <paramref name="outputLines"/>.
    /// </summary>
    public static int Wrap(
        ReadOnlySpan<char> text,
        float maxWidth,
        float fontSize,
        MsdfFontMetricsTable metrics,
        Span<UITextLineSlice> outputLines)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxWidth);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(fontSize);
        ArgumentNullException.ThrowIfNull(metrics);

        if (text.IsEmpty || outputLines.IsEmpty)
            return 0;

        var lineCount = 0;
        var pos = 0;

        while (pos < text.Length && lineCount < outputLines.Length)
        {
            if (text[pos] == '\r')
            {
                pos++;
                continue;
            }

            if (text[pos] == '\n')
            {
                outputLines[lineCount++] = new UITextLineSlice(pos, 0, 0f);
                pos++;
                continue;
            }

            var lineStart = pos;
            var width = 0f;
            var lastBreakPos = -1;
            var widthAtLastBreak = 0f;
            var end = pos;

            while (end < text.Length)
            {
                var ch = text[end];
                if (ch == '\r')
                {
                    end++;
                    continue;
                }
                if (ch == '\n')
                    break;

                var advance = metrics.GetGlyph(ch).AdvanceEm * fontSize;
                if (width + advance > maxWidth && end > lineStart)
                {
                    if (lastBreakPos > lineStart)
                    {
                        var trimmedLen = lastBreakPos - lineStart;
                        while (trimmedLen > 0 && text[lineStart + trimmedLen - 1] == ' ')
                            trimmedLen--;
                        outputLines[lineCount++] = new UITextLineSlice(lineStart, trimmedLen, widthAtLastBreak);
                        pos = lastBreakPos + 1;
                        while (pos < text.Length && text[pos] == ' ')
                            pos++;
                    }
                    else
                    {
                        // Single token wider than maxWidth: hard break at character boundary.
                        outputLines[lineCount++] = new UITextLineSlice(lineStart, end - lineStart, width);
                        pos = end;
                    }
                    goto NextLine;
                }

                width += advance;
                if (ch == ' ')
                {
                    lastBreakPos = end;
                    widthAtLastBreak = width - advance;
                }
                end++;
            }

            outputLines[lineCount++] = new UITextLineSlice(lineStart, end - lineStart, width);
            pos = end < text.Length && text[end] == '\n' ? end + 1 : end;

            NextLine: ;
        }

        return lineCount;
    }
}
