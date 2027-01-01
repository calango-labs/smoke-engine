using System.Numerics;

namespace Smoke.Navigation;

/// <summary>
/// A driving line over a <see cref="CoursePath"/> and the speed to hold along it, computed once for a vehicle
/// capability. Immutable, so any number of <see cref="CourseDriver"/> instances can share it.
/// </summary>
/// <remarks>
/// Speeds respect cornering grip on the line (including bank, dips and crests), then braking and acceleration, each
/// reduced by the grip already used for cornering and adjusted for slope. Closed paths wrap across the seam.
/// </remarks>
public sealed class CourseDriveProfile
{
    private const float TargetSpacing = 2f;
    private const float MinimumSpeed = 3f;
    private const int Iterations = 300;

    private readonly float[] _offsets;
    private readonly float[] _speedSquared;
    // Speeds for driving parallel to the course at the left bound, the centre and the right bound.
    private readonly float[] _leftSpeedSquared;
    private readonly float[] _centreSpeedSquared;
    private readonly float[] _rightSpeedSquared;
    private readonly float[] _low;
    private readonly float[] _high;
    private readonly float _step;

    /// <summary>Builds a profile.</summary>
    /// <param name="path">The course.</param>
    /// <param name="limits">The vehicle capability.</param>
    /// <param name="lateralOffsets">
    /// The driving line as offsets (positive right) spaced evenly in distance: from 0 to just before the length on
    /// closed paths, both ends included on open ones. One value is a constant offset. Values are clamped to the usable
    /// width. When empty, a line that flattens the corners is computed.
    /// </param>
    public CourseDriveProfile(CoursePath path, in CourseDriveLimits limits, ReadOnlySpan<float> lateralOffsets = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        limits.Validate();
        foreach (var offset in lateralOffsets)
        {
            if (!float.IsFinite(offset))
                throw new ArgumentException("Offsets must be finite.", nameof(lateralOffsets));
        }

        Path = path;
        Limits = limits;
        var intervals = Math.Max(8, (int)Math.Ceiling(path.Length / TargetSpacing));
        _step = path.Length / intervals;
        var count = path.IsClosed ? intervals : intervals + 1;

        var samples = new CourseSample[count];
        var low = new float[count];
        var high = new float[count];
        for (var i = 0; i < count; i++)
        {
            samples[i] = path.Sample(i * _step);
            GetBounds(samples[i], out low[i], out high[i]);
        }

        _offsets = new float[count];
        if (lateralOffsets.IsEmpty)
            SmoothLine(samples, low, high);
        else
            Resample(lateralOffsets, low, high);

        _low = low;
        _high = high;
        _speedSquared = BuildSpeeds(samples, _offsets);
        _leftSpeedSquared = BuildSpeeds(samples, low);
        _centreSpeedSquared = BuildSpeeds(samples, new float[count]);
        _rightSpeedSquared = BuildSpeeds(samples, high);
    }

    /// <summary>The course.</summary>
    public CoursePath Path { get; }

    /// <summary>The capability the profile was built for.</summary>
    public CourseDriveLimits Limits { get; }

    /// <summary>The line's lateral offset at a distance; positive is right of the centreline.</summary>
    public float GetOffset(float distance)
    {
        Locate(distance, out var a, out var b, out var t);
        return float.Lerp(_offsets[a], _offsets[b], t);
    }

    /// <summary>The speed in m/s to hold at a distance.</summary>
    public float GetSpeed(float distance)
    {
        Locate(distance, out var a, out var b, out var t);
        return MathF.Sqrt(float.Lerp(_speedSquared[a], _speedSquared[b], t));
    }

    // The speed to hold when keeping a constant offset from the centreline instead of following the line.
    internal float GetParallelSpeed(float distance, float offset)
    {
        Locate(distance, out var a, out var b, out var t);
        var centre = float.Lerp(_centreSpeedSquared[a], _centreSpeedSquared[b], t);
        var right = offset >= 0f;
        var side = right ? _rightSpeedSquared : _leftSpeedSquared;
        var bounds = right ? _high : _low;
        var bound = float.Lerp(bounds[a], bounds[b], t);
        var weight = MathF.Abs(bound) > 1e-3f ? Math.Clamp(offset / bound, 0f, 1f) : 0f;
        return MathF.Sqrt(float.Lerp(centre, float.Lerp(side[a], side[b], t), weight));
    }

