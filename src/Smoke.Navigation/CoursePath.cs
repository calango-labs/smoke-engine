using System.Numerics;

namespace Smoke.Navigation;

/// <summary>
/// An immutable 3D course centreline: a centripetal Catmull-Rom spline through control points, addressed by distance
/// in meters and tabulated at a fixed spacing. +Y is up, -Z is forward and +X is right.
/// </summary>
/// <remarks>
/// <para>
/// The reference up is carried along the curve, so it stays continuous through loops and is inverted at their top.
/// While the path is within about 25 degrees of horizontal and the carried frame is upright, it is levelled to world
/// up; the levelling fades out toward 60 degrees of pitch or a sideways roll. Closed paths spread any remaining twist
/// evenly so the frame meets itself at the seam. <see cref="CoursePoint.Bank"/> rolls this reference.
/// </para>
/// <para>
/// Position and direction are continuous; curvature can step at control points. Queries do not allocate, and the path
/// can be shared between threads.
/// </para>
/// </remarks>
public sealed partial class CoursePath
{
    private const int MaxSteps = 1 << 20;
    private const int Subdivisions = 32;
    private const float MinPointSpacing = 1e-3f;

    private readonly Vector3[] _positions;
    private readonly Vector3[] _tangents;
    private readonly Vector3[] _ups;
    private readonly Vector3[] _curvatures;
    private readonly Vector2[] _halfWidths;
    private readonly float[] _pointDistances;
    private readonly int _steps;
    private readonly float _step;

    /// <summary>Builds a path.</summary>
    /// <param name="points">At least two control points, or three when closed. Do not repeat the first point to close.</param>
    /// <param name="closed">Whether the last point connects back to the first.</param>
    /// <param name="sampleSpacing">
    /// Largest distance in meters between table samples. Smaller values follow tight features more closely and cost
    /// memory and global query time.
    /// </param>
    public CoursePath(ReadOnlySpan<CoursePoint> points, bool closed, float sampleSpacing = 1f)
    {
        Validate(points, closed, sampleSpacing);
        IsClosed = closed;
        var segmentCount = closed ? points.Length : points.Length - 1;
        var segments = new Segment[segmentCount];
        var lengths = new double[segmentCount * Subdivisions + 1];
        _pointDistances = new float[points.Length];

        for (var i = 0; i < segmentCount; i++)
        {
            segments[i] = Segment.Create(points, i, closed);
            for (var j = 0; j < Subdivisions; j++)
            {
                var index = i * Subdivisions + j;
                lengths[index + 1] = lengths[index]
                    + segments[i].Length(j / (float)Subdivisions, (j + 1) / (float)Subdivisions);
            }
        }

        var length = lengths[^1];
        if (!double.IsFinite(length) || length / sampleSpacing > MaxSteps)
            throw new ArgumentException($"The path needs more than {MaxSteps} samples; increase the sample spacing.", nameof(sampleSpacing));
        for (var i = 1; i < points.Length; i++)
            _pointDistances[i] = (float)lengths[i * Subdivisions];

        Length = (float)length;
        _steps = Math.Max(8, (int)Math.Ceiling(length / sampleSpacing));
        _step = (float)(length / _steps);
        _positions = new Vector3[_steps + 1];
        _tangents = new Vector3[_steps + 1];
        _ups = new Vector3[_steps + 1];
        _curvatures = new Vector3[_steps + 1];
        _halfWidths = new Vector2[_steps + 1];
        var banks = new float[_steps + 1];

        var interval = 0;
        for (var i = 0; i <= _steps; i++)
        {
            var distance = length * i / _steps;
            while (interval < lengths.Length - 2 && lengths[interval + 1] < distance) interval++;
            var segmentIndex = interval / Subdivisions;
            ref readonly var segment = ref segments[segmentIndex];
            var start = interval % Subdivisions / (float)Subdivisions;
            var intervalLength = lengths[interval + 1] - lengths[interval];
            var u = start + (float)((distance - lengths[interval]) / intervalLength) / Subdivisions;
            u = Math.Clamp(u, 0f, 1f);
            // One Newton step on the arc length removes the error of the linear guess.
            u = Math.Clamp(u - (float)((segment.Length(start, u) - (distance - lengths[interval]))
                / Math.Max(segment.Derivative(u).Length(), 1e-6f)), 0f, 1f);

            var first = segment.Derivative(u);
            var speed = first.Length();
            if (!(speed > 1e-5f))
                throw new ArgumentException($"The path has a cusp near control point {segmentIndex}.", nameof(points));
            var tangent = first / speed;
            var second = segment.SecondDerivative(u);
            _positions[i] = segment.Position(u);
            _tangents[i] = tangent;
            _curvatures[i] = (second - tangent * Vector3.Dot(second, tangent)) / (speed * speed);

            var from = points[segmentIndex];
            var to = points[(segmentIndex + 1) % points.Length];
            var segmentStart = lengths[segmentIndex * Subdivisions];
            var fraction = (float)Math.Clamp(
                (distance - segmentStart) / (lengths[(segmentIndex + 1) * Subdivisions] - segmentStart), 0d, 1d);
            _halfWidths[i] = Vector2.Lerp(
                new(from.LeftHalfWidth, from.RightHalfWidth), new(to.LeftHalfWidth, to.RightHalfWidth), fraction);
            banks[i] = float.Lerp(from.Bank, to.Bank, fraction);
        }

        BuildFrame(banks);
    }

