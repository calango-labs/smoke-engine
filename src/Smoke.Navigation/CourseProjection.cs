namespace Smoke.Navigation;

/// <summary>The nearest centreline point to a world position, expressed in the course frame there.</summary>
/// <param name="Distance">Distance along the course in meters.</param>
/// <param name="LateralOffset">Offset in meters along the surface; positive is to the right.</param>
/// <param name="Height">Offset in meters along the surface normal; positive is above.</param>
/// <param name="IsInsideWidth">
/// Whether <paramref name="LateralOffset"/> is between the edges. Height and overshoot past the ends of an open path
/// are not considered.
/// </param>
/// <param name="AtWindowEdge">
/// A local query stopped at the limit of its search window, so the true nearest point is probably outside it.
/// </param>
public readonly record struct CourseProjection(
    float Distance, float LateralOffset, float Height, bool IsInsideWidth, bool AtWindowEdge);
