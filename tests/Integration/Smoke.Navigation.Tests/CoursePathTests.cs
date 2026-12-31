using System.Numerics;
using Smoke.Navigation;
using Xunit;

namespace Smoke.Navigation.Tests;

[Collection(typeof(CourseAllocationMeasurements))]
public sealed class CoursePathTests
{
    private const float Radius = 100f;

    private static CoursePoint Point(float x, float y, float z, float bank = 0f) => new(new(x, y, z), 4f, 6f, bank);

    // Starts at the origin heading -Z and turns right (toward +X) around (radius, 0, 0).
    private static CoursePoint[] Circle(float radius = Radius, int count = 64, float bank = 0f) =>
        [.. Enumerable.Range(0, count).Select(i =>
        {
            var (sin, cos) = MathF.SinCos(MathF.Tau * i / count);
            return Point(radius - radius * cos, 0f, -radius * sin, bank);
        })];

    private static CoursePath FigureEight() => new(
        [.. Enumerable.Range(0, 64).Select(i =>
        {
            var a = MathF.Tau * i / 64;
            // Crosses itself in the plan view at t = 0 (ground) and t = pi (8 m bridge).
            return Point(100f * MathF.Sin(a), 4f * (1f - MathF.Cos(a)), 50f * MathF.Sin(2f * a));
        })], closed: true);

    private static void AssertFrame(CourseSample s)
    {
        Assert.Equal(1f, s.Forward.Length(), 1e-4f);
        Assert.Equal(1f, s.Up.Length(), 1e-4f);
        Assert.Equal(0f, Vector3.Dot(s.Forward, s.Up), 1e-4f);
        Assert.True(Vector3.Distance(s.Right, Vector3.Cross(s.Forward, s.Up)) < 1e-4f);
    }

    private static void AssertContinuous(CoursePath path, float maxStep = 0.5f)
    {
        var previous = path.Sample(0f);
        for (var d = maxStep; d <= path.Length + maxStep; d += maxStep)
        {
            var s = path.Sample(d);
            AssertFrame(s);
            Assert.True(Vector3.Distance(previous.Position, s.Position) <= maxStep * 1.01f);
            Assert.True(Vector3.Dot(previous.Forward, s.Forward) > 0.99f, $"forward at {d}");
            Assert.True(Vector3.Dot(previous.Up, s.Up) > 0.99f, $"up at {d}");
            previous = s;
        }
    }

    [Fact]
    public void CircleMatchesAnalyticLengthCurvatureAndRightDirection()
    {
        var path = new CoursePath(Circle(), closed: true);

        Assert.Equal(MathF.Tau * Radius, path.Length, 0.05f);
        for (var d = 0f; d < path.Length; d += 3.3f)
        {
            var s = path.Sample(d);
            Assert.Equal(1f / Radius, s.Curvature, 1e-4f);
            Assert.Equal(0f, s.VerticalCurvature, 1e-5f);
            Assert.Equal(Radius, Vector3.Distance(s.Position, new(Radius, 0f, 0f)), 0.02f);
            Assert.True(Vector3.Dot(s.Up, Vector3.UnitY) > 0.99999f);
            Assert.True(Vector3.Dot(s.Right, new Vector3(Radius, 0f, 0f) - s.Position) > 0f);
        }

        Assert.True(Vector3.Distance(path.Sample(0f).Forward, -Vector3.UnitZ) < 1e-4f);
        var reversed = Circle();
        Array.Reverse(reversed);
        Assert.Equal(-1f / Radius, new CoursePath(reversed, closed: true).Sample(10f).Curvature, 2e-4f);
    }

    [Fact]
    public void EllipseLengthAndDistanceSpacingAreUniform()
    {
        const float a = 120f, b = 60f;
        var path = new CoursePath(
            [.. Enumerable.Range(0, 64).Select(i => Point(a * MathF.Cos(MathF.Tau * i / 64), 0f, b * MathF.Sin(MathF.Tau * i / 64)))],
            closed: true);
        var h = MathF.Pow((a - b) / (a + b), 2f);
        var expected = MathF.PI * (a + b) * (1f + 3f * h / (10f + MathF.Sqrt(4f - 3f * h)));

        Assert.Equal(expected, path.Length, 0.2f);
        Assert.Equal(a / (b * b), MathF.Abs(path.Sample(0f).Curvature), 2e-3f);
        for (var d = 0f; d < path.Length - 0.4f; d += 0.37f)
            Assert.Equal(0.4f, Vector3.Distance(path.Sample(d).Position, path.Sample(d + 0.4f).Position), 2e-3f);
    }

