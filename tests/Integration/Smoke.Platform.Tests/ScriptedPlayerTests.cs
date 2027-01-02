using Smoke.Navigation;
using Smoke.Physics;
using Smoke.Platform;
using Smoke.Testing;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ScriptedPlayerTests(ITestOutputHelper output)
{
    private const float Dt = 1f / 60f;

    // The way home that a game drove blindly: it starts a little to the side, and a wreck stands at x -29.5.
    private static readonly Vector3[] WayHome = [new(72f, 0f, 1.2f), new(63f, 0f, 0f), new(54f, 0f, -2.1f), new(46f, 0f, 0f), new(36f, 0f, 1.7f), new(20f, 0f, 0f), new(-70f, 0f, 0f)];
    private static readonly Vector3 Home = new(-84f, 0f, 0f);

    /// <summary>A road with parked wrecks, and a truck driven with four keys.</summary>
    private sealed class Road : Game
    {
        public PhysicsWorld World { get; } = new(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        public VehicleController Truck { get; private set; } = null!;
        public Vector3 Start { get; init; } = new(80f, 0.9f, 1.1f);
        public float StartYaw { get; init; } = MathF.PI / 2f;
        public PhysicsBodyId? Crossing { get; set; }
        public float CrossingSpeed { get; set; }
        public float HardestHit { get; private set; }
        public Vector3 HitAt { get; private set; }
        public int Touches { get; private set; }

        private readonly HashSet<KeyCode> _keys = [];
        private float _crossingZ = 12f;
        private Vector3 _velocity;
        private readonly VehicleContact[] _contacts = new VehicleContact[24];

        protected override void Load()
        {
            World.AddStaticBox(new(400f, 1f, 200f), new(0f, -0.5f, 0f));
            // Walls on both sides leave an eight metre road.
            World.AddStaticBox(new(300f, 2f, 1f), new(0f, 1f, 4.9f));
            World.AddStaticBox(new(300f, 2f, 1f), new(0f, 1f, -4.9f));
            Car(38f, -1.9f, 0.15f);
            Car(55f, 1.9f, -0.35f);
            Car(70f, -2f, -0.2f);
            Car(-29.5f, 2.3f, 0.5f);
            Truck = new(World, Start, Quaternion.CreateFromAxisAngle(Vector3.UnitY, StartYaw),
                VehicleSettings.DefaultUtility with { MaxDriveForceNewtons = 9500f, MaxForwardSpeedMetersPerSecond = 17f, MaxReverseSpeedMetersPerSecond = 5f, MaxSteerAngleRadians = 0.55f });
            Truck.EnableContactTracking();
        }

        public void Car(float x, float z, float yaw) =>
            World.AddStaticBox(new(4.2f, 1.4f, 1.7f), new(x, 0.7f, z), Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));

        protected internal override bool HandleInput(in InputEvent input)
        {
            if (input.Kind != InputEventKind.Key)
                return false;
            if (input.IsDown)
                _keys.Add(input.Key);
            else
                _keys.Remove(input.Key);
            return true;
        }

        protected override void Update(float deltaTime)
        {
            var steer = (_keys.Contains(KeyCode.D) ? 1f : 0f) - (_keys.Contains(KeyCode.A) ? 1f : 0f);
            var drive = (_keys.Contains(KeyCode.W) ? 1f : 0f) - (_keys.Contains(KeyCode.S) ? 1f : 0f);
            var speed = Truck.State.ForwardSpeedMetersPerSecond;
            var brakes = drive * speed < 0f && MathF.Abs(speed) > 1f;
            Truck.ApplyForces(new VehicleInput(brakes ? 0f : drive, steer, brakes || drive == 0f ? 1f : 0f), deltaTime);
            if (Crossing is { } body)
            {
                _crossingZ -= CrossingSpeed * deltaTime;
                World.DriveKinematicBody(body, new(0f, 0.9f, _crossingZ), Quaternion.Identity, deltaTime);
            }
            World.Step(deltaTime);
            var state = Truck.RefreshState();
            Touches += Truck.DrainContacts(_contacts);
            // The brakes change the speed by less than 0.35 m/s in a step. A blow changes it by more.
            var change = (state.LinearVelocity - _velocity) with { Y = 0f };
            if (Seconds > 1f && change.Length() > HardestHit)
                (HardestHit, HitAt) = (change.Length(), state.Position);
            _velocity = state.LinearVelocity;
            Seconds += deltaTime;
        }

        public float Seconds { get; private set; }

        protected override void Unload()
        {
            Truck.Dispose();
            World.Dispose();
        }
    }

    private static DriveControls<Road> Keys(GameTestSession<Road> session) =>
        DriveControls<Road>.FromVehicle(session, static game => game.Truck) with
        {
            Physics = static game => game.World
        };

    private static void Hold<T>(GameTestSession<T> session, KeyCode key, bool down) where T : Game
    {
        if (session.Keyboard.IsDown(key) == down)
            return;
        if (down)
            session.KeyDown(key);
        else
            session.KeyUp(key);
    }

    private static ValueTask<GameTestSession<Road>> StartRoad(Func<Road>? create = null) =>
        GameTestSession<Road>.CreateAsync(create ?? (static () => new Road()), cancellationToken: TestContext.Current.CancellationToken);

    [Fact]
    public async Task BlindDriverHitsTheWreckThatTheScriptedPlayerAvoids()
    {
        await using (var blind = await StartRoad())
        {
            // The driver of the game: it aims at the next fixed point and looks at nothing else.
            var route = (Vector3[])[.. WayHome, Home];
            var next = 0;
            for (var step = 0; step < 90 * 60 && next < route.Length; step++)
            {
                var state = blind.Game.Truck.State;
                var offset = (route[next] - state.Position) with { Y = 0f };
                if (offset.Length() < 5f)
                {
                    next++;
                    continue;
                }
                var side = Vector3.Dot(Vector3.Normalize(offset), state.Right);
                Hold(blind, KeyCode.W, state.ForwardSpeedMetersPerSecond < 11f * (1f - 0.55f * MathF.Min(1f, MathF.Abs(side) * 2f)));
                Hold(blind, KeyCode.D, side > 0.06f);
                Hold(blind, KeyCode.A, side < -0.06f);
                blind.StepFrame(Dt, cancellationToken: TestContext.Current.CancellationToken);
            }
            output.WriteLine($"Blind: {blind.Game.Truck.State.Position}, hit {blind.Game.HardestHit:F2} at {blind.Game.HitAt}, next {next}");
            Assert.True(blind.Game.HardestHit > 1f && blind.Game.Touches > 0);
        }

        await using var session = await StartRoad();
        var clock = Stopwatch.StartNew();
        Assert.True(new ScriptedPlayer<Road>(session) { Drive = Keys(session) }.DriveTo(Home, WayHome));
        output.WriteLine($"Scripted: {session.TotalSimulatedSeconds:F1} s simulated in {clock.Elapsed.TotalSeconds:F1} s, hardest {session.Game.HardestHit:F2} at {session.Game.HitAt}");
        Assert.InRange(Vector3.Distance(session.Game.Truck.State.Position with { Y = 0f }, Home), 0f, 2f);
        Assert.InRange(session.Game.HardestHit, 0f, 0.6f);
        Assert.Equal(0, session.Game.Touches);
        Assert.False(session.Keyboard.IsDown(KeyCode.W) || session.Keyboard.IsDown(KeyCode.S));
    }

    [Fact]
    public async Task SameScriptPassesOrStopsAtAWreckPlacedAnywhereWithoutTouchingIt()
    {
        var places = from x in new[] { -10f, 5f }
                     from z in new[] { -2.2f, -1.4f, -0.6f, 0.2f, 1f, 1.8f }
                     from yaw in new[] { 0f, 0.5f, 1f, 1.5f }
                     select (X: x, Z: z, Yaw: yaw);
        var problems = new ConcurrentBag<string>();
        var closed = new ConcurrentBag<(float X, float Z, float Yaw)>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = TestContext.Current.CancellationToken };
        await Parallel.ForEachAsync(places, options, async (place, _) =>
        {
            await using var session = await StartRoad();
            session.Game.Car(place.X, place.Z, place.Yaw);
            try
            {
                Assert.True(new ScriptedPlayer<Road>(session) { Drive = Keys(session) }.DriveTo(Home, WayHome));
            }
            catch (SimulationExpectationException error) when (error.FailureKind == SimulationWaitFailureKind.NoPath)
            {
                closed.Add(place);
            }
            if (session.Game.Touches > 0 || session.Game.HardestHit > 0.6f)
                problems.Add($"{place}: {session.Game.Touches} touches, hardest {session.Game.HardestHit:F2} at {session.Game.HitAt}");
        });
        output.WriteLine($"Too narrow: {string.Join(", ", closed.Order())}");
        Assert.Empty(problems);
        // A wreck across the middle of the road leaves no side wide enough.
        Assert.All(closed, static place => Assert.True(place.Z == 0.2f && place.Yaw >= 1f, $"{place} is wide enough"));
    }

    [Fact]
    public async Task TruckFacingTheWrongWayTurnsAroundInTheRoad()
    {
        await using var session = await StartRoad(static () => new Road { Start = new(0f, 0.9f, 0f), StartYaw = -MathF.PI / 2f });
        Assert.True(new ScriptedPlayer<Road>(session) { Drive = Keys(session) }.DriveTo(new(-60f, 0f, 0f)));
        output.WriteLine($"{session.TotalSimulatedSeconds:F1} s, hardest {session.Game.HardestHit:F2} at {session.Game.HitAt}");
        Assert.InRange(session.Game.HardestHit, 0f, 0.6f);
        Assert.Equal(0, session.Game.Touches);
    }

    [Fact]
    public async Task TruckWaitsForOrPassesBehindWhatCrossesTheRoad()
    {
        var crossings = from speed in new[] { 1.5f, 2f, 2.5f, 3f, 3.5f, 4f } from truckAt in new[] { 20f, 24f, 28f, 32f } select (Speed: speed, TruckAt: truckAt);
        var problems = new ConcurrentBag<string>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = TestContext.Current.CancellationToken };
        await Parallel.ForEachAsync(crossings, options, async (crossing, _) =>
        {
            await using var session = await StartRoad();
            var game = session.Game;
            game.Crossing = game.World.AddKinematicBox(new(2f, 1.8f, 3f), new(0f, 0.9f, 12f), Quaternion.Identity);
            var player = new ScriptedPlayer<Road>(session) { Drive = Keys(session) };
            Assert.False(player.DriveTo(Home, WayHome, until: g => g.Truck.State.Position.X < crossing.TruckAt));
            game.CrossingSpeed = crossing.Speed;
            Assert.True(player.DriveTo(Home, [new(-70f, 0f, 0f)]));
            if (game.Touches > 0 || game.HardestHit > 0.6f)
                problems.Add($"{crossing}: {game.Touches} touches, hardest {game.HardestHit:F2} at {game.HitAt}");
        });
        Assert.Empty(problems);
    }

    [Fact]
    public async Task ClosedRoadFailsAtOnceAndNamesWhatBlocksIt()
    {
        await using var session = await StartRoad();
        session.Game.World.AddStaticBox(new(1f, 2f, 9f), new(10f, 1f, 0f));
        var error = Assert.Throws<SimulationExpectationException>(() =>
            new ScriptedPlayer<Road>(session) { Drive = Keys(session) }.DriveTo(Home, WayHome));
        output.WriteLine(error.Message);
        Assert.Equal(SimulationWaitFailureKind.NoPath, error.FailureKind);
        Assert.Contains("static box of 9.0 x 1.0 m at (10.0, 0.0) blocks the way", error.Message);
        Assert.Equal("scripted_drive_no_path", error.Issue.Code);
        Assert.True(session.TotalSimulatedSeconds < 20d);
    }

    [Fact]
    public async Task UnreportedWallMakesTheVehicleStuckInsteadOfWaitingForTheTimeout()
    {
        await using var session = await StartRoad();
        session.Game.World.AddStaticBox(new(1f, 2f, 9f), new(10f, 1f, 0f));
        var error = Assert.Throws<SimulationExpectationException>(() =>
            new ScriptedPlayer<Road>(session) { Drive = Keys(session) with { Physics = null, MaxReverseSpeed = 0f } }.DriveTo(Home, [new(0f, 0f, 0f)], maxSeconds: 300f));
        output.WriteLine(error.Message);
        Assert.NotEqual(SimulationWaitFailureKind.Timeout, error.FailureKind);
        Assert.True(session.TotalSimulatedSeconds < 40d);
    }

    /// <summary>A yard with a wall across it. The body turns with the mouse and walks forward with one key.</summary>
    private sealed class Yard : Game
    {
        public PhysicsWorld World { get; } = new(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        public NavMeshWorld Mesh { get; private set; } = null!;
        public NavMeshQuery Query { get; private set; } = null!;
        public CharacterController Body { get; private set; } = null!;
        public float Yaw { get; private set; }
        public Vector3 Forward => new(-MathF.Sin(Yaw), 0f, -MathF.Cos(Yaw));
        private bool _walks;

        protected override void Load()
        {
            (Vector3 Center, Vector3 Size, Quaternion Rotation)[] boxes =
            [
                (new(0f, -0.5f, 0f), new(40f, 1f, 40f), Quaternion.Identity),
                (new(-6f, 1f, 0f), new(28f, 2f, 0.6f), Quaternion.Identity),
                // Closed on every side, so nobody gets in.
                (new(-12f, 1f, -12f), new(5f, 2f, 0.4f), Quaternion.Identity),
                (new(-12f, 1f, -17f), new(5f, 2f, 0.4f), Quaternion.Identity),
                (new(-14.5f, 1f, -14.5f), new(0.4f, 2f, 5f), Quaternion.Identity),
                (new(-9.5f, 1f, -14.5f), new(0.4f, 2f, 5f), Quaternion.Identity),
                // Three steps and a platform.
                (new(14f, 0.15f, -8f), new(3f, 0.3f, 1f), Quaternion.Identity),
                (new(14f, 0.3f, -9f), new(3f, 0.6f, 1f), Quaternion.Identity),
                (new(14f, 0.45f, -11.5f), new(3f, 0.9f, 4f), Quaternion.Identity),
            ];
            var geometry = new NavMeshGeometryBuilder();
            foreach (var (center, size, rotation) in boxes)
            {
                World.AddStaticBox(size, center, rotation);
                geometry.AddBox(center, size, rotation);
            }
            Mesh = NavMeshWorld.BuildSolo(geometry, new NavMeshBuildSettings());
            Query = Mesh.CreateQuery();
            Body = new(World, new CharacterControllerSettings { Radius = 0.4f, MaxStepHeight = 0.35f }, new(-10f, 0.05f, 8f));
        }

        protected internal override bool HandleInput(in InputEvent input)
        {
            if (input.Kind == InputEventKind.MouseDelta)
                Yaw -= input.X * 0.01f;
            else if (input.Kind == InputEventKind.Key && input.Key == KeyCode.W)
                _walks = input.IsDown;
            return true;
        }

        protected override void Update(float deltaTime)
        {
            Body.Step(new(_walks ? new Vector2(Forward.X, Forward.Z) * 3f : Vector2.Zero), deltaTime);
            World.Step(deltaTime);
        }

        protected override void Unload()
        {
            Body.Dispose();
            World.Dispose();
        }
    }

    private static ScriptedPlayer<Yard> Walker(GameTestSession<Yard> session) => new(session)
    {
        Walk = new()
        {
            Pose = static game => new(game.Body.State.Position, game.Forward),
            Apply = KeyboardControls.WalkWithMouse(static (Yard game) => game.Forward, 0.01f),
            Navigation = static game => game.Query,
            Physics = static game => game.World,
        }
    };

    [Fact]
    public async Task VehicleControlsComeFromItsSettings()
    {
        await using var session = await StartRoad();
        session.AdvanceBy(1, cancellationToken: TestContext.Current.CancellationToken);
        var controls = DriveControls<Road>.FromVehicle(session, static game => game.Truck);
        Assert.Equal((4.74f, 1.96f), (controls.Length, controls.Width));
        Assert.InRange(controls.MinTurningRadius, 5f, 6f);
        Assert.InRange(controls.Pose(session.Game).Position.Y, -0.02f, 0.02f);
    }

    [Theory]
    [InlineData(0f, -1f, "W")]
    [InlineData(1f, 0f, "D")]
    [InlineData(-1f, 0f, "A")]
    [InlineData(0f, 1f, "S")]
    [InlineData(0.7f, -0.7f, "W,D")]
    [InlineData(-0.7f, 0.7f, "A,S")]
    [InlineData(0f, 0f, "")]
    public async Task KeysComeClosestToTheWay(float x, float z, string expected)
    {
        await using var session = await StartYard();
        session.KeyDown(KeyCode.Space);
        KeyboardControls.Walk(static (Yard _) => -Vector3.UnitZ)(session, new(new(x, 0f, z)));
        Assert.Equal(expected, string.Join(',', new[] { KeyCode.W, KeyCode.A, KeyCode.S, KeyCode.D }.Where(session.Keyboard.IsDown)));
        Assert.True(session.Keyboard.IsDown(KeyCode.Space));
    }

    private static ValueTask<GameTestSession<Yard>> StartYard() =>
        GameTestSession<Yard>.CreateAsync(static () => new Yard(), cancellationToken: TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WalkerCrossesTheGapAlsoAroundACrateTheMeshDoesNotKnow(bool withCrate)
    {
        await using var session = await StartYard();
        if (withCrate)
        {
            session.Game.World.AddStaticBox(new(3f, 1.5f, 1.5f), new(9.5f, 0.75f, 1f));
            session.Game.World.AddStaticBox(new(1.5f, 1.5f, 3f), new(5f, 0.75f, 4f));
        }
        var target = new Vector3(-10f, 0f, -8f);
        Assert.True(Walker(session).WalkTo(target));
        output.WriteLine($"{session.TotalSimulatedSeconds:F1} s");
        Assert.InRange(Vector3.Distance(session.Game.Body.State.Position, target), 0f, 0.55f);
        Assert.False(session.Keyboard.IsDown(KeyCode.W));
    }

    [Fact]
    public async Task WalkerClimbsStepsThatTheMeshKnows()
    {
        await using var session = await StartYard();
        Assert.True(Walker(session).WalkTo(new(14f, 0.9f, -12f)));
        Assert.InRange(session.Game.Body.State.Position.Y, 0.8f, 1f);
    }

    [Fact]
    public async Task ImpossibleWalksFailFastWithTheReason()
    {
        await using var session = await StartYard();
        var closed = Assert.Throws<SimulationExpectationException>(() => Walker(session).WalkTo(new(-12f, 0f, -14.5f)));
        output.WriteLine(closed.Message);
        Assert.Equal(SimulationWaitFailureKind.NoPath, closed.FailureKind);
        Assert.Contains("the navigation mesh ends at", closed.Message);

        // A new wall closes the only gap. The mesh still shows a way through it.
        session.Game.World.AddStaticBox(new(12f, 2f, 0.6f), new(14f, 1f, 0f));
        var blocked = Assert.Throws<SimulationExpectationException>(() => Walker(session).WalkTo(new(-10f, 0f, -8f)));
        output.WriteLine(blocked.Message);
        Assert.Equal(SimulationWaitFailureKind.NoPath, blocked.FailureKind);
        Assert.Contains("static box of 12.0 x 0.6 m at (14.0, 0.0)", blocked.Message);
        Assert.True(session.TotalSimulatedSeconds < 15d);
        Assert.Equal(SimulationReportStatus.Failed, session.Status);
    }

    [Fact]
    public async Task PlayerThatCannotMoveIsStuckWithinSeconds()
    {
        await using var session = await StartYard();
        var deaf = new ScriptedPlayer<Yard>(session) { Walk = Walker(session).Walk! with { Apply = static (_, _) => { } } };
        var error = Assert.Throws<SimulationExpectationException>(() => deaf.WalkTo(new(-10f, 0f, -8f)));
        output.WriteLine(error.Message);
        Assert.Equal(SimulationWaitFailureKind.NoProgress, error.FailureKind);
        Assert.True(session.TotalSimulatedSeconds < 6d);
    }

    private static ReplayScenario<Road> SeededRoad() => new("drive-home",
        static setup => new Road { Start = new(80f, 0.9f, (float)new Random(setup.Seed).NextDouble() * 2f - 1f) },
        static session => new Dictionary<string, ReplayValue>
        {
            ["x"] = new(Number: session.Game.Truck.State.Position.X),
            ["z"] = new(Number: session.Game.Truck.State.Position.Z),
        },
        Apply: static (game, _, argument) =>
        {
            // Two wrecks side by side close the road.
            game.Car(int.Parse(argument, System.Globalization.CultureInfo.InvariantCulture), 2.2f, MathF.PI / 2f);
            game.Car(int.Parse(argument, System.Globalization.CultureInfo.InvariantCulture), -2.2f, MathF.PI / 2f);
        });

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task FailedSeedReplaysFromItsRecording(int maxParallelism)
    {
        var ct = TestContext.Current.CancellationToken;
        // Recordings refuse symbolic links, and the temporary folder of macOS is behind one.
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"seeds-{Guid.NewGuid():N}")).FullName;
        try
        {
            var scenario = SeededRoad();
            var arrived = new System.Collections.Concurrent.ConcurrentDictionary<int, float>();
            var error = await Assert.ThrowsAsync<SimulationSeedsException>(() => SimulationSeeds.RunAsync(scenario, [1, 2, 3], recording =>
            {
                var seed = recording.Setup.Seed;
                if (seed == 2)
                    recording.Apply("close_road", "26");
                var player = new ScriptedPlayer<Road>(recording.Session) { Drive = Keys(recording.Session) };
                player.DriveTo(new(20f, 0f, 0f), WayHome.AsSpan(0, 5));
                arrived[seed] = recording.Session.Game.Truck.State.Position.Z;
            }, folder, maxParallelism: maxParallelism, cancellationToken: ct));
            output.WriteLine(error.Message);

            var failure = Assert.Single(error.Failures);
            Assert.Equal(2, failure.Seed);
            Assert.Equal([1, 3], arrived.Keys.Order());
            Assert.Equal([Path.Combine(folder, "seed-2")], Directory.GetDirectories(folder));
            Assert.Contains(failure.ReplayPath!, error.Message);
            Assert.Contains("blocks the way", failure.Error.Message);

            var trace = await SimulationReplay.LoadAsync(failure.ReplayPath!, ct);
            Assert.Equal(2, trace.Setup.Seed);
            Assert.True(trace.EventCount > 400);
            var result = await SimulationReplayRunner.RunAsync(trace, scenario, ct);
            Assert.True(result.Matched, result.Difference?.ToString());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
