using Smoke.Extensions;
using System.Numerics;

namespace Smoke.World;

/// <summary>Projects consecutive simulation samples for speculative asset ordering only.</summary>
public struct ChunkPrefetchTracker
{
    private Vector3 _previous;
    private bool _hasSample;

    /// <summary>Limit the prediction to one chunk per axis. Discontinuous samples start a new track.</summary>
    public GridChunkCoord Observe(Vector3 position, float elapsedSeconds, float horizonSeconds,
        float chunkSizeMeters, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(elapsedSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(horizonSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(chunkSizeMeters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var delta = position - _previous;
        _previous = position;
        if (_hasSample && elapsedSeconds > 0 && MathF.Max(MathF.Abs(delta.X), MathF.Abs(delta.Z)) < chunkSizeMeters)
        {
            var limit = new Vector3(chunkSizeMeters);
            position += Vector3.Clamp(delta / elapsedSeconds * horizonSeconds, -limit, limit);
        }
        _hasSample = true;
        return GridChunkCoord.FromWorldPositionClamped(position, chunkSizeMeters, width, height);
    }
}
