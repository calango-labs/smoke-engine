using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Camera distances in world units for a mesh pose. The lower bound is inclusive and the upper bound is exclusive.</summary>
public readonly struct MeshDistanceRange : IEquatable<MeshDistanceRange>
{
    /// <summary>1 / tan(60 degrees / 2). The distances of <see cref="ForLevel"/> apply to a camera with this focal length.</summary>
    public const float ReferenceFocalLength = 1.7320508f;

    // Bounds the overlap of two levels of detail, which are both drawn there.
    private const float MaximumFadeShare = 0.125f;

    private readonly float _minimum;
    private readonly float _maximum; // Zero without a limit.
    private readonly float _levelOffset;
    private readonly float _levelDrawDistance; // Zero for a range that is not a level of detail.

    /// <param name="minimum">The nearest distance at which to draw the mesh.</param>
    /// <param name="maximum">The distance at which to stop drawing, or positive infinity.</param>
    public MeshDistanceRange(float minimum, float maximum = float.PositiveInfinity)
    {
        if (!float.IsFinite(minimum) || minimum < 0f)
            throw new ArgumentOutOfRangeException(nameof(minimum));
        if (!(maximum > minimum))
            throw new ArgumentOutOfRangeException(nameof(maximum));
        _minimum = minimum;
        _maximum = float.IsPositiveInfinity(maximum) ? 0f : maximum;
    }

    private MeshDistanceRange(float start, float end, float offset, float drawDistance) : this(start, end)
    {
        if (!float.IsFinite(offset) || offset < 0f)
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (!(drawDistance > 0f))
            throw new ArgumentOutOfRangeException(nameof(drawDistance));
        _levelOffset = offset;
        _levelDrawDistance = drawDistance;
    }

    /// <summary>
    /// Creates the range of one level of detail. Its limits grow with the focal length of the camera, so a scope brings the detail back.
    /// </summary>
    /// <param name="start">Where the level begins for a vertical field of view of 60 degrees. Zero for the most detailed level.</param>
    /// <param name="end">Where the next level begins for the same field of view, or positive infinity.</param>
    /// <param name="offset">A distance added to both limits for any field of view, such as the one from the origin to the center of the mesh.</param>
    /// <param name="drawDistance">The distance at which every level stops being drawn for any field of view, or positive infinity.</param>
    public static MeshDistanceRange ForLevel(float start, float end, float offset = 0f, float drawDistance = float.PositiveInfinity) =>
        new(start, end, offset, drawDistance);

    /// <summary>The distance at which drawing stops for a vertical field of view of 60 degrees, or positive infinity.</summary>
    public float Maximum => (float)GetLimits(1f).Maximum;

    /// <summary>Whether <see cref="ForLevel"/> created the range.</summary>
    public bool IsLevel => _levelDrawDistance != 0f;

    /// <summary>Tests whether both ranges have the same distance limits.</summary>
    public bool Equals(MeshDistanceRange other) =>
        _minimum == other._minimum && _maximum == other._maximum &&
        _levelOffset == other._levelOffset && _levelDrawDistance == other._levelDrawDistance;

    public override bool Equals(object? obj) => obj is MeshDistanceRange other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_minimum, _maximum, _levelOffset, _levelDrawDistance);

    /// <summary>Tests the camera distance to the instance origin. The default range accepts all distances.</summary>
    /// <param name="zoom">The focal length of the camera divided by <see cref="ReferenceFocalLength"/>. It affects levels of detail only.</param>
    public bool Contains(Vector3 eye, Vector3 origin, float zoom = 1f)
    {
        if (IsUnlimited)
            return true;
        var (minimum, maximum) = GetLimits(zoom);
        return Contains(eye, origin, minimum, maximum);
    }

    /// <summary>
    /// Tests whether the mesh casts the shadow at this distance. Of two levels of detail the next one takes over as soon as it is
    /// complete, because it usually lies inside the previous one, whose shadow would darken it through the holes of the dissolve.
    /// </summary>
    /// <inheritdoc cref="EvaluateFadeFactor"/>
    public bool CastsShadow(Vector3 eye, Vector3 origin, float fadeBandMeters, float zoom = 1f)
    {
        if (IsUnlimited)
            return true;
        var (minimum, maximum) = GetLimits(zoom);
        if (IsLevel && minimum < maximum)
        {
            minimum -= GetBand(minimum, fadeBandMeters);
            if (maximum < _levelDrawDistance)
                maximum -= GetBand(maximum, fadeBandMeters);
        }
        return Contains(eye, origin, minimum, maximum);
    }

    /// <summary>
    /// Evaluates a [0, 1] fade factor. The mesh fades out over the last <paramref name="fadeBandMeters"/> before its maximum. It fades
    /// in before its minimum, and is complete one band before it, so two ranges that share a limit never leave a gap between them.
    /// </summary>
    /// <remarks>At each limit the band is at most an eighth of the limit distance.</remarks>
    /// <param name="eye">The camera position.</param>
    /// <param name="origin">The origin of the instance.</param>
    /// <param name="fadeBandMeters">The width of the dissolve. Zero switches at once.</param>
    /// <param name="zoom">The focal length of the camera divided by <see cref="ReferenceFocalLength"/>. It affects levels of detail only.</param>
    public float EvaluateFadeFactor(Vector3 eye, Vector3 origin, float fadeBandMeters, float zoom = 1f)
    {
        if (fadeBandMeters <= 0f || IsUnlimited)
            return 1f;

        var (minimum, maximum) = GetLimits(zoom);
        if (minimum >= maximum)
            return 0f;
        var distance = Math.Sqrt(DistanceSquared(eye, origin));
        var factor = 1d;

        if (minimum > 0d)
        {
            var band = GetBand(minimum, fadeBandMeters);
            if (distance <= minimum - 2d * band)
                return 0f;
            if (distance < minimum - band)
                factor = (distance - minimum) / band + 2d;
        }

        if (distance >= maximum)
            return 0f;
        if (double.IsFinite(maximum))
        {
            var band = GetBand(maximum, fadeBandMeters);
            if (distance > maximum - band)
                factor *= (maximum - distance) / band;
        }

        return (float)Math.Clamp(factor, 0d, 1d);
    }

    private bool IsUnlimited => _minimum == 0f && _maximum == 0f && _levelDrawDistance == 0f;

    private (double Minimum, double Maximum) GetLimits(float zoom)
    {
        var maximum = _maximum == 0f ? double.PositiveInfinity : _maximum;
        if (!IsLevel)
            return (_minimum, maximum);
        var minimum = _minimum == 0f ? 0d : (double)_minimum * zoom + _levelOffset;
        return (minimum, Math.Min(maximum * zoom + _levelOffset, _levelDrawDistance));
    }

    private static double GetBand(double limit, float fadeBandMeters) => Math.Min(fadeBandMeters, limit * MaximumFadeShare);

    private static bool Contains(Vector3 eye, Vector3 origin, double minimum, double maximum)
    {
        var squared = DistanceSquared(eye, origin);
        return squared >= minimum * minimum && squared < maximum * maximum;
    }

    private static double DistanceSquared(Vector3 eye, Vector3 origin)
    {
        var x = (double)eye.X - origin.X;
        var y = (double)eye.Y - origin.Y;
        var z = (double)eye.Z - origin.Z;
        return x * x + y * y + z * z;
    }
}