    /// <summary>The offsets that keep the vehicle and its margin inside the course.</summary>
    internal void GetBounds(in CourseSample sample, out float low, out float high)
    {
        var inset = Limits.HalfWidth + Limits.EdgeMargin;
        low = -MathF.Max(0f, sample.LeftHalfWidth - inset);
        high = MathF.Max(0f, sample.RightHalfWidth - inset);
    }

    private void Locate(float distance, out int a, out int b, out float t)
    {
        var scaled = Path.WrapDistance(distance) / _step;
        var count = _offsets.Length;
        a = Math.Min((int)scaled, Path.IsClosed ? count - 1 : count - 2);
        t = Math.Clamp(scaled - a, 0f, 1f);
        b = a + 1 == count ? 0 : a + 1;
    }

    private void Resample(ReadOnlySpan<float> source, float[] low, float[] high)
    {
        var sourceIntervals = Path.IsClosed ? source.Length : source.Length - 1;
        for (var i = 0; i < _offsets.Length; i++)
        {
            var value = source[0];
            if (source.Length > 1)
            {
                var scaled = i * _step / Path.Length * sourceIntervals;
                var a = Math.Min((int)scaled, source.Length - (Path.IsClosed ? 1 : 2));
                value = float.Lerp(source[a], source[(a + 1) % source.Length], Math.Clamp(scaled - a, 0f, 1f));
            }

            _offsets[i] = Math.Clamp(value, low[i], high[i]);
        }
    }

    // Gauss-Seidel descent on the squared turn curvature, coarse to fine so long bends converge. The gradient uses
    // signed curvatures, not raw second differences, which would reward crowding into the inside of corners.
    private void SmoothLine(CourseSample[] samples, float[] low, float[] high)
    {
        var count = samples.Length;
        var closed = Path.IsClosed;
        for (var stride = 16; stride >= 1; stride /= 2)
        {
            var nodes = closed ? count / stride : (count - 1) / stride + 1;
            if (nodes < 8) continue;

            var index = new int[nodes];
            for (var n = 0; n < nodes; n++)
                index[n] = (int)((long)n * (closed ? count : count - 1) / (closed ? nodes : nodes - 1));

            for (var iteration = 0; iteration < Iterations; iteration++)
            {
                for (var n = closed ? 0 : 2; n < (closed ? nodes : nodes - 2); n++)
                {
                    var i = index[n];
                    var spacing = Vector3.Distance(Point(n - 1), Point(n + 1)) * 0.5f;
                    var change = (Curvature(n - 1) - 2f * Curvature(n) + Curvature(n + 1)) * spacing * spacing / 6f;
                    _offsets[i] = Math.Clamp(_offsets[i] - change, low[i], high[i]);
                }
            }

            // Fill the samples between nodes.
            for (var n = 0; n < (closed ? nodes : nodes - 1); n++)
            {
                var from = index[n];
                var to = n + 1 < nodes ? index[n + 1] : count;
                for (var i = from + 1; i < to; i++)
                {
                    var value = float.Lerp(_offsets[from], _offsets[to % count], (i - from) / (float)(to - from));
                    _offsets[i] = Math.Clamp(value, low[i], high[i]);
                }
            }

            int Index(int n) => index[(n + nodes) % nodes];

            // Points are taken relative to the first sample to keep precision far from the origin.
            Vector3 Point(int n)
            {
                var i = Index(n);
                return samples[i].Position - samples[0].Position + samples[i].Right * _offsets[i];
            }

            // Signed turn rate at a node, positive to the right; an open path is straight beyond its ends.
            float Curvature(int n)
            {
                if (!closed && (n <= 0 || n >= nodes - 1)) return 0f;
                var point = Point(n);
                var a = point - Point(n - 1);
                var b = Point(n + 1) - point;
                var turn = Vector3.Normalize(b) - Vector3.Normalize(a);
                return Vector3.Dot(turn, samples[Index(n)].Right) * 2f / (a.Length() + b.Length());
            }
        }
    }