    [Fact]
    public void PassesThroughControlPointsAndClosesTheSeam()
    {
        var path = FigureEight();
        var first = path.Sample(path.GetPointDistance(0));
        var seam = path.Sample(path.Length - 1e-3f);

        Assert.True(Vector3.Distance(first.Position, seam.Position) < 2e-3f);
        Assert.True(Vector3.Distance(first.Forward, seam.Forward) < 1e-3f);
        Assert.True(Vector3.Distance(first.Up, seam.Up) < 1e-3f);
        Assert.Equal(path.Sample(10f).Position, path.Sample(path.Length + 10f).Position, (x, y) => Vector3.Distance(x, y) < 1e-3f);
        Assert.Equal(path.Length - 10f, path.Sample(-10f).Distance, 1e-3f);
        AssertContinuous(path);

        CoursePoint[] points = [Point(0, 0, 0), Point(30, 2, -5), Point(35, 1, -60), Point(36, 0, -63), Point(-20, 5, -90)];
        var open = new CoursePath(points, closed: false);
        for (var i = 0; i < points.Length; i++)
            Assert.True(Vector3.Distance(points[i].Position, open.Sample(open.GetPointDistance(i)).Position) < 0.01f);
    }

    [Fact]
    public void BankRollsTheFrameAndKeepsWidths()
    {
        const float bank = 0.3f;
        var path = new CoursePath(Circle(bank: bank), closed: true);
        var s = path.Sample(50f);

        Assert.Equal(-MathF.Sin(bank), s.Right.Y, 1e-4f);
        Assert.Equal(MathF.Cos(bank), s.Up.Y, 1e-4f);
        Assert.Equal(MathF.Cos(bank) / Radius, s.Curvature, 2e-4f);
        Assert.Equal(4f, s.LeftHalfWidth);
        Assert.Equal(6f, s.RightHalfWidth);
    }

