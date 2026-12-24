using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>Bounding sphere used by <see cref="AnimationVisibilityCuller"/>.</summary>
public readonly record struct AnimationCullBounds(Vector3 Center, float Radius);

/// <summary>
/// Zero-allocation visibility and distance pre-culler so off-screen or distant characters skip CPU pose evaluation.
/// </summary>
public static class AnimationVisibilityCuller
{
    /// <summary>
    /// Selects indices from <paramref name="bounds"/> within <paramref name="maxDistance"/> of
    /// <paramref name="eyePosition"/> and inside all <paramref name="frustumPlanes"/>, writing into
    /// <paramref name="visibleIndices"/> without allocating.
    /// </summary>
    public static int SelectVisible(
        ReadOnlySpan<AnimationCullBounds> bounds,
        ReadOnlySpan<Plane> frustumPlanes,
        Vector3 eyePosition,
        float maxDistance,
        Span<int> visibleIndices)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(eyePosition);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(maxDistance);

        if (bounds.IsEmpty || visibleIndices.IsEmpty)
            return 0;

        var count = 0;
        for (var i = 0; i < bounds.Length; i++)
        {
            ref readonly var item = ref bounds[i];
            ArgumentOutOfRangeException.ThrowIfNotFinite(item.Center);
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(item.Radius);

            var limit = maxDistance + item.Radius;
            if (Vector3.DistanceSquared(item.Center, eyePosition) > limit * limit)
                continue;

            var inside = true;
            for (var p = 0; p < frustumPlanes.Length; p++)
            {
                if (Plane.DotCoordinate(frustumPlanes[p], item.Center) < -item.Radius)
                {
                    inside = false;
                    break;
                }
            }

            if (!inside)
                continue;

            visibleIndices[count++] = i;
            if (count == visibleIndices.Length)
                break;
        }

        return count;
    }
}
