using Smoke.Graphics.Vulkan;
using Smoke.Mathematics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ShadowSceneBoundsTests
{
    private static readonly BoundingBox3 _unit = new(-Vector3.One, Vector3.One);

    private static ShadowSceneBounds Include(Vector3 position, Quaternion? orientation = null)
    {
        var bounds = new ShadowSceneBounds(new(-2f), new(2f));
        bounds.Include(new ViewFrustum.TransformedBox(in _unit, new Transform3(position, orientation ?? Quaternion.Identity, Vector3.One)));
        return bounds;
    }

    [Fact]
    public void GrowsOnlyWhenAnInstanceReachesBeyondIt()
    {
        var inside = Include(new(1f, 0f, -1f));
        Assert.Equal((new Vector3(-2f), new Vector3(2f)), (inside.Min, inside.Max));

        var outside = Include(new(10f, 0f, -5f));
        Assert.Equal((new Vector3(-2f, -2f, -6f), new Vector3(11f, 2f, 2f)), (outside.Min, outside.Max));
    }

    [Fact]
    public void CoversRotatedInstances()
    {
        var bounds = Include(new(10f, 0f, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4f));
        Assert.Equal(10f + MathF.Sqrt(2f), bounds.Max.X, 4);
    }

    [Theory]
    [InlineData(-60_000f)]
    [InlineData(1e30f)]
    public void IgnoresInstancesThatLeftTheWorld(float height)
    {
        var bounds = Include(new(0f, height, 0f));
        Assert.Equal((new Vector3(-2f), new Vector3(2f)), (bounds.Min, bounds.Max));
    }
}
