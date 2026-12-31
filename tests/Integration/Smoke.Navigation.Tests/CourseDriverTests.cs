using System.Numerics;
using Smoke.Navigation;
using Xunit;

namespace Smoke.Navigation.Tests;

[Collection(typeof(CourseAllocationMeasurements))]
public sealed class CourseDriverTests
{
    private static readonly CourseDriveLimits Limits = new(40f, 8f, 9f, 5f, 1f);

    private static CoursePoint Point(float x, float z, float y = 0f, float bank = 0f) => new(new(x, y, z), 6f, 6f, bank);

    // Two straights of 200 m joined by a tight hairpin at one end and a wide turn at the other.
    private static CoursePath Circuit() => new(
    [
        Point(0, 100), Point(0, 50), Point(0, 0), Point(0, -50), Point(0, -100), Point(8, -114), Point(20, -114),
        Point(28, -100), Point(28, -50), Point(40, 0), Point(70, 40), Point(70, 100), Point(50, 140), Point(15, 135),
    ], closed: true);

    private static float LapSeconds(CourseDriveProfile profile)
    {
        var time = 0f;
        var step = profile.Path.Length / 1000f;
        for (var d = 0f; d < profile.Path.Length; d += step)
            time += step / profile.GetSpeed(d);
        return time;
    }

    private static CourseDriver Driver(CourseDriveProfile profile) =>
        new(profile, new CourseDriverSettings(2.7f, 0.5f));

    private static CourseCarState Car(CoursePath path, float distance, float lateral, float speed)
    {
        var s = path.Sample(distance);
        return new(s.Position + s.Right * lateral, s.Orientation, speed, s.Distance, lateral);
    }

    [Fact]
    public void BrakesBeforeTheHairpinWithinTheLimits()
    {
        var path = Circuit();
        var profile = new CourseDriveProfile(path, Limits, [0f]);
        var hairpin = path.GetPointDistance(5);
        var apex = Enumerable.Range(0, 40).Min(i => profile.GetSpeed(hairpin + i * 0.5f));

        Assert.True(apex < 14f);
        Assert.True(profile.GetSpeed(hairpin - 25f) < 24f);
        Assert.True(profile.GetSpeed(hairpin - 25f) > apex + 4f);
        Assert.True(profile.GetSpeed(hairpin - 100f) > 30f);
        for (var d = 0f; d < path.Length; d += 2f)
        {
            var v = profile.GetSpeed(d);
            var next = profile.GetSpeed(d + 2f);
            Assert.True(v <= Limits.MaxSpeed + 1e-3f);
            // Centreline offsets, so the path's own curvature is the line's.
            Assert.True(v * v * MathF.Abs(path.Sample(d).Curvature) <= Limits.LateralAcceleration * 1.1f, $"grip at {d}: {v * v * MathF.Abs(path.Sample(d).Curvature)}");
            Assert.True((v * v - next * next) / 4f <= Limits.BrakingDeceleration * 1.05f, $"braking at {d}");
            Assert.True((next * next - v * v) / 4f <= Limits.Acceleration * 1.05f, $"acceleration at {d}");
        }
    }

    [Fact]
    public void BankAndDipsRaiseCornerSpeedAndCrestsLowerIt()
    {
        static float Speed(float bank)
        {
            var path = new CoursePath([.. Enumerable.Range(0, 32).Select(i =>
            {
                var (sin, cos) = MathF.SinCos(MathF.Tau * i / 32);
                return Point(50f - 50f * cos, -50f * sin, bank: bank);
            })], closed: true);
            return new CourseDriveProfile(path, Limits, [0f]).GetSpeed(10f);
        }

        Assert.Equal(20f, Speed(0f), 0.2f);
        Assert.True(Speed(0.2f) > 22f);
        Assert.True(Speed(-0.2f) < 18f);

        var hill = new CoursePath(
        [
            Point(0, 0), Point(0, -40), Point(0, -60, 4), Point(0, -80), Point(0, -120),
        ], closed: false);
        var profile = new CourseDriveProfile(hill, Limits);
        Assert.True(profile.GetSpeed(hill.GetPointDistance(2)) < 0.6f * Limits.MaxSpeed);
    }

    [Fact]
    public void WrapsBrakingAcrossTheSeam()
    {
        var path = Circuit();
        var points = Enumerable.Range(0, path.PointCount).Select(i => path.Sample(path.GetPointDistance(i)))
            .Select(s => Point(s.Position.X, s.Position.Z)).ToArray();
        // Start the lap just before the hairpin, so braking for it belongs to the end of the previous lap.
        var rotated = new CoursePath([.. points[5..], .. points[..5]], closed: true);
        var profile = new CourseDriveProfile(rotated, Limits, [0f]);

        Assert.Equal(profile.GetSpeed(0f), profile.GetSpeed(rotated.Length - 0.01f), 0.2f);
        Assert.True(profile.GetSpeed(rotated.Length - 25f) < 26f);
        for (var d = rotated.Length - 60f; d < rotated.Length + 60f; d += 2f)
        {
            var v = profile.GetSpeed(d);
            var next = profile.GetSpeed(d + 2f);
            Assert.True((v * v - next * next) / 4f <= Limits.BrakingDeceleration * 1.05f);
        }
    }

