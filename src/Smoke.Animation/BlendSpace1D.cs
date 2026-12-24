namespace Smoke.Animation;

/// <summary>Weights for entries placed along one parameter axis, such as clips placed by ground speed.</summary>
/// <remarks>
/// A parameter between two adjacent positions weights those two entries linearly and every other entry zero. A
/// parameter at or outside the first or last position gives that entry the full weight. The weights are non-negative
/// and sum to one, at most two are non-zero, and the evaluation allocates nothing.
/// </remarks>
public sealed class BlendSpace1D
{
    private readonly float[] _positions;

    /// <param name="positions">Finite, strictly increasing positions, one per entry.</param>
    public BlendSpace1D(ReadOnlySpan<float> positions)
    {
        if (positions.IsEmpty)
            throw new ArgumentException("A blend space requires at least one entry.", nameof(positions));
        for (var entry = 0; entry < positions.Length; entry++)
            if (!float.IsFinite(positions[entry]) || (entry > 0 && positions[entry] <= positions[entry - 1]))
                throw new ArgumentException("Blend space positions must be finite and strictly increasing.", nameof(positions));
        _positions = positions.ToArray();
    }

    public int Count => _positions.Length;
    public ReadOnlySpan<float> Positions => _positions;

    /// <summary>Writes one weight per entry for <paramref name="parameter"/>.</summary>
    /// <returns>The index of the lower of the two weighted entries (the only one when the parameter is clamped).</returns>
    public int Evaluate(float parameter, Span<float> weights)
    {
        if (weights.Length != _positions.Length)
            throw new ArgumentException($"Expected {_positions.Length} weights.", nameof(weights));
        if (float.IsNaN(parameter))
            throw new ArgumentOutOfRangeException(nameof(parameter), "The blend parameter must not be NaN.");
        weights.Clear();
        var positions = _positions;
        if (parameter <= positions[0])
        {
            weights[0] = 1f;
            return 0;
        }
        var last = positions.Length - 1;
        if (parameter >= positions[last])
        {
            weights[last] = 1f;
            return last;
        }
        var lower = 0;
        while (positions[lower + 1] <= parameter)
            lower++;
        var amount = (parameter - positions[lower]) / (positions[lower + 1] - positions[lower]);
        weights[lower] = 1f - amount;
        weights[lower + 1] = amount;
        return lower;
    }
}