    private float[] BuildSpeeds(CourseSample[] samples, float[] offsets)
    {
        var speedSquared = new float[samples.Length];
        var count = samples.Length;
        var closed = Path.IsClosed;
        var points = new Vector3[count];
        for (var i = 0; i < count; i++)
            points[i] = samples[i].Position + samples[i].Right * offsets[i];

        var lateral = new float[count];
        var vertical = new float[count];
        var lengths = new float[count];
        for (var i = 0; i < count; i++)
        {
            var previous = closed ? (i + count - 1) % count : Math.Max(i - 1, 0);
            var next = closed ? (i + 1) % count : Math.Min(i + 1, count - 1);
            lengths[i] = Vector3.Distance(points[i], points[next]);
            if (previous == i || next == i) continue;

            var a = points[i] - points[previous];
            var b = points[next] - points[i];
            var turn = (Vector3.Normalize(b) - Vector3.Normalize(a)) * (2f / (a.Length() + b.Length()));
            lateral[i] = Vector3.Dot(turn, samples[i].Right);
            vertical[i] = Vector3.Dot(turn, samples[i].Up);
        }

        var friction = Limits.LateralAcceleration / Limits.Gravity;
        var turning = new float[count];
        var normalCurvature = new float[count];
        for (var i = 0; i < count; i++)
        {
            float meanLateral = 0f, meanVertical = 0f;
            for (var j = -2; j <= 2; j++)
            {
                var k = closed ? ((i + j) % count + count) % count : Math.Clamp(i + j, 0, count - 1);
                meanLateral += lateral[k] * 0.2f;
                meanVertical += vertical[k] * 0.2f;
            }

            // Averaging spreads curvature steps, and the neighbors keep a peak from falling between samples.
            var before = closed ? (i + count - 1) % count : Math.Max(i - 1, 0);
            var after = closed ? (i + 1) % count : Math.Min(i + 1, count - 1);
            turning[i] = MathF.Max(MathF.Abs(meanLateral),
                MathF.Max(MathF.Abs(lateral[i]), MathF.Max(MathF.Abs(lateral[before]), MathF.Abs(lateral[after]))));
            normalCurvature[i] = MathF.Min(vertical[i], meanVertical);

            var side = lateral[i] >= 0f ? 1f : -1f;
            var up = samples[i].Up.Y;
            var demand = turning[i] - friction * normalCurvature[i];
            var supply = Limits.Gravity * (friction * up - side * samples[i].Right.Y);
            var limit = Limits.MaxSpeed * Limits.MaxSpeed;
            if (demand > 1e-6f)
                limit = MathF.Min(limit, MathF.Max(supply, 0f) / demand);
            // Stay on the ground over crests.
            if (normalCurvature[i] < -1e-6f && up > 0f)
                limit = MathF.Min(limit, 0.8f * Limits.Gravity * up / -normalCurvature[i]);
            speedSquared[i] = MathF.Max(limit, MathF.Min(MinimumSpeed, Limits.MaxSpeed) * MathF.Min(MinimumSpeed, Limits.MaxSpeed));
        }

        // Starting both passes at the slowest sample settles a closed lap in one sweep each.
        var slowest = 0;
        for (var i = 1; i < count; i++)
        {
            if (speedSquared[i] < speedSquared[slowest]) slowest = i;
        }

        var steps = closed ? count : count - 1;
        for (var n = 1; n <= steps; n++)
        {
            var i = closed ? ((slowest - n) % count + count) % count : count - 1 - n;
            var next = (i + 1) % count;
            var rate = Available(Limits.BrakingDeceleration, next) + Limits.Gravity * samples[i].Forward.Y;
            speedSquared[i] = MathF.Min(speedSquared[i], speedSquared[next] + 2f * MathF.Max(rate, 0.5f) * lengths[i]);
        }

        for (var n = 1; n <= steps; n++)
        {
            var i = closed ? (slowest + n) % count : n;
            var previous = (i + count - 1) % count;
            var rate = Available(Limits.Acceleration, previous) - Limits.Gravity * samples[previous].Forward.Y;
            speedSquared[i] = MathF.Min(speedSquared[i], speedSquared[previous] + 2f * MathF.Max(rate, 0.5f) * lengths[previous]);
        }

        return speedSquared;

        // What remains of the grip for braking or accelerating while cornering at this sample.
        float Available(float limit, int i)
        {
            var used = Math.Clamp(speedSquared[i] * turning[i] / Limits.LateralAcceleration, 0f, 1f);
            return limit * MathF.Max(0.2f, MathF.Sqrt(1f - used * used));
        }
    }
}