    [Fact]
    public void SlopedSpiralStaysLevel()
    {
        var path = new CoursePath(
            [.. Enumerable.Range(0, 64).Select(i =>
            {
                var (sin, cos) = MathF.SinCos(MathF.Tau * i / 24);
                return Point(30f * cos, i * 0.8f, 30f * sin);
            })], closed: false);

        for (var d = 0f; d < path.Length; d += 2f)
            Assert.Equal(0f, path.Sample(d).Right.Y, 1e-3f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VerticalLoopIsInvertedAtTheTopWithoutFlipping(bool closed)
    {
        const float r = 20f;
        var points = new List<CoursePoint> { Point(0, 0, 60), Point(0, 0, 30) };
        for (var i = 0; i < 24; i++)
        {
            var (sin, cos) = MathF.SinCos(MathF.Tau * i / 24);
            // A slight sideways drift keeps the entry and exit apart.
            points.Add(Point(i * 0.3f, r - r * cos, -r * sin));
        }

        points.AddRange([Point(8, 0, -5), Point(8, 0, -40)]);
        if (closed)
            points.AddRange([Point(30, 0, -80), Point(70, 0, -20), Point(70, 0, 60), Point(30, 0, 100)]);
        var path = new CoursePath([.. points], closed, 0.5f);

        var top = path.Sample(path.GetPointDistance(14));
        Assert.True(top.Up.Y < -0.95f);
        Assert.True(top.VerticalCurvature > 0.8f / r);
        Assert.True(path.Sample(path.GetPointDistance(points.Count - (closed ? 5 : 1))).Up.Y > 0.999f);
        AssertContinuous(path, 0.25f);
    }

    [Fact]
    public void ProjectionRoundTripsOffsets()
    {
        var path = FigureEight();
        var seed = 0f;
        for (var d = 0f; d < path.Length; d += 7.1f)
        {
            var s = path.Sample(d);
            var lateral = d % 3f - 1.5f;
            var position = s.Position + s.Right * lateral + s.Up * 0.5f;
            foreach (var p in new[] { path.Project(position), path.Project(position, seed, 20f) })
            {
                Assert.Equal(d, p.Distance, 0.02f);
                Assert.Equal(lateral, p.LateralOffset, 0.01f);
                Assert.Equal(0.5f, p.Height, 0.01f);
                Assert.True(p.IsInsideWidth);
                Assert.False(p.AtWindowEdge);
            }

            seed = d;
        }

        var edge = path.Sample(20f);
        Assert.True(path.Project(edge.Position + edge.Right * 5f).IsInsideWidth);
        Assert.False(path.Project(edge.Position - edge.Right * 5f).IsInsideWidth);
    }

    [Fact]
    public void LocalTrackingFollowsBothDecksOfABridge()
    {
        var path = FigureEight();
        var progress = CourseProgress.Start(path, path.Sample(0f).Position);
        for (var d = 1f; d < path.Length * 2f; d += 1f)
        {
            // Riding 3.5 m above the deck puts the lower crossing closer to the upper road than to its own.
            var s = path.Sample(d);
            Assert.True(progress.Update(s.Position + s.Up * 3.5f));
            Assert.Equal(d, (float)progress.TotalDistance, 0.5f);
        }
    }

    [Fact]
    public void HairpinDoesNotSnapToTheParallelLeg()
    {
        CoursePoint[] points =
        [
            Point(0, 0, 0), Point(0, 0, -40), Point(0, 0, -80), Point(5, 0, -88), Point(10, 0, -80), Point(10, 0, -40), Point(10, 0, 0),
        ];
        var path = new CoursePath(points, closed: false);
        var onFirstLeg = path.GetPointDistance(1);
        var nearOtherLeg = path.Sample(onFirstLeg).Position + Vector3.UnitX * 8f;

        var local = path.Project(nearOtherLeg, onFirstLeg, 20f);
        Assert.Equal(onFirstLeg, local.Distance, 1f);
        Assert.Equal(8f, local.LateralOffset, 0.2f);
        Assert.False(local.IsInsideWidth);
        Assert.True(path.Project(nearOtherLeg).Distance > path.Length * 0.5f);
    }

    [Fact]
    public void CircuitsCountForwardBackwardAndCannotBeFarmed()
    {
        var path = new CoursePath(Circle(), closed: true);
        var progress = CourseProgress.Start(path, path.Sample(-5f).Position);
        Assert.Equal(-5d, progress.TotalDistance, 0.01);
        Assert.Equal(-1, progress.CompletedCircuits);

        for (var i = 0; i < 20; i++)
        {
            Assert.True(progress.Update(path.Sample(3f).Position));
            Assert.Equal(0, progress.CompletedCircuits);
            Assert.True(progress.LastDelta > 0f);
            Assert.True(progress.Update(path.Sample(-3f).Position));
            Assert.Equal(-1, progress.CompletedCircuits);
            Assert.True(progress.LastDelta < 0f);
        }

        Assert.Equal(-3d, progress.TotalDistance, 0.01);
        Assert.Equal(3d, progress.FurthestDistance, 0.01);

        for (var d = -3f; d <= path.Length * 3f + 2f; d += 5f)
            Assert.True(progress.Update(path.Sample(d).Position));
        Assert.True(progress.Update(path.Sample(2f).Position));
        Assert.Equal(3, progress.CompletedCircuits);

        for (var d = path.Length * 3f; d >= -10f; d -= 5f)
            Assert.True(progress.Update(path.Sample(d).Position));
        Assert.Equal(-1, progress.CompletedCircuits);
        Assert.True(progress.FurthestDistance - progress.TotalDistance > path.Length * 3f);
    }

    [Fact]
    public void JumpsAreReportedUntilReset()
    {
        var path = new CoursePath(Circle(), closed: true);
        var progress = CourseProgress.Start(path, path.Sample(10f).Position);

        foreach (var target in new[] { 200f, path.Length - 100f, 45f })
        {
            Assert.False(progress.Update(path.Sample(target).Position));
            Assert.Equal(10d, progress.TotalDistance, 0.01);
            Assert.Equal(0f, progress.LastDelta);
        }

        // Cutting across to the other leg of a hairpin is accepted as staying abreast, never as progress along the lap.
        var hairpin = new CoursePath([Point(0, 0, 0), Point(0, 0, -60), Point(4, 0, -64), Point(8, 0, -60), Point(8, 0, 0)], closed: false);
        var cut = CourseProgress.Start(hairpin, new(0, 0, -20));
        Assert.True(cut.Update(new(8, 0, -20), window: 10f));
        Assert.Equal(20d, cut.TotalDistance, 1.0);

        progress.Reset(200d);
        Assert.True(progress.Update(path.Sample(201f).Position));
        Assert.Equal(201d, progress.TotalDistance, 0.01);

        // Driving away from the reset point faster than the window pins the search to its edge.
        Assert.False(progress.Update(path.Sample(208f).Position, window: 5f));
        progress.Reset(-4d);
        Assert.Equal(path.Length - 4f, progress.Distance, 0.01f);
        Assert.Equal(-1, progress.CompletedCircuits);
    }

    [Fact]
    public void OpenPathsClamp()
    {
        var path = new CoursePath([Point(0, 0, 0), Point(0, 0, -50)], closed: false);

        Assert.Equal(50f, path.Length, 1e-3f);
        Assert.Equal(0f, path.Sample(-5f).Distance);
        Assert.Equal(path.Length, path.Sample(999f).Distance);
        var beyond = path.Project(new(1, 0, -60), 45f, 20f);
        Assert.Equal(path.Length, beyond.Distance, 1e-3f);
        Assert.False(beyond.AtWindowEdge);
        var progress = CourseProgress.Start(path, new(0, 0, -45));
        progress.Reset(1000d);
        Assert.Equal(path.Length, (float)progress.TotalDistance);
        Assert.Equal(0, progress.CompletedCircuits);
    }

    [Fact]
    public void OrientationMapsVehicleAxes()
    {
        var s = new CoursePath(Circle(bank: 0.4f), closed: true).Sample(120f);

        Assert.True(Vector3.Distance(Vector3.Transform(-Vector3.UnitZ, s.Orientation), s.Forward) < 1e-4f);
        Assert.True(Vector3.Distance(Vector3.Transform(Vector3.UnitY, s.Orientation), s.Up) < 1e-4f);
        Assert.True(Vector3.Distance(Vector3.Transform(Vector3.UnitX, s.Orientation), s.Right) < 1e-4f);
    }

    [Fact]
    public void RejectsInvalidInput()
    {
        CoursePoint[] line = [Point(0, 0, 0), Point(0, 0, -10)];
        Assert.Throws<ArgumentException>(() => new CoursePath([Point(0, 0, 0)], false));
        Assert.Throws<ArgumentException>(() => new CoursePath(line, true));
        Assert.Throws<ArgumentException>(() => new CoursePath([line[0], line[0]], false));
        Assert.Throws<ArgumentException>(() => new CoursePath([.. line, Point(5, 0, 0), line[0]], true));
        Assert.Throws<ArgumentException>(() => new CoursePath([line[0], Point(float.NaN, 0, 0)], false));
        Assert.Throws<ArgumentException>(() => new CoursePath([line[0], line[1] with { LeftHalfWidth = 0f }], false));
        Assert.Throws<ArgumentException>(() => new CoursePath([line[0], line[1] with { RightHalfWidth = float.PositiveInfinity }], false));
        Assert.Throws<ArgumentException>(() => new CoursePath([line[0], line[1] with { Bank = float.NaN }], false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoursePath(line, false, 0f));
        Assert.Throws<ArgumentException>(() => new CoursePath(line, false, 1e-9f));

        var path = new CoursePath(line, false);
        Assert.Throws<ArgumentOutOfRangeException>(() => path.Sample(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => path.Project(new Vector3(float.NaN)));
        Assert.Throws<ArgumentOutOfRangeException>(() => path.Project(default, 0f, 0f));
    }

    [Fact]
    public void QueriesDoNotAllocate()
    {
        var path = FigureEight();
        var progress = CourseProgress.Start(path, path.Sample(0f).Position);
        Run();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Run()
        {
            progress.Reset(0d);
            for (var d = 0f; d < 200f; d += 1f)
            {
                var s = path.Sample(d);
                progress.Update(s.Position);
                _ = path.Project(s.Position);
                _ = s.Orientation;
            }
        }
    }

    [Fact]
    public void LocalQueryWorkDoesNotGrowWithPathLength()
    {
        var small = new CoursePath(Circle(100f), closed: true);
        var large = new CoursePath(Circle(5000f, 1600), closed: true);

        small.Project(small.Sample(50f).Position, 50f, 20f, out var smallWork);
        large.Project(large.Sample(50f).Position, 50f, 20f, out var largeWork);

        Assert.InRange(largeWork, 40, 43);
        Assert.InRange(smallWork, 40, 43);
    }

    [Fact]
    public void BuildsDeterministically()
    {
        var a = FigureEight();
        var b = FigureEight();
        for (var d = 0f; d < a.Length; d += 5f)
            Assert.Equal(a.Sample(d), b.Sample(d));
    }
}
