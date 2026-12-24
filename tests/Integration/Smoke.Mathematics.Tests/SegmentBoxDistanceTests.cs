using System.Numerics;
using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class SegmentBoxDistanceTests
{
    [Fact]
    public void DetectsCrossingWithBothEndpointsOutside()
    {
        var box = new BoundingBox3(-Vector3.One, Vector3.One);
        Assert.Equal(0f, box.DistanceSquared(new(-2f, 0f, 0f), new(2f, 0f, 0f)), 5);
        Assert.Equal(1f, box.DistanceSquared(new(-2f, 2f, 0f), new(2f, 2f, 0f)), 5);
        Assert.Equal(2f, box.DistanceSquared(new(2f, 2f, 0f), new(2f, 2f, 0f)), 5);
    }
}
