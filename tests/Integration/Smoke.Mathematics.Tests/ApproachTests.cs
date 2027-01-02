using System.Numerics;
using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class ApproachTests
{
    [Fact]
    public void VectorsApproachInAStraightLineAndStopAtTheTarget()
    {
        Assert.Equal(new Vector2(3f, 4f), ScalarMath.Approach(Vector2.Zero, new Vector2(6f, 8f), 5f));
        Assert.Equal(new Vector2(6f, 8f), ScalarMath.Approach(Vector2.Zero, new Vector2(6f, 8f), 50f));
        Assert.Equal(new Vector3(0f, 3f, 4f), ScalarMath.Approach(Vector3.Zero, new Vector3(0f, 6f, 8f), 5f));
        Assert.Equal(Vector3.One, ScalarMath.Approach(Vector3.One, Vector3.One, 0f));
        Assert.Equal(Vector2.Zero, ScalarMath.Approach(Vector2.Zero, Vector2.One, 0f));
    }

    [Theory]
    [InlineData(90f, 30f, 30f)]
    [InlineData(-90f, 30f, -30f)]
    [InlineData(20f, 30f, 20f)]
    [InlineData(180f, 30f, 30f)]
    [InlineData(179.999f, 30f, 30f)]
    public void DirectionsTurnByAtMostTheAngle(float target, float step, float expected)
    {
        var radians = float.DegreesToRadians(1f);
        var flat = AngleMath.TurnToward(Vector2.UnitX * 3f, At(target) * 2f, step * radians);
        Assert.Equal(1f, flat.Length(), 1e-5f);
        Assert.Equal(MathF.Abs(expected), Degrees(MathF.Acos(Math.Clamp(flat.X, -1f, 1f))), 0.05f);
        if (MathF.Abs(target) < 179f)
            Assert.Equal(expected, Degrees(MathF.Atan2(flat.Y, flat.X)), 0.01f);

        var direction = AngleMath.TurnToward(new(3f, 0f, 0f), new Vector3(At(target).X, 0f, At(target).Y), step * radians);
        Assert.Equal(1f, direction.Length(), 1e-5f);
        Assert.Equal(0f, direction.Y, 1e-4f);
        Assert.Equal(MathF.Abs(expected), Degrees(MathF.Acos(Math.Clamp(direction.X, -1f, 1f))), 0.05f);

        Vector2 At(float degrees) => new(MathF.Cos(degrees * radians), MathF.Sin(degrees * radians));
        static float Degrees(float angle) => float.RadiansToDegrees(angle);
    }

    [Fact]
    public void ZeroDirectionsHaveAResult()
    {
        Assert.Equal(Vector3.UnitZ, AngleMath.TurnToward(Vector3.Zero, Vector3.UnitZ * 2f, 0.1f));
        Assert.Equal(Vector3.UnitZ, AngleMath.TurnToward(Vector3.UnitZ * 2f, Vector3.Zero, 0.1f));
        Assert.Equal(Vector2.Zero, AngleMath.TurnToward(Vector2.Zero, Vector2.Zero, 0.1f));
        var down = AngleMath.TurnToward(Vector3.UnitY, -Vector3.UnitY, 0.5f);
        Assert.Equal(MathF.Cos(0.5f), down.Y, 1e-5f);
        Assert.Throws<ArgumentOutOfRangeException>(() => AngleMath.TurnToward(Vector3.UnitX, Vector3.UnitY, -1f));
    }
}