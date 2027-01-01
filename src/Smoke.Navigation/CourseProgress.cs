using System.Numerics;

namespace Smoke.Navigation;

/// <summary>
/// One participant's progress along a <see cref="CoursePath"/>, accumulated as signed, unwrapped distance. Keep it in a
/// mutable field or array element and create it with <see cref="Start"/>; the default value is not usable.
/// </summary>
/// <remarks>
/// <see cref="TotalDistance"/> follows the position, so driving back and forth over the start line cannot accumulate
/// circuits. Larger totals are further along, which orders participants. A negative <see cref="LastDelta"/>, or a
/// growing gap between <see cref="FurthestDistance"/> and <see cref="TotalDistance"/>, indicates the wrong way.
/// </remarks>
public struct CourseProgress
{
    private readonly CoursePath _path;
    private Vector3 _position;

    private CourseProgress(CoursePath path) => _path = path;

    /// <summary>Unwrapped distance in meters.</summary>
    public double TotalDistance { get; private set; }

    /// <summary>The largest <see cref="TotalDistance"/> since the last start or reset.</summary>
    public double FurthestDistance { get; private set; }

    /// <summary>Distance along the path.</summary>
    public float Distance { get; private set; }

    /// <summary>Signed distance moved by the last <see cref="Update"/>; zero when it detected a jump.</summary>
    public float LastDelta { get; private set; }

    /// <summary>
    /// The result of the last query. After a jump, this is the rejected local result while the other members keep the
    /// last accepted state.
    /// </summary>
    public CourseProjection Projection { get; private set; }

    /// <summary>
    /// Forward passes over distance zero of a closed path, minus backward passes: the floor of
    /// <see cref="TotalDistance"/> over the length. It is -1 for a participant starting behind the line. Zero on open paths.
    /// </summary>
    public readonly int CompletedCircuits => _path.IsClosed ? (int)Math.Floor(TotalDistance / _path.Length) : 0;

    /// <summary>
    /// Starts tracking at the nearest point of the whole path. On closed paths the total begins within half a length
    /// of zero, so a grid behind the start line has a negative total.
    /// </summary>
    public static CourseProgress Start(CoursePath path, Vector3 position)
    {
        ArgumentNullException.ThrowIfNull(path);
        var projection = path.Project(position);
        var total = (double)projection.Distance;
        if (path.IsClosed && total >= path.Length * 0.5) total -= path.Length;
        return new CourseProgress(path)
        {
            _position = position,
            TotalDistance = total,
            FurthestDistance = total,
            Distance = projection.Distance,
            Projection = projection,
        };
    }

    /// <summary>
    /// Advances to <paramref name="position"/>. Returns false, leaving the progress unchanged, when the position moved
    /// more than <paramref name="window"/> meters since the last accepted one or its nearest point lies outside the
    /// window (teleport, shortcut or lost car). The game then decides: keep waiting, or call <see cref="Reset"/>.
    /// </summary>
    /// <param name="position">The participant's world position.</param>
    /// <param name="window">
    /// Search distance each way in meters. Keep it well above the movement of one update and below the distance along
    /// the path between sections that run close together.
    /// </param>
    public bool Update(Vector3 position, float window = 20f)
    {
        var projection = _path.Project(position, Distance, window);
        Projection = projection;
        var delta = projection.Distance - Distance;
        if (_path.IsClosed)
            delta -= _path.Length * MathF.Floor(delta / _path.Length + 0.5f);
        if (projection.AtWindowEdge || Vector3.DistanceSquared(position, _position) > window * window)
        {
            LastDelta = 0f;
            return false;
        }

        _position = position;
        Distance = projection.Distance;
        LastDelta = delta;
        TotalDistance += delta;
        FurthestDistance = Math.Max(FurthestDistance, TotalDistance);
        return true;
    }

    /// <summary>
    /// Re-seats the progress at an unwrapped distance chosen by the game, such as after a respawn. The next
    /// <see cref="Update"/> expects a position near that point of the centreline.
    /// </summary>
    public void Reset(double totalDistance)
    {
        if (!double.IsFinite(totalDistance)) throw new ArgumentOutOfRangeException(nameof(totalDistance));
        double length = _path.Length;
        if (_path.IsClosed)
            Distance = _path.WrapDistance((float)(totalDistance - length * Math.Floor(totalDistance / length)));
        else
            totalDistance = Distance = (float)Math.Clamp(totalDistance, 0d, length);
        var sample = _path.Sample(Distance);
        _position = sample.Position;
        TotalDistance = FurthestDistance = totalDistance;
        LastDelta = 0f;
        Projection = new CourseProjection(Distance, 0f, 0f, true, false);
    }
}