    /// <summary>Total length in meters.</summary>
    public float Length { get; }

    /// <summary>Whether distances wrap around.</summary>
    public bool IsClosed { get; }

    /// <summary>The distance between table samples, at most the requested spacing.</summary>
    public float SampleSpacing => _step;

    /// <summary>The number of control points.</summary>
    public int PointCount => _pointDistances.Length;

    /// <summary>The distance at which the path passes through control point <paramref name="index"/>.</summary>
    public float GetPointDistance(int index) => _pointDistances[index];

    /// <summary>Wraps a distance into [0, <see cref="Length"/>) on closed paths and clamps it on open ones.</summary>
    public float WrapDistance(float distance)
    {
        if (!float.IsFinite(distance)) throw new ArgumentOutOfRangeException(nameof(distance));
        if (!IsClosed) return Math.Clamp(distance, 0f, Length);
        var wrapped = distance % Length;
        if (wrapped < 0f) wrapped += Length;
        return wrapped < Length ? wrapped : 0f;
    }

    /// <summary>Samples the course at a distance in constant time.</summary>
    public CourseSample Sample(float distance)
    {
        distance = WrapDistance(distance);
        Locate(distance, out var i, out var t);
        Evaluate(i, t, out var position, out var forward);
        var up = Vector3.Lerp(_ups[i], _ups[i + 1], t);
        up = Vector3.Normalize(up - forward * Vector3.Dot(up, forward));
        var right = Vector3.Normalize(Vector3.Cross(forward, up));
        var curvature = Vector3.Lerp(_curvatures[i], _curvatures[i + 1], t);
        var widths = Vector2.Lerp(_halfWidths[i], _halfWidths[i + 1], t);
        return new CourseSample(distance, position, forward, up, right, widths.X, widths.Y,
            Vector3.Dot(curvature, right), Vector3.Dot(curvature, up));
    }

    private void Locate(float distance, out int index, out float t)
    {
        var scaled = distance / _step;
        index = Math.Clamp((int)scaled, 0, _steps - 1);
        t = Math.Clamp(scaled - index, 0f, 1f);
    }

    private void Evaluate(int i, float t, out Vector3 position, out Vector3 forward)
    {
        var a = _positions[i];
        var chord = _positions[i + 1] - a;
        var m0 = _tangents[i] * _step;
        var m1 = _tangents[i + 1] * _step;
        var c2 = 3f * chord - 2f * m0 - m1;
        var c3 = m0 + m1 - 2f * chord;
        position = a + t * (m0 + t * (c2 + t * c3));
        forward = Vector3.Normalize(m0 + t * (2f * c2 + 3f * t * c3));
    }

    private void BuildFrame(float[] banks)
    {
        var start = Perpendicular(Vector3.UnitY, _tangents[0])
            ?? Perpendicular(Vector3.UnitZ, _tangents[0])!.Value;
        CarryFrame(start);
        if (IsClosed)
        {
            // Restart from where the first lap ended, so levelled stretches agree across the seam.
            CarryFrame(_ups[_steps]);
            var twist = SignedAngle(_ups[_steps], _ups[0], _tangents[0]);
            for (var i = 1; i <= _steps; i++)
                _ups[i] = Rotate(_ups[i], _tangents[i], twist * i / _steps);
        }

        for (var i = 0; i <= _steps; i++)
            _ups[i] = Rotate(_ups[i], _tangents[i], banks[i]);
    }

