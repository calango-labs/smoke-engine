using System.Numerics;
using Smoke.Navigation;
using Smoke.Physics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class CourseDriverVehicleTests(ITestOutputHelper output)
{
    private const float Dt = 1f / 60f;

    // A long straight, a banked sweeper, a hilly back straight and a hairpin.
    private static CoursePath Track() => new(
    [
        new(new(0, 0, 80), 6, 6), new(new(0, 0, 20), 6, 6), new(new(0, 0, -60), 6, 6),
        new(new(12, 0, -92), 6, 6, 0.15f), new(new(45, 0, -105), 6, 6, 0.15f), new(new(78, 0, -92), 6, 6, 0.15f),
        new(new(90, 0, -60), 6, 6), new(new(90, 2.5f, -10), 6, 6), new(new(90, 0, 40), 6, 6),
        new(new(90, 0, 80), 6, 6), new(new(84, 0, 98), 6, 6), new(new(70, 0, 103), 6, 6),
        new(new(58, 0, 95), 6, 6), new(new(55, 0, 80), 6, 6), new(new(45, 0, 70), 6, 6),
        new(new(32, 0, 80), 6, 6), new(new(26, 0, 100), 6, 6), new(new(12, 0, 106), 6, 6),
        new(new(2, 0, 98), 6, 6),
    ], closed: true);

    private static CourseDriveProfile Profile(CoursePath path) =>
        new(path, new CourseDriveLimits(22f, 6f, 6f, 3.5f, 1f));

    private sealed class Race : IDisposable
    {
        private readonly PhysicsWorld _world = new(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        public readonly List<Car> Cars = [];
        public readonly CoursePath Path = Track();
        public readonly CourseDriveProfile Profile;

        // Things on the road that only the drivers know about, such as oil or debris.
        public readonly List<CourseOpponent> Hazards = [];
        private readonly HashSet<(Car, Car)> _touching = [];
        public int Contacts;
        public float ContactSpeed;
        public float Clearance = float.PositiveInfinity;
        public float Edge = float.PositiveInfinity;
        public string EdgeAt = "";

        public Race()
        {
            Profile = CourseDriverVehicleTests.Profile(Path);
            const float Runoff = 4f;
            var rows = (int)MathF.Ceiling(Path.Length / 2f);
            var vertices = new Vector3[rows * 2];
            var indices = new uint[rows * 6];
            for (var i = 0; i < rows; i++)
            {
                var s = Path.Sample(Path.Length * i / rows);
                vertices[2 * i] = s.Position - s.Right * (s.LeftHalfWidth + Runoff);
                vertices[2 * i + 1] = s.Position + s.Right * (s.RightHalfWidth + Runoff);
                uint a = (uint)(2 * i), b = a + 1, c = (uint)(2 * ((i + 1) % rows)), d = c + 1;
                new[] { a, b, c, b, d, c }.CopyTo(indices, i * 6);
            }

            _world.AddStaticMesh(vertices, indices, Vector3.Zero, Quaternion.Identity);
        }

        public Car Add(float distance, float lateral, bool wheelDynamics = true, float topSpeed = float.PositiveInfinity,
            float yaw = 0f, float gripScale = 1f)
        {
            var car = new Car(_world, Path, Profile, distance, lateral, wheelDynamics, topSpeed, yaw, gripScale);
            Cars.Add(car);
            return car;
        }

        public void Step()
        {
            Span<CourseOpponent> others = stackalloc CourseOpponent[Cars.Count + Hazards.Count];
            foreach (var car in Cars)
            {
                var count = 0;
                foreach (var other in Cars)
                {
                    if (other == car)
                        continue;
                    var course = Path.Sample(other.Progress.Distance);
                    var velocity = other.Vehicle.State.LinearVelocity;
                    others[count++] = new(other.Progress.Distance, other.Progress.Projection.LateralOffset,
                        Vector3.Dot(velocity, course.Forward), other.HalfWidth, Vector3.Dot(velocity, course.Right));
                }

                foreach (var hazard in Hazards)
                    others[count++] = hazard;

                car.Drive(others[..count]);
            }

            _world.Step(Dt);
            foreach (var car in Cars)
                car.Track();
            Measure();
        }

        private void Measure()
        {
            for (var i = 0; i < Cars.Count; i++)
            {
                var car = Cars[i];
                var course = Path.Sample(car.Progress.Distance);
                var lateral = car.Progress.Projection.LateralOffset;
                var edge = MathF.Min(course.RightHalfWidth - lateral, lateral + course.LeftHalfWidth) - car.HalfWidth;
                if (edge < Edge)
                {
                    Edge = edge;
                    EdgeAt = $"car {i} at {car.Progress.Distance:F0} m";
                }

                for (var j = i + 1; j < Cars.Count; j++)
                {
                    var other = Cars[j];
                    if (Vector3.DistanceSquared(car.Vehicle.State.Position, other.Vehicle.State.Position) > 100f)
                        continue;
                    var clearance = CourseDriverVehicleTests.Clearance(car, other);
                    Clearance = MathF.Min(Clearance, clearance);
                    if (clearance > 0f)
                        _touching.Remove((car, other));
                    else if (_touching.Add((car, other)))
                    {
                        Contacts++;
                        ContactSpeed = MathF.Max(ContactSpeed,
                            (car.Vehicle.State.LinearVelocity - other.Vehicle.State.LinearVelocity).Length());
                    }
                }
            }
        }

        public void Dispose()
        {
            foreach (var car in Cars)
                car.Vehicle.Dispose();
            _world.Dispose();
        }
    }

    private sealed class Car
    {
        public readonly VehicleController Vehicle;
        private readonly CourseDriver _driver;
        public CourseProgress Progress;
        public float HalfWidth => Vehicle.Settings.ChassisSize.X * 0.5f;
        public float Length => Vehicle.Settings.ChassisSize.Z;
        private VehicleInput _input;

        public Car(PhysicsWorld world, CoursePath path, CourseDriveProfile profile, float distance, float lateral,
            bool wheelDynamics, float topSpeed, float yaw, float gripScale)
        {
            var s = path.Sample(distance);
            Vehicle = new VehicleController(world, s.Position + s.Right * lateral + s.Up,
                s.Orientation * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
            if (wheelDynamics)
                Vehicle.EnableWheelDynamics(VehicleDynamicsSettings.Default);
            var v = Vehicle.Settings;
            _driver = new CourseDriver(profile, new CourseDriverSettings(v.WheelbaseHalfLength * 2f, v.MaxSteerAngleRadians)
            {
                SteerFadeSpeed = v.MaxForwardSpeedMetersPerSecond * 1.6f,
                MinSteerFactor = 0.38f,
                TopSpeed = topSpeed,
                GripScale = gripScale,
                Length = v.ChassisSize.Z,
            });
            Vehicle.RefreshState();
            Progress = CourseProgress.Start(path, Vehicle.State.Position);
        }

        public void Drive(ReadOnlySpan<CourseOpponent> others)
        {
            var state = Vehicle.State;
            var command = _driver.Update(new(state.Position, state.Orientation, state.ForwardSpeedMetersPerSecond,
                Progress.Distance, Progress.Projection.LateralOffset), Dt, others);
            _input = new VehicleInput(command.Throttle, command.Steer, command.Brake);
            Vehicle.ApplyForces(_input, Dt);
        }

        public void Track()
        {
            var state = Vehicle.RefreshState();
            Assert.True(Progress.Update(state.Position), $"lost at {Progress.Distance}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompletesConsistentLapsInsideTheWidths(bool wheelDynamics)
    {
        using var race = new Race();
        var car = race.Add(20f, 0f, wheelDynamics);
        var laps = new List<float>();
        var time = 0f;
        var lapStart = 0f;
        var circuits = car.Progress.CompletedCircuits;
        var margin = float.PositiveInfinity;
        var topSpeed = 0f;
        var minimumSpeed = float.PositiveInfinity;
        while (laps.Count < 4 && time < 240f)
        {
            race.Step();
            time += Dt;
            var s = race.Path.Sample(car.Progress.Distance);
            var lateral = car.Progress.Projection.LateralOffset;
            margin = MathF.Min(margin, MathF.Min(s.RightHalfWidth - lateral, lateral + s.LeftHalfWidth) - car.HalfWidth);
            var speed = car.Vehicle.State.ForwardSpeedMetersPerSecond;
            topSpeed = MathF.Max(topSpeed, speed);
            if (time > 10f)
                minimumSpeed = MathF.Min(minimumSpeed, speed);
            if (car.Progress.CompletedCircuits > circuits)
            {
                circuits = car.Progress.CompletedCircuits;
                laps.Add(time - lapStart);
                lapStart = time;
            }
        }

        output.WriteLine($"length {race.Path.Length:F1} m, laps {string.Join(", ", laps.Select(t => t.ToString("F2")))}, " +
            $"edge margin {margin:F2} m, speed {minimumSpeed:F1}..{topSpeed:F1} m/s");
        Assert.Equal(4, laps.Count);
        Assert.True(margin > 0f, $"left the course by {-margin} m");
        // The first entry is the partial lap from the standing start.
        Assert.True(laps.Skip(1).Max() - laps.Skip(1).Min() < 0.5f);
    }

    [Theory]
    [InlineData(40f, 0f, 9f)]     // main straight
    [InlineData(150f, -3f, 0f)]   // parked on the back straight
    [InlineData(250f, 3f, 0f)]
    [InlineData(100f, 3f, 13f)]   // through the sweeper and over the crest
    [InlineData(420f, 0f, 6f)]    // across the start line
    [InlineData(500f, 0f, 6f)]
    public void AFasterCarOvertakesWithoutContact(float start, float lateral, float speed)
    {
        using var race = new Race();
        var slow = race.Add(start, lateral, topSpeed: speed);
        var fast = race.Add(start - 30f, 0f);
        var closest = float.PositiveInfinity;
        var time = 0f;
        while (fast.Progress.TotalDistance - slow.Progress.TotalDistance < 15d && time < 60f)
        {
            race.Step();
            time += Dt;
            closest = MathF.Min(closest, Clearance(fast, slow));
        }

        output.WriteLine($"overtook in {time:F1} s, clearance {closest:F2} m");
        Assert.True(time < 60f);
        Assert.True(closest > 0f, "the cars touched");
    }

    [Theory]
    [InlineData(5f, 1.57f)]   // across the course
    [InlineData(-5f, -2.6f)]  // at the left edge, nearly backwards
    public void RecoversTheLineFromABadPose(float lateral, float yaw)
    {
        using var race = new Race();
        var car = race.Add(20f, lateral, yaw: yaw);
        for (var i = 0; i < 600; i++)
            race.Step();

        var error = car.Progress.Projection.LateralOffset - race.Profile.GetOffset(car.Progress.Distance);
        output.WriteLine($"after 10 s: at {car.Progress.Distance:F0} m, {error:F2} m off the line");
        Assert.True(car.Progress.TotalDistance > 60d);
        Assert.InRange(error, -1f, 1f);
    }

    [Fact]
    public void FollowsWithoutCollisionWhenTheTrackIsBlocked()
    {
        using var race = new Race();
        var wall = new[] { race.Add(70f, -4f, topSpeed: 0f), race.Add(70f, 0f, topSpeed: 0f), race.Add(70f, 4f, topSpeed: 0f) };
        var car = race.Add(20f, 0f);
        var closest = float.PositiveInfinity;
        for (var i = 0; i < 900; i++)
        {
            race.Step();
            foreach (var other in wall)
                closest = MathF.Min(closest, Clearance(car, other));
        }

        var gap = wall[1].Progress.TotalDistance - car.Progress.TotalDistance;
        output.WriteLine($"stopped {gap:F2} m behind (centres), clearance {closest:F2} m");
        Assert.True(closest > 0f, "the cars touched");
        Assert.InRange(gap, 4.74, 12.0);
        Assert.True(MathF.Abs(car.Vehicle.State.ForwardSpeedMetersPerSecond) < 0.3f);
    }

    // A fast car starting 30 m behind a slower or parked one, round the whole lap.
    [Theory]
    [InlineData(40f)]
    [InlineData(100f)]
    [InlineData(150f)]
    [InlineData(250f)]
    [InlineData(330f)]
    [InlineData(420f)]
    [InlineData(500f)]
    public void TrafficSweepStaysCleanAndOnTheCourse(float start)
    {
        var failures = new List<string>();
        var unpassed = 0;
        var scenarios = 0;
        foreach (var speed in new[] { 0f, 6f, 9f, 13f, 17f })
        foreach (var lateral in new[] { -3f, 0f, 3f })
        {
            // Parked on the main straight the slow car would sit where the fast one spawns its run-up.
            if (speed == 0f && start == 40f)
                continue;
            scenarios++;
            using var race = new Race();
            var slow = race.Add(start, lateral, topSpeed: speed);
            var fast = race.Add(start - 30f, 0f);
            var time = 0f;
            while (fast.Progress.TotalDistance - slow.Progress.TotalDistance < 15d && time < 60f)
            {
                race.Step();
                time += Dt;
            }

            if (time >= 60f)
                unpassed++;
            if (race.Contacts > 0 || race.Edge < 0f)
                failures.Add($"speed {speed} lat {lateral}: contacts {race.Contacts} at {race.ContactSpeed:F1} m/s, " +
                    $"edge {race.Edge:F2} ({race.EdgeAt})");
        }

        output.WriteLine($"SWEEP start {start}: {scenarios} scenarios, {failures.Count} failing, {unpassed} not passed; " +
            string.Join(" | ", failures));
        Assert.Empty(failures);
    }

    // Still, narrow things on the road such as oil or debris: one, or two staggered on either side of it.
    [Theory]
    [InlineData(-2.5f, false)]
    [InlineData(0f, false)]
    [InlineData(2.5f, false)]
    [InlineData(-2.5f, true)]
    [InlineData(0f, true)]
    [InlineData(2.5f, true)]
    public void AvoidsStillHazardsWithoutStopping(float lateral, bool staggered)
    {
        const float HazardHalfWidth = 0.4f;
        var failures = new List<string>();
        var slowest = 0f;
        for (var at = 60f; at < 580f; at += 20f)
        {
            using var free = new Race();
            using var race = new Race();
            race.Hazards.Add(new(at, lateral, 0f, HazardHalfWidth));
            if (staggered)
                race.Hazards.Add(new(at + 25f, lateral <= 0f ? 2f : -2f, 0f, HazardHalfWidth));
            var car = race.Add(at - 50f, 0f);
            var reference = free.Add(at - 50f, 0f);
            var goal = car.Progress.TotalDistance + 100d;
            var freeGoal = reference.Progress.TotalDistance + 100d;
            var hit = false;
            var time = 0f;
            while (car.Progress.TotalDistance < goal && time < 30f)
            {
                race.Step();
                time += Dt;
                foreach (var hazard in race.Hazards)
                {
                    var gap = hazard.Distance - car.Progress.Distance;
                    gap -= race.Path.Length * MathF.Floor(gap / race.Path.Length + 0.5f);
                    hit |= MathF.Abs(gap) < car.Length * 0.5f + HazardHalfWidth && MathF.Abs(
                        car.Progress.Projection.LateralOffset - hazard.LateralOffset) < car.HalfWidth + HazardHalfWidth;
                }
            }

            var freeTime = 0f;
            while (reference.Progress.TotalDistance < freeGoal && freeTime < 30f)
            {
                free.Step();
                freeTime += Dt;
            }

            slowest = MathF.Max(slowest, time / freeTime);
            if (hit || race.Edge < 0f || time > freeTime * 1.7f)
                failures.Add($"at {at}: hit {hit}, edge {race.Edge:F2}, {time:F1} s against {freeTime:F1} s");
        }

        output.WriteLine($"hazard {lateral} staggered {staggered}: worst time ratio {slowest:F2}");
        Assert.Empty(failures);
    }

    [Fact]
    public void SixCarsRaceThreeLapsCleanly()
    {
        using var race = new Race();
        // The quickest start at the back.
        (float Distance, float Lateral, float Grip, float TopSpeed)[] grid =
        [
            (48f, -2.5f, 0.70f, 17f), (44f, 2.5f, 0.76f, 18f), (36f, -2.5f, 0.82f, 19f),
            (32f, 2.5f, 0.88f, 20f), (24f, -2.5f, 0.94f, 21f), (20f, 2.5f, 1f, 22f),
        ];
        var cars = grid.Select(g => race.Add(g.Distance, g.Lateral, topSpeed: g.TopSpeed, gripScale: g.Grip)).ToArray();
        var goals = cars.Select(c => c.Progress.TotalDistance + 3d * race.Path.Length).ToArray();
        var time = 0f;
        while (time < 240f && cars.Where((c, i) => c.Progress.TotalDistance < goals[i]).Any())
        {
            race.Step();
            time += Dt;
        }

        output.WriteLine($"PACK {time:F1} s, contacts {race.Contacts} (fastest {race.ContactSpeed:F1} m/s), " +
            $"clearance {race.Clearance:F2} m, edge {race.Edge:F2} m ({race.EdgeAt}), " +
            $"laps {string.Join("/", cars.Select((c, i) => ((c.Progress.TotalDistance - goals[i]) / race.Path.Length + 3d).ToString("F2")))}");
        Assert.True(time < 240f, "not every car finished");
        Assert.Equal(0, race.Contacts);
        Assert.True(race.Edge >= 0f, $"off the course by {-race.Edge} m");
    }

    // Separating-axis distance between the two chassis footprints; negative when they overlap.
    private static float Clearance(Car a, Car b)
    {
        var best = float.NegativeInfinity;
        Span<Vector3> axes = [a.Vehicle.State.Right, a.Vehicle.State.Forward, b.Vehicle.State.Right, b.Vehicle.State.Forward];
        var between = b.Vehicle.State.Position - a.Vehicle.State.Position;
        foreach (var axis in axes)
            best = MathF.Max(best, MathF.Abs(Vector3.Dot(between, axis)) - Radius(a, axis) - Radius(b, axis));
        return best;

        static float Radius(Car car, Vector3 axis)
        {
            var size = car.Vehicle.Settings.ChassisSize;
            return 0.5f * (size.X * MathF.Abs(Vector3.Dot(car.Vehicle.State.Right, axis))
                + size.Z * MathF.Abs(Vector3.Dot(car.Vehicle.State.Forward, axis)));
        }
    }
}
