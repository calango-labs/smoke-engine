using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>Projects an asset collider into a world-space oriented box.</summary>
public static class AssetColliderProjection
{
    public static SceneWorldBox ToWorld(in AssetColliderBox collider, in Transform3 transform, float minimumSize) =>
        ToWorld(collider.LocalCenter, collider.Size, collider.LocalOrientation, in transform, minimumSize);

    public static SceneWorldBox ToWorld(Vector3 localCenter, Vector3 localSize, Quaternion localOrientation,
        in Transform3 transform, float minimumSize)
    {
        var center = transform.TransformPoint(localCenter);
        var orientation = Quaternion.Normalize(transform.Orientation * localOrientation);
        // Entity scale acts on the asset axes, after rotation out of the collider's own axes.
        // With shear, project all three scaled edges onto the output box axes for a tight enclosure in that basis.
        var x = Vector3.Transform(Vector3.UnitX, localOrientation);
        var y = Vector3.Transform(Vector3.UnitY, localOrientation);
        var z = Vector3.Transform(Vector3.UnitZ, localOrientation);
        var inverse = Quaternion.Conjugate(localOrientation);
        var projectedSize = Vector3.Abs(Vector3.Transform(x * transform.Scale, inverse)) * localSize.X +
            Vector3.Abs(Vector3.Transform(y * transform.Scale, inverse)) * localSize.Y +
            Vector3.Abs(Vector3.Transform(z * transform.Scale, inverse)) * localSize.Z;
        var size = Vector3.Max(projectedSize, new Vector3(minimumSize));
        return new(center, size, orientation);
    }
}
