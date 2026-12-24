using System.Numerics;
using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class Transform3CompositionTests
{
    private const float Tolerance = 1e-4f;

    private static readonly Transform3 Parent = new(
        new Vector3(10f, -2f, 5f),
        Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f),
        new Vector3(2f));

    private static readonly Transform3 Child = new(
        new Vector3(1f, 0.5f, -3f),
        Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 6f),
        new Vector3(1.5f));

    [Fact]
    public void CombineWithParentMatrixEqualsChildMatrixTimesParentMatrix()
    {
        var combined = Child.CombineWithParent(in Parent).ToMatrix();
        var expected = Child.ToMatrix() * Parent.ToMatrix();

        AssertMatrixClose(expected, combined);
    }

    [Fact]
    public void CombineWithParentTransformsPointsLikeParentAfterChild()
    {
        var combined = Child.CombineWithParent(in Parent);
        var point = new Vector3(0.7f, -1.3f, 2.1f);

        var expected = Parent.TransformPoint(Child.TransformPoint(point));
        var actual = combined.TransformPoint(point);

        Assert.True(Vector3.Distance(expected, actual) < Tolerance, $"expected {expected} but was {actual}");
    }

    [Fact]
    public void CombineWithParentOrientationAppliesChildRotationBeforeParentRotation()
    {
        var combined = Child.CombineWithParent(in Parent);
        var direction = Vector3.UnitZ;

        var expected = Vector3.Transform(Vector3.Transform(direction, Child.Orientation), Parent.Orientation);
        var actual = Vector3.Transform(direction, combined.Orientation);

        Assert.True(Vector3.Distance(expected, actual) < Tolerance, $"expected {expected} but was {actual}");
    }

    private static void AssertMatrixClose(Matrix4x4 expected, Matrix4x4 actual)
    {
        float[] e =
        [
            expected.M11, expected.M12, expected.M13, expected.M14,
            expected.M21, expected.M22, expected.M23, expected.M24,
            expected.M31, expected.M32, expected.M33, expected.M34,
            expected.M41, expected.M42, expected.M43, expected.M44,
        ];
        float[] a =
        [
            actual.M11, actual.M12, actual.M13, actual.M14,
            actual.M21, actual.M22, actual.M23, actual.M24,
            actual.M31, actual.M32, actual.M33, actual.M34,
            actual.M41, actual.M42, actual.M43, actual.M44,
        ];
        for (var i = 0; i < 16; i++)
            Assert.True(MathF.Abs(e[i] - a[i]) < Tolerance, $"element {i}: expected {e[i]} but was {a[i]}");
    }
}
