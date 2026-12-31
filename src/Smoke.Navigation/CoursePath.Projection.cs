using System.Numerics;

namespace Smoke.Navigation;

public sealed partial class CoursePath
{
    /// <summary>
    /// Finds the nearest centreline point anywhere on the path. The cost grows with the path length, and crossings can
    /// return either section; use it to place a participant, then query locally.
    /// </summary>
    public CourseProjection Project(Vector3 position)
    {
        ThrowIfNotFinite(position);
        return Search(position, 0f, Length, false, false, out _);
    }

    /// <summary>
    /// Finds the nearest centreline point within <paramref name="window"/> meters along the path of
    /// <paramref name="nearDistance"/>. The cost depends on the window and sample spacing, not the path length.
    /// </summary>
    public CourseProjection Project(Vector3 position, float nearDistance, float window) =>
        Project(position, nearDistance, window, out _);

    internal CourseProjection Project(Vector3 position, float nearDistance, float window, out int examined)
    {
        ThrowIfNotFinite(position);
        if (!float.IsFinite(window) || window <= 0f) throw new ArgumentOutOfRangeException(nameof(window));
        var center = WrapDistance(nearDistance);
        if (IsClosed && window >= Length * 0.5f)
            return Search(position, 0f, Length, false, false, out examined);

        var low = center - window;
        var high = center + window;
        var lowEdge = IsClosed || low > 0f;
        var highEdge = IsClosed || high < Length;
        if (!IsClosed)
        {
            low = Math.Max(low, 0f);
            high = Math.Min(high, Length);
        }

        return Search(position, low, high, lowEdge, highEdge, out examined);
    }

    // low and high are unwrapped distances; they may leave [0, Length] on closed paths.
    private CourseProjection Search(Vector3 position, float low, float high, bool lowEdge, bool highEdge, out int examined)
    {
        var first = (int)MathF.Floor(low / _step);
        var last = (int)MathF.Ceiling(high / _step) - 1;
        if (!IsClosed)
        {
            first = Math.Clamp(first, 0, _steps - 1);
            last = Math.Clamp(last, 0, _steps - 1);
        }

        var best = float.PositiveInfinity;
        var distance = low;
        examined = 0;
        for (var i = first; i <= last; i++)
        {
            var index = ((i % _steps) + _steps) % _steps;
            var a = _positions[index];
            var chord = _positions[index + 1] - a;
            var t = Math.Clamp(Vector3.Dot(position - a, chord) / chord.LengthSquared(), 0f, 1f);
            var candidate = Math.Clamp((i + t) * _step, low, high);
            var squared = Vector3.DistanceSquared(position, a + chord * (candidate / _step - i));
            examined++;
            if (squared < best)
            {
                best = squared;
                distance = candidate;
            }
        }

        // Newton refinement from the nearest chord onto the curve.
        for (var iteration = 0; iteration < 4; iteration++)
        {
            Locate(WrapDistance(distance), out var i, out var t);
            Evaluate(i, t, out var point, out var forward);
            var offset = position - point;
            var slope = 1f - Vector3.Dot(offset, Vector3.Lerp(_curvatures[i], _curvatures[i + 1], t));
            var change = Vector3.Dot(offset, forward) / Math.Max(slope, 0.25f);
            distance = Math.Clamp(distance + Math.Clamp(change, -_step, _step), low, high);
        }

        const float EdgeTolerance = 1e-2f;
        var atEdge = (lowEdge && distance <= low + EdgeTolerance) || (highEdge && distance >= high - EdgeTolerance);
        var sample = Sample(distance);
        var relative = position - sample.Position;
        var lateral = Vector3.Dot(relative, sample.Right);
        return new CourseProjection(sample.Distance, lateral, Vector3.Dot(relative, sample.Up),
            lateral >= -sample.LeftHalfWidth && lateral <= sample.RightHalfWidth, atEdge);
    }

    private static void ThrowIfNotFinite(Vector3 position)
    {
        if (!IsFinite(position))
            throw new ArgumentOutOfRangeException(nameof(position), "The position must be finite.");
    }
}
