using Smoke.Extensions;
using System.Numerics;
using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class ArgumentValidationTests
{
    [Theory]
    [InlineData(0f)]
    [InlineData(0.5f)]
    [InlineData(1f)]
    public void NormalizedValuesAreAccepted(float value) =>
        ArgumentOutOfRangeException.ThrowIfNotNormalized(value);

    [Theory]
    [InlineData(-0.01f)]
    [InlineData(1.01f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void InvalidValuesReportCallerExpression(float value)
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => ArgumentOutOfRangeException.ThrowIfNotNormalized(value));
        Assert.Equal("value", exception.ParamName);
    }

    [Fact]
    public void FloatingPointChecksAcceptValidValuesAndInclusiveBounds()
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(-1f);
        ArgumentOutOfRangeException.ThrowIfNotFinite(-1d);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(float.Epsilon);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(double.Epsilon);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(0f);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(0d);
        ArgumentOutOfRangeException.ThrowIfNotInRange(-1f, -1f, 1f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(1f, -1f, 1f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(-1d, -1d, 1d);
        ArgumentOutOfRangeException.ThrowIfNotInRange(1d, -1d, 1d);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void BothFloatingPointTypesRejectNonFiniteValues(double invalid)
    {
        float single = (float)invalid;
        Assert.Equal("single", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFinite(single)).ParamName);
        Assert.Equal("invalid", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFinite(invalid)).ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFinitePositive(single));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFinitePositive(invalid));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(single));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(invalid));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotInRange(single, -1f, 1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotInRange(invalid, -1d, 1d));
    }

    [Fact]
    public void ChecksRejectInvalidSignsBoundsAndIntervals()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFinitePositive(0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFinitePositive(0d));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(-1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(-1d));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotInRange(2f, -1f, 1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotInRange(2d, -1d, 1d));
        Assert.Equal("min", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotInRange(0f, 2f, 1f)).ParamName);
        Assert.Equal("max", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotInRange(0d, 0d, double.NaN)).ParamName);
    }

    [Fact]
    public void MathTypesAcceptFiniteValues()
    {
        var vector2 = new Vector2(-1f, 2f);
        var vector3 = new Vector3(-1f, 2f, 3f);
        var vector4 = new Vector4(-1f, 2f, 3f, 4f);
        var quaternion = Quaternion.Identity;
        var matrix = Matrix4x4.Identity;

        ArgumentOutOfRangeException.ThrowIfNotFinite(vector2);
        ArgumentOutOfRangeException.ThrowIfNotFinite(vector3);
        ArgumentOutOfRangeException.ThrowIfNotFinite(vector4);
        ArgumentOutOfRangeException.ThrowIfNotFinite(quaternion);
        ArgumentOutOfRangeException.ThrowIfNotFinite(in matrix);
        ArgumentOutOfRangeException.ThrowIfAnyNotFinite([vector3, Vector3.One]);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(Vector3.UnitZ);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(Vector3.Zero);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(new Vector3(0.5f, 1f, 2f));

        Assert.True(vector2.IsAllFinite);
        Assert.True(vector3.IsAllFinite);
        Assert.True(vector4.IsAllFinite);
        Assert.True(quaternion.IsAllFinite);
        Assert.True(matrix.IsAllFinite);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void MathTypesRejectNonFiniteValues(float invalid)
    {
        var vector2 = new Vector2(1f, invalid);
        var vector3 = new Vector3(1f, 2f, invalid);
        var vector4 = new Vector4(1f, 2f, 3f, invalid);
        var quaternion = new Quaternion(1f, 2f, 3f, invalid);
        var matrix = Matrix4x4.Identity with { M44 = invalid };
        var nonFiniteDirection = new Vector3(invalid, 1f, 0f);
        var nonFiniteColor = new Vector3(0f, invalid, 0f);

        Assert.False(vector2.IsAllFinite);
        Assert.False(vector3.IsAllFinite);
        Assert.False(vector4.IsAllFinite);
        Assert.False(quaternion.IsAllFinite);
        Assert.False(matrix.IsAllFinite);

        Assert.Equal("vector2", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFinite(vector2)).ParamName);
        Assert.Equal("vector3", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFinite(vector3)).ParamName);
        Assert.Equal("vector4", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFinite(vector4)).ParamName);
        Assert.Equal("quaternion", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFinite(quaternion)).ParamName);
        Assert.Equal("matrix", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFinite(in matrix)).ParamName);
        Assert.Equal("vectors", Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            ReadOnlySpan<Vector3> vectors = [Vector3.Zero, vector3, Vector3.One];
            ArgumentOutOfRangeException.ThrowIfAnyNotFinite(vectors);
        }).ParamName);
        Assert.Equal("camera", Assert.Throws<ArgumentOutOfRangeException>(() =>
            ArgumentOutOfRangeException.ThrowIfAnyNotFinite([Vector3.Zero, vector3], "camera")).ParamName);
        Assert.Equal("nonFiniteDirection", Assert.Throws<ArgumentOutOfRangeException>(() =>
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(nonFiniteDirection)).ParamName);
        Assert.Equal("nonFiniteColor", Assert.Throws<ArgumentOutOfRangeException>(() =>
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(nonFiniteColor)).ParamName);
    }

    [Fact]
    public void VectorChecksRejectZeroAndNegativeComponents()
    {
        var zero = Vector3.Zero;
        var nearZero = new Vector3(1e-7f, 0f, 0f);
        var negativeX = new Vector3(-0.01f, 0f, 0f);
        var negativeY = new Vector3(0f, -0.01f, 0f);
        var negativeZ = new Vector3(0f, 0f, -0.01f);

        Assert.Equal("zero", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(zero)).ParamName);
        Assert.Equal("nearZero", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(nearZero)).ParamName);
        Assert.Equal("negativeX", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(negativeX)).ParamName);
        Assert.Equal("negativeY", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(negativeY)).ParamName);
        Assert.Equal("negativeZ", Assert.Throws<ArgumentOutOfRangeException>(() => ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(negativeZ)).ParamName);
    }

    [Fact]
    public void SmoothStepHandlesEqualReversedAndNaNEdges()
    {
        Assert.Equal(0f, ScalarMath.SmoothStep(0.5f, 0.5f, 0.2f));
        Assert.Equal(1f, ScalarMath.SmoothStep(0.5f, 0.5f, 0.5f));
        Assert.Equal(1f, ScalarMath.SmoothStep(0.5f, 0.5f, 0.9f));
        Assert.Equal(0.5f, ScalarMath.SmoothStep(0f, 1f, 0.5f), 5);
        Assert.Equal(0.5f, ScalarMath.SmoothStep(1f, 0f, 0.5f), 5);
        Assert.True(float.IsNaN(ScalarMath.SmoothStep(0.5f, 0.5f, float.NaN)));
        Assert.True(float.IsNaN(ScalarMath.SmoothStep(float.NaN, 1f, 0.5f)));
    }
}