    [Fact]
    public void RacingLineStaysInsideAndBeatsTheCentreline()
    {
        var path = Circuit();
        var line = new CourseDriveProfile(path, Limits);
        var centre = new CourseDriveProfile(path, Limits, [0f]);
        var again = new CourseDriveProfile(path, Limits);
        var widest = 0f;

        for (var d = 0f; d < path.Length; d += 1f)
        {
            Assert.InRange(line.GetOffset(d), -4.5f - 1e-3f, 4.5f + 1e-3f);
            Assert.Equal(line.GetOffset(d), again.GetOffset(d));
            Assert.Equal(line.GetSpeed(d), again.GetSpeed(d));
            widest = MathF.Max(widest, MathF.Abs(line.GetOffset(d)));
        }

        Assert.True(widest > 3f);
        Assert.True(LapSeconds(line) < LapSeconds(centre) * 0.95f);
        // Outside, inside, outside: the apex and the approach are on opposite sides.
        var apex = (path.GetPointDistance(5) + path.GetPointDistance(6)) * 0.5f;
        Assert.True(line.GetOffset(apex) > 2f, $"{string.Join(" ", Enumerable.Range(-8, 17).Select(i => $"{line.GetOffset(apex + i * 5):F1}"))} widest {widest} {LapSeconds(line)} {LapSeconds(centre)}");
        Assert.True(line.GetOffset(path.GetPointDistance(5) - 30f) < -2f);
    }

    [Fact]
    public void UsesAndClampsTheCallersLine()
    {
        var path = Circuit();
        var profile = new CourseDriveProfile(path, Limits, [2f, 100f]);

        Assert.Equal(2f, profile.GetOffset(0f));
        Assert.Equal(4.5f, profile.GetOffset(path.Length * 0.5f), 0.02f);
    }

    [Fact]
    public void PassesOnTheSideThatFitsAndFollowsWhenNoneDoes()
    {
        var path = Circuit();
        var profile = new CourseDriveProfile(path, Limits, [0f]);
        var car = Car(path, 20f, 0f, 20f);

        var driver = Driver(profile);
        CourseDriveCommand command = default;
        CourseOpponent[] onTheRight = [new(35f, 2f, 10f, 1f)];
        for (var i = 0; i < 120; i++)
            command = driver.Update(car, 1f / 60f, onTheRight);
        Assert.True(command.LateralOffset < -1f);

        driver.Reset();
        // On the straight, where braking is not shared with cornering.
        car = Car(path, 100f, 0f, 20f);
        CourseOpponent[] wall = [new(107f, -3.5f, 0f, 1f), new(107f, 0f, 0f, 1f), new(107f, 3.5f, 0f, 1f)];
        for (var i = 0; i < 120; i++)
            command = driver.Update(car, 1f / 60f, wall);
        Assert.True(command.TargetSpeed < 1f);
        Assert.True(command.Brake > 0.9f);
        Assert.Equal(0f, command.LateralOffset, 0.01f);
    }

    [Fact]
    public void SeesOpponentsAcrossTheSeamAndKeepsOffTheCarBeside()
    {
        var path = Circuit();
        var profile = new CourseDriveProfile(path, Limits, [0f]);

        var follow = Driver(profile).Update(Car(path, path.Length - 3f, 0f, 20f), 0.1f, [new(5f, 0f, 2f, 1f)]);
        Assert.True(follow.TargetSpeed < 8f);

        var beside = Driver(profile).Update(Car(path, 20f, 1f, 20f), 0.1f, [new(20f, -0.5f, 20f, 1f)]);
        Assert.True(beside.LateralOffset > 2f);
        Assert.True(beside.Steer > 0f);
    }

    [Fact]
    public void ReactsToWhereAMovingOpponentIsHeading()
    {
        var path = Circuit();
        var profile = new CourseDriveProfile(path, Limits, [0f]);
        var car = Car(path, 100f, 0f, 20f);

        var staying = Driver(profile).Update(car, 0.1f, [new(112f, 3.5f, 8f, 1f)]);
        var crossing = Driver(profile).Update(car, 0.1f, [new(112f, 3.5f, 8f, 1f, -3f)]);

        Assert.True(crossing.TargetSpeed < staying.TargetSpeed - 2f);
    }

    [Fact]
    public void RejectsInvalidInput()
    {
        var path = Circuit();
        Assert.Throws<ArgumentOutOfRangeException>(() => new CourseDriveProfile(path, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CourseDriveProfile(path, Limits with { MaxSpeed = float.NaN }));
        Assert.Throws<ArgumentException>(() => new CourseDriveProfile(path, Limits, [float.NaN]));
        var profile = new CourseDriveProfile(path, Limits);
        Assert.Throws<ArgumentOutOfRangeException>(() => new CourseDriver(profile, default));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CourseDriver(profile, new CourseDriverSettings(2.7f, 0.5f) { GripScale = 0f }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Driver(profile).Update(Car(path, 0f, 0f, 1f), 0f));
        Assert.Throws<ArgumentException>(() => Driver(profile).Update(Car(path, 0f, float.NaN, 1f), 0.1f));
    }

    [Fact]
    public void UpdatesDoNotAllocate()
    {
        var path = Circuit();
        var driver = Driver(new CourseDriveProfile(path, Limits));
        CourseOpponent[] others = [new(40f, 0f, 5f, 1f), new(22f, 2f, 20f, 1f)];
        Run();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Run()
        {
            for (var d = 0f; d < 100f; d += 1f)
                driver.Update(Car(path, d, 0.5f, 20f), 1f / 60f, others);
        }
    }
}
