using System.Numerics;

namespace Smoke.Navigation;

/// <summary>The course at one distance. <see cref="Forward"/>, <see cref="Up"/> and <see cref="Right"/> are orthonormal.</summary>
/// <param name="Distance">The wrapped (closed) or clamped (open) distance in meters.</param>
/// <param name="Position">The centreline point.</param>
/// <param name="Forward">The travel direction.</param>
/// <param name="Up">The surface normal, including bank. It points down at the top of a loop.</param>
/// <param name="Right">The cross product of <paramref name="Forward"/> and <paramref name="Up"/>.</param>
/// <param name="LeftHalfWidth">Width in meters to the left edge.</param>
/// <param name="RightHalfWidth">Width in meters to the right edge.</param>
/// <param name="Curvature">Signed turn rate in 1/m within the surface plane; positive turns right.</param>
/// <param name="VerticalCurvature">
/// Signed turn rate in 1/m toward <paramref name="Up"/>; positive is a dip or the inside of a loop, negative a crest.
/// </param>
public readonly record struct CourseSample(
    float Distance, Vector3 Position, Vector3 Forward, Vector3 Up, Vector3 Right,
    float LeftHalfWidth, float RightHalfWidth, float Curvature, float VerticalCurvature)
{
    /// <summary>
    /// The rotation taking -Z to <see cref="Forward"/> and +Y to <see cref="Up"/>, for example to respawn a vehicle
    /// at <c>Position + Up * clearance</c>.
    /// </summary>
    public Quaternion Orientation => Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
        Right.X, Right.Y, Right.Z, 0f,
        Up.X, Up.Y, Up.Z, 0f,
        -Forward.X, -Forward.Y, -Forward.Z, 0f,
        0f, 0f, 0f, 1f)));
}
