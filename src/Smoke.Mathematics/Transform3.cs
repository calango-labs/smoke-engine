using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Mathematics;

/// <summary>A 3D transform with a unit quaternion and an explicit scale.</summary>
public readonly record struct Transform3(Vector3 Position, Quaternion Orientation, Vector3 Scale)
{
    public static Transform3 Identity { get; } = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    public bool IsFinite =>
        Position.IsAllFinite && Orientation.IsAllFinite && Scale.IsAllFinite;

    /// <summary>Builds a System.Numerics row-vector matrix that applies scale, rotation, then translation.</summary>
    public Matrix4x4 ToMatrix()
    {
        var matrix = Matrix4x4.CreateFromQuaternion(Orientation);
        matrix.M11 *= Scale.X; matrix.M12 *= Scale.X; matrix.M13 *= Scale.X;
        matrix.M21 *= Scale.Y; matrix.M22 *= Scale.Y; matrix.M23 *= Scale.Y;
        matrix.M31 *= Scale.Z; matrix.M32 *= Scale.Z; matrix.M33 *= Scale.Z;
        matrix.Translation = Position;
        return matrix;
    }

    /// <summary>Transforms a point in local space into parent/world space.</summary>
    public Vector3 TransformPoint(Vector3 point) =>
        Vector3.Transform(point * Scale, Orientation) + Position;

    /// <summary>
    /// Composes this local transform with a parent transform (assuming uniform/positive scale). The result equals
    /// <c>ToMatrix() * parent.ToMatrix()</c>: the local rotation is applied first, then the parent rotation.
    /// </summary>
    public Transform3 CombineWithParent(in Transform3 parent) => new(
        parent.TransformPoint(Position),
        Quaternion.Normalize(parent.Orientation * Orientation),
        Scale * parent.Scale);

    /// <summary>Converts a contiguous span of <see cref="Transform3"/> values into matrices with zero allocations.</summary>
    public static void ComposeMatrices(ReadOnlySpan<Transform3> source, Span<Matrix4x4> destination)
    {
        if (destination.Length < source.Length)
            throw new ArgumentException("Destination span must be at least as long as source.", nameof(destination));

        for (var i = 0; i < source.Length; i++)
            destination[i] = source[i].ToMatrix();
    }
}
