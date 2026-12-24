using System.Numerics;

namespace Smoke.Animation;

/// <summary>A joint's local translation, rotation and scale.</summary>
/// <remarks>
/// <see cref="ToMatrix"/> composes scale, then rotation, then translation in <c>System.Numerics</c> row-vector order,
/// matching glTF node TRS and <c>Smoke.Mathematics.Transform3</c>.
/// </remarks>
public readonly record struct JointTransform(Vector3 Translation, Quaternion Rotation, Vector3 Scale)
{
    public static JointTransform Identity { get; } = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    public Matrix4x4 ToMatrix()
    {
        var matrix = Matrix4x4.CreateFromQuaternion(Rotation);
        matrix.M11 *= Scale.X; matrix.M12 *= Scale.X; matrix.M13 *= Scale.X;
        matrix.M21 *= Scale.Y; matrix.M22 *= Scale.Y; matrix.M23 *= Scale.Y;
        matrix.M31 *= Scale.Z; matrix.M32 *= Scale.Z; matrix.M33 *= Scale.Z;
        matrix.Translation = Translation;
        return matrix;
    }
}
