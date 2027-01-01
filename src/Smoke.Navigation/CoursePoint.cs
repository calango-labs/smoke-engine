using System.Numerics;

namespace Smoke.Navigation;

/// <summary>A control point of a <see cref="CoursePath"/>.</summary>
/// <param name="Position">A point on the centreline; the path passes through it.</param>
/// <param name="LeftHalfWidth">Positive width in meters from the centreline to the left edge.</param>
/// <param name="RightHalfWidth">Positive width in meters from the centreline to the right edge.</param>
/// <param name="Bank">
/// Roll in radians about the travel direction, relative to the path's reference frame; positive lowers the right edge.
/// It is interpolated linearly in distance and never wrapped, so values beyond ±π roll the surface over.
/// </param>
public readonly record struct CoursePoint(Vector3 Position, float LeftHalfWidth, float RightHalfWidth, float Bank = 0f);
