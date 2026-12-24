namespace Smoke.Graphics.Abstractions;

/// <summary>An axis-aligned rectangle covering cells of one nonzero label in a grid.</summary>
public readonly record struct GridRectangle(int X, int Y, int Width, int Height, int Label);

/// <summary>Partitions a row-major grid into disjoint rectangles of equal labels, skipping zeros.</summary>
/// <remarks>Starts at the first uncovered cell, grows along the row, then takes as many matching rows as possible.</remarks>
public ref struct GridRectangles
{
    private readonly ReadOnlySpan<int> _labels;
    private readonly Span<bool> _covered;
    private readonly int _width;
    private int _next;

    public GridRectangles(ReadOnlySpan<int> labels, int width, Span<bool> coverageScratch)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        if (labels.Length % width != 0)
            throw new ArgumentException("The grid must contain complete rows.", nameof(labels));
        if (coverageScratch.Length < labels.Length)
            throw new ArgumentException("Coverage scratch must have one entry per cell.", nameof(coverageScratch));
        _labels = labels;
        _covered = coverageScratch[..labels.Length];
        _covered.Clear();
        _width = width;
        _next = 0;
    }

    public bool MoveNext(out GridRectangle rectangle)
    {
        while (_next < _labels.Length && (_labels[_next] == 0 || _covered[_next]))
            _next++;
        if (_next == _labels.Length)
        {
            rectangle = default;
            return false;
        }

        var (y, x) = Math.DivRem(_next, _width);
        var label = _labels[_next];
        var end = x + 1;
        while (end < _width && Matches(_next + end - x, label))
            end++;
        var width = end - x;
        var height = 0;
        for (var rowStart = _next; ;)
        {
            _covered.Slice(rowStart, width).Fill(true);
            height++;
            if (rowStart >= _labels.Length - _width)
                break;
            rowStart += _width;
            if (!RowMatches(rowStart, width, label))
                break;
        }

        _next += width;
        rectangle = new GridRectangle(x, y, width, height, label);
        return true;
    }

    private bool Matches(int index, int label) => !_covered[index] && _labels[index] == label;

    private bool RowMatches(int start, int width, int label)
    {
        for (var index = start; index < start + width; index++)
        {
            if (!Matches(index, label))
                return false;
        }
        return true;
    }
}