    private void CarryFrame(Vector3 initial)
    {
        var up = initial;
        for (var i = 0; i <= _steps; i++)
        {
            var tangent = _tangents[i];
            up = Perpendicular(up, tangent) ?? up;
            var level = Vector3.UnitY - tangent * tangent.Y;
            var horizontal = level.Length();
            if (horizontal > 0.5f)
            {
                level /= horizontal;
                var weight = SmoothStep(0.5f, 0.9f, horizontal) * SmoothStep(0.5f, 0.95f, Vector3.Dot(up, level));
                if (weight > 0f)
                    up = Rotate(up, tangent, SignedAngle(up, level, tangent) * weight);
            }

            _ups[i] = up;
        }
    }

    private static Vector3? Perpendicular(Vector3 vector, Vector3 axis)
    {
        var result = vector - axis * Vector3.Dot(vector, axis);
        var length = result.Length();
        return length > 1e-4f ? result / length : null;
    }

    private static float SignedAngle(Vector3 from, Vector3 to, Vector3 axis) =>
        MathF.Atan2(Vector3.Dot(Vector3.Cross(from, to), axis), Vector3.Dot(from, to));

    // Rotates a vector perpendicular to the unit axis about it.
    private static Vector3 Rotate(Vector3 vector, Vector3 axis, float angle)
    {
        var (sin, cos) = MathF.SinCos(angle);
        return vector * cos + Vector3.Cross(axis, vector) * sin;
    }

    private static float SmoothStep(float from, float to, float value)
    {
        var t = Math.Clamp((value - from) / (to - from), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static void Validate(ReadOnlySpan<CoursePoint> points, bool closed, float sampleSpacing)
    {
        if (!float.IsFinite(sampleSpacing) || sampleSpacing <= 0f)
            throw new ArgumentOutOfRangeException(nameof(sampleSpacing), "The sample spacing must be positive and finite.");
        var minimum = closed ? 3 : 2;
        if (points.Length < minimum)
            throw new ArgumentException($"At least {minimum} control points are required.", nameof(points));

        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            if (!IsFinite(point.Position) || !float.IsFinite(point.Bank))
                throw new ArgumentException($"Control point {i} has a non-finite position or bank.", nameof(points));
            if (!(point.LeftHalfWidth > 0f && float.IsFinite(point.LeftHalfWidth)
                && point.RightHalfWidth > 0f && float.IsFinite(point.RightHalfWidth)))
                throw new ArgumentException($"Control point {i} needs positive, finite half widths.", nameof(points));
            if ((i > 0 || closed)
                && Vector3.Distance(point.Position, points[(i + points.Length - 1) % points.Length].Position) < MinPointSpacing)
                throw new ArgumentException($"Control point {i} duplicates the previous one.", nameof(points));
        }
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    // A cubic in u over [0, 1], relative to its first control point to keep precision far from the origin.
    private readonly record struct Segment(Vector3 Origin, Vector3 C1, Vector3 C2, Vector3 C3)
    {
        public static Segment Create(ReadOnlySpan<CoursePoint> points, int index, bool closed)
        {
            var count = points.Length;
            var p1 = points[index].Position;
            var p2 = points[(index + 1) % count].Position;
            var p0 = closed || index > 0 ? points[(index + count - 1) % count].Position : 2f * p1 - p2;
            var p3 = closed || index + 2 < count ? points[(index + 2) % count].Position : 2f * p2 - p1;

            var a = p0 - p1;
            var b = p2 - p1;
            var c = p3 - p1;
            var t01 = MathF.Sqrt(a.Length());
            var t12 = MathF.Sqrt(b.Length());
            var t23 = MathF.Sqrt((c - b).Length());
            // Nonuniform Catmull-Rom end tangents, scaled to u.
            var m1 = t12 * (-a / t01 - (b - a) / (t01 + t12) + b / t12);
            var m2 = t12 * (b / t12 - c / (t12 + t23) + (c - b) / t23);
            return new Segment(p1, m1, 3f * b - 2f * m1 - m2, m1 + m2 - 2f * b);
        }

        public Vector3 Position(float u) => Origin + u * (C1 + u * (C2 + u * C3));

        public Vector3 Derivative(float u) => C1 + u * (2f * C2 + 3f * u * C3);

        public Vector3 SecondDerivative(float u) => 2f * C2 + 6f * u * C3;

        // Three-point Gauss-Legendre quadrature of the speed.
        public double Length(float from, float to)
        {
            var half = (to - from) * 0.5f;
            var middle = from + half;
            var offset = half * 0.7745967f;
            return half * (5d / 9d * (Derivative(middle - offset).Length() + Derivative(middle + offset).Length())
                + 8d / 9d * Derivative(middle).Length());
        }
    }
}
