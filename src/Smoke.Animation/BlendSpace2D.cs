namespace Smoke.Animation;

/// <summary>
/// Bilinear 2D blend space over rectilinear <see cref="XPositions"/> and <see cref="YPositions"/> axes,
/// writing row-major weights (<c>yIndex * XCount + xIndex</c>) without allocating.
/// </summary>
public sealed class BlendSpace2D
{
    private readonly float[] _xPositions;
    private readonly float[] _yPositions;

    public BlendSpace2D(ReadOnlySpan<float> xPositions, ReadOnlySpan<float> yPositions)
    {
        ValidateAxis(xPositions, nameof(xPositions));
        ValidateAxis(yPositions, nameof(yPositions));
        _xPositions = xPositions.ToArray();
        _yPositions = yPositions.ToArray();
    }

    public int XCount => _xPositions.Length;
    public int YCount => _yPositions.Length;
    public int Count => _xPositions.Length * _yPositions.Length;
    public ReadOnlySpan<float> XPositions => _xPositions;
    public ReadOnlySpan<float> YPositions => _yPositions;

    /// <summary>
    /// Evaluates bilinear weights into <paramref name="weights"/> (length = <see cref="Count"/>),
    /// returning the number of non-zero corner weights (1, 2, or 4).
    /// </summary>
    public int Evaluate(float x, float y, Span<float> weights)
    {
        if (weights.Length != Count)
            throw new ArgumentException($"Expected {Count} weights.", nameof(weights));
        if (float.IsNaN(x))
            throw new ArgumentOutOfRangeException(nameof(x), "Blend parameter X must not be NaN.");
        if (float.IsNaN(y))
            throw new ArgumentOutOfRangeException(nameof(y), "Blend parameter Y must not be NaN.");

        weights.Clear();
        Locate(_xPositions, x, out var ix0, out var ix1, out var tx);
        Locate(_yPositions, y, out var iy0, out var iy1, out var ty);

        if (ix0 == ix1 && iy0 == iy1)
        {
            weights[iy0 * _xPositions.Length + ix0] = 1f;
            return 1;
        }

        if (ix0 == ix1)
        {
            weights[iy0 * _xPositions.Length + ix0] = 1f - ty;
            weights[iy1 * _xPositions.Length + ix0] = ty;
            return 2;
        }

        if (iy0 == iy1)
        {
            weights[iy0 * _xPositions.Length + ix0] = 1f - tx;
            weights[iy0 * _xPositions.Length + ix1] = tx;
            return 2;
        }

        var row0 = iy0 * _xPositions.Length;
        var row1 = iy1 * _xPositions.Length;
        var wx0 = 1f - tx;
        var wy0 = 1f - ty;
        weights[row0 + ix0] = wx0 * wy0;
        weights[row0 + ix1] = tx * wy0;
        weights[row1 + ix0] = wx0 * ty;
        weights[row1 + ix1] = tx * ty;
        return 4;
    }

    private static void Locate(float[] axis, float value, out int i0, out int i1, out float t)
    {
        if (axis.Length == 1 || value <= axis[0])
        {
            i0 = 0;
            i1 = 0;
            t = 0f;
            return;
        }

        var last = axis.Length - 1;
        if (value >= axis[last])
        {
            i0 = last;
            i1 = last;
            t = 0f;
            return;
        }

        var lower = 0;
        while (axis[lower + 1] <= value)
            lower++;

        i0 = lower;
        i1 = lower + 1;
        t = (value - axis[i0]) / (axis[i1] - axis[i0]);
    }

    private static void ValidateAxis(ReadOnlySpan<float> axis, string paramName)
    {
        if (axis.IsEmpty)
            throw new ArgumentException("Blend space axis requires at least one entry.", paramName);
        for (var i = 0; i < axis.Length; i++)
        {
            if (!float.IsFinite(axis[i]) || (i > 0 && axis[i] <= axis[i - 1]))
                throw new ArgumentException("Blend space axis positions must be finite and strictly increasing.", paramName);
        }
    }
}
