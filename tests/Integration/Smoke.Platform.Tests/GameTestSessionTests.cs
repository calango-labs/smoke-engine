using Smoke.Platform.Tests.VisualTesting;
using Smoke.Hosting;
using Smoke.Platform;
using Smoke.Testing;
using System.Numerics;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GameTestSessionTests
{
    private sealed class EdgeTrackingGame : Game
    {
        public KeyboardState? ObservedKeyboard { get; set; }
        public GamepadState? ObservedGamepad { get; set; }
        public int SpacePressSteps { get; private set; }
        public int SpaceHeldSteps { get; private set; }
        public int GamepadAPressSteps { get; private set; }
        public int FixedSteps { get; private set; }
        public int Restarts { get; private set; }

        protected override void Update(float deltaTime)
        {
            FixedSteps++;
            if (ObservedKeyboard is { } keyboard)
            {
                if (keyboard.WasPressed(KeyCode.Space))
                    SpacePressSteps++;
                if (keyboard.IsDown(KeyCode.Space))
                    SpaceHeldSteps++;
            }

            if (ObservedGamepad is { } gamepad && gamepad.WasPressed(GamepadButton.A))
                GamepadAPressSteps++;
        }

        protected override void Restart() => Restarts++;
    }

    private sealed class AsyncLifecycleGame : Game
    {
        public List<string> Log { get; } = [];
        public Func<CancellationToken, ValueTask>? OnLoadAsync { get; init; }

        protected override async ValueTask LoadAsync(CancellationToken cancellationToken)
        {
            Log.Add("LoadAsync");
            if (OnLoadAsync is not null)
                await OnLoadAsync(cancellationToken);
            else
                Load();
        }

        protected override void Update(float deltaTime) => Log.Add("Update");

        protected override ValueTask UnloadAsync(CancellationToken cancellationToken)
        {
            Log.Add("UnloadAsync");
            return base.UnloadAsync(cancellationToken);
        }

        protected override void Unload() => Log.Add("Unload");
    }

    private sealed class InputLogGame : Game
    {
        public List<InputEvent> Log { get; } = [];

        protected override void Update(float deltaTime) { }

        protected internal override bool HandleInput(in InputEvent input)
        {
            Log.Add(input);
            return true;
        }
    }

    [Fact]
    public async Task MouseActsWhereThePointerIs()
    {
        await using var session = await GameTestSession<InputLogGame>.CreateAsync(static () => new InputLogGame(), cancellationToken: TestContext.Current.CancellationToken);
        session.MoveMouse(120f, 40f);
        session.ClickMouse(MouseButton.Right);
        session.MoveMouseBy(-5f, 2f);
        session.ScrollMouse(-1f);
        Assert.Equal(
        [
            new(InputEventKind.MousePosition, X: 120f, Y: 40f),
            new(InputEventKind.MouseButton, 1, 120f, 40f, IsDown: true),
            new(InputEventKind.MouseButton, 1, 120f, 40f),
            new(InputEventKind.MouseDelta, X: -5f, Y: 2f),
            new(InputEventKind.MouseWheel, Y: -1f)
        ], session.Game.Log);
        Assert.Throws<ArgumentOutOfRangeException>(() => session.MoveMouse(float.NaN, 0f));
    }

    [Fact]
    public async Task HoldKeysChangesOnlyWhatDiffers()
    {
        await using var session = await GameTestSession<InputLogGame>.CreateAsync(static () => new InputLogGame(), cancellationToken: TestContext.Current.CancellationToken);
        session.KeyDown(KeyCode.Space);
        session.HoldKeys(KeyCode.W, KeyCode.A);
        session.HoldKeys(KeyCode.W, KeyCode.D);
        Assert.Equal([(KeyCode.Space, true), (KeyCode.W, true), (KeyCode.A, true), (KeyCode.A, false), (KeyCode.D, true)], Keys());

        // Losing focus releases every key, so the next call presses them again.
        session.SetWindowFocus(false);
        session.SetWindowFocus(true);
        session.Game.Log.Clear();
        session.HoldKeys(KeyCode.W);
        session.HoldKeys();
        Assert.Equal([(KeyCode.W, true), (KeyCode.W, false)], Keys());

        IEnumerable<(KeyCode, bool)> Keys() => session.Game.Log.Where(static e => e.Kind == InputEventKind.Key).Select(static e => (e.Key, e.IsDown));
    }

    [Fact]
    public async Task BeaconFlightScenarioIsRepeatableAcrossRestartAndIndependentSessions()
    {
        var ct = TestContext.Current.CancellationToken;
        var runDirectory = CreateTempRunDirectory();
        try
        {
            Vector3 firstRunPosition;
            Vector3 afterRestartRunPosition;

            await using (var session = await GameTestSession<VisualBeaconFlightScene>.CreateAsync(
                () => new VisualBeaconFlightScene(),
                options =>
                {
                    options.Window.Title = "Beacon Flight Fixture";
                    options.Window.Width = 1280;
                    options.Window.Height = 720;
                },
                ct))
            {
                Assert.True(session.IsSceneSealed);
                Assert.Equal("Beacon Flight Fixture", session.Window.Title);
                Assert.Throws<InvalidOperationException>(() => session.Game.World.Add(Primitives.Cube()));

                GameTestObservation<VisualBeaconFlightScene>? observedAtCheckpoint = null;
                session.SetMovement(new Vector3(0f, 0f, -1f));
                var advance = session.AdvanceBy(1.0, onCompleted: obs => observedAtCheckpoint = obs, cancellationToken: ct);

                Assert.Equal(60, advance.FramesExecuted);
                Assert.Equal(60, advance.FixedStepsExecuted);
                Assert.Equal(60UL, session.FrameIndex);
                Assert.Equal(60UL, session.SimulationStep);
                Assert.Equal(0.0, advance.DiscardedSeconds);
                Assert.NotNull(observedAtCheckpoint);
                Assert.Equal(60UL, observedAtCheckpoint.Value.SimulationStep);

                firstRunPosition = session.Expect(
                    "ship-reaches-approach-z",
                    g => g.ShipPosition,
                    pos =>
                    {
                        Assert.InRange(pos.Z, -8.15f, -7.85f);
                        Assert.Equal(0f, pos.X, 5);
                        Assert.Equal(2f, pos.Y, 5);
                    },
                    entityId: "ship");

                var reportPath = await session.ExportReportAsync(runDirectory, "beacon-flight", "approach", ct);
                Assert.Equal(
                    Path.Combine(Path.GetFullPath(runDirectory), "beacon-flight", "approach", "simulation", "simulation.json"),
                    reportPath);
                Assert.True(File.Exists(reportPath));

                using var json = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath, ct));
                var root = json.RootElement;
                Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("simulation", root.GetProperty("kind").GetString());
                Assert.Equal("beacon-flight", root.GetProperty("scenario").GetString());
                Assert.Equal("approach", root.GetProperty("checkpoint").GetString());
                Assert.Equal(60UL, root.GetProperty("frameIndex").GetUInt64());
                Assert.Equal(60UL, root.GetProperty("simulationStep").GetUInt64());
                Assert.Equal("passed", root.GetProperty("status").GetString());
                Assert.Empty(root.GetProperty("issues").EnumerateArray());
                Assert.Equal(JsonValueKind.Null, root.GetProperty("firstDivergence").ValueKind);

                // Restart clears movement override and resets ship position with zero residual movement.
                session.Restart();
                Assert.Equal(new Vector3(0f, 2f, 0f), session.Read(g => g.ShipPosition));
                session.StepFrame(1.0 / 60.0, cancellationToken: ct);
                Assert.Equal(new Vector3(0f, 2f, 0f), session.Read(g => g.ShipPosition));
                Assert.Equal(Vector3.Zero, session.Read(g => g.CurrentMovement));

                // Second run after restart in the same session matches the first run.
                session.SetMovement(new Vector3(0f, 0f, -1f));
                session.AdvanceBy(1.0, cancellationToken: ct);
                afterRestartRunPosition = session.Read(g => g.ShipPosition);
                Assert.True(Vector3.Distance(firstRunPosition, afterRestartRunPosition) <= 1e-5f);
            }

            // Second independent session produces the exact same observed position.
            await using var secondSession = await GameTestSession<VisualBeaconFlightScene>.CreateAsync(
                () => new VisualBeaconFlightScene(),
                cancellationToken: ct);
            secondSession.SetMovement(new Vector3(0f, 0f, -1f));
            secondSession.AdvanceBy(1.0, cancellationToken: ct);
            var secondSessionPosition = secondSession.Read(g => g.ShipPosition);

            Assert.True(Vector3.Distance(firstRunPosition, secondSessionPosition) <= 1e-6f);
            Assert.Equal(60UL, secondSession.FrameIndex);
            Assert.Equal(60UL, secondSession.SimulationStep);
        }
        finally
        {
            CleanupDirectory(runDirectory);
        }
    }

    [Fact]
    public async Task TimeAdvancementCoversZeroOneMultiStepIrregularFractionalPauseSaturationAndValidation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var session = await GameTestSession<VisualBeaconFlightScene>.CreateAsync(
            () => new VisualBeaconFlightScene(),
            cancellationToken: ct);

        // Zero-duration advance runs 0 frames; zero-delta StepFrame runs 1 frame and 0 fixed steps.
        var zeroAdvance = session.AdvanceBy(0.0, cancellationToken: ct);
        Assert.Equal(0, zeroAdvance.FramesExecuted);
        Assert.Equal(0UL, session.FrameIndex);

        var zeroStepFrames = session.StepFrames(0, 1.0 / 60.0, cancellationToken: ct);
        Assert.Equal(0, zeroStepFrames.FramesExecuted);
        Assert.Equal(0UL, session.FrameIndex);

        var zeroDeltaFrame = session.StepFrame(0.0, cancellationToken: ct);
        Assert.Equal(1, zeroDeltaFrame.FramesExecuted);
        Assert.Equal(0, zeroDeltaFrame.FixedStepsExecuted);
        Assert.Equal(1UL, session.FrameIndex);
        Assert.Equal(0UL, session.SimulationStep);

        // 0 fixed steps on a small fractional delta (5 ms < 16.67 ms).
        var subStep = session.StepFrame(0.005, cancellationToken: ct);
        Assert.Equal(0, subStep.FixedStepsExecuted);
        Assert.Equal(0.0, subStep.SimulatedSeconds);
        Assert.Equal(0.0, subStep.DiscardedSeconds);
        Assert.Equal(0.005, subStep.AccumulatedSeconds, 12);

        // Irregular deltas accumulate accurately without losing time.
        session.StepFrame(0.006, cancellationToken: ct);
        var completesFirstStep = session.StepFrame(0.006, cancellationToken: ct);
        Assert.Equal(1, completesFirstStep.FixedStepsExecuted);
        Assert.Equal(1UL, session.SimulationStep);

        // Multi-step single frame (3 fixed steps in 1 logical frame).
        var multiStep = session.StepFrame(3.0 / 60.0, cancellationToken: ct);
        Assert.Equal(1, multiStep.FramesExecuted);
        Assert.Equal(3, multiStep.FixedStepsExecuted);
        Assert.Equal(4UL, session.SimulationStep);

        // Pause flushes accumulated remainder and runs 0 fixed steps.
        var paused = session.StepFrame(0.05, pauseSimulation: true, cancellationToken: ct);
        Assert.True(paused.IsSimulationPaused);
        Assert.Equal(0, paused.FixedStepsExecuted);
        Assert.Equal(0.0, paused.SimulatedSeconds);
        Assert.True(paused.DiscardedSeconds >= 0.05);
        Assert.Equal(0.0, paused.AccumulatedSeconds);

        // Single large frame saturates the clock and distinguishes requested, simulated, and discarded time.
        var saturated = session.StepFrame(0.50, cancellationToken: ct);
        Assert.True(saturated.WasSaturated);
        Assert.Equal(5, saturated.FixedStepsExecuted);
        Assert.Equal(0.50, saturated.RequestedSeconds, 12);
        Assert.Equal(5.0 / 60.0, saturated.SimulatedSeconds, 12);
        Assert.Equal(0.50 - 5.0 / 60.0, saturated.DiscardedSeconds, 12);

        // AdvanceBy subdivides respecting clock ceiling (0 discarded) and processes fractional remainder.
        var subdivided = session.AdvanceBy(0.505, cancellationToken: ct);
        Assert.False(subdivided.WasSaturated);
        Assert.Equal(30, subdivided.FixedStepsExecuted);
        Assert.Equal(31, subdivided.FramesExecuted);
        Assert.Equal(0.505, subdivided.RequestedSeconds, 12);
        Assert.Equal(0.50, subdivided.SimulatedSeconds, 10);
        Assert.Equal(0.0, subdivided.DiscardedSeconds, 12);
        Assert.Equal(0.005, subdivided.AccumulatedSeconds, 10);

        // Conservation law across the entire session: TotalRequested == TotalSimulated + TotalDiscarded + Accumulated.
        Assert.Equal(
            session.TotalRequestedSeconds,
            session.TotalSimulatedSeconds + session.TotalDiscardedSeconds + session.Clock.AccumulatedSeconds,
            10);

        // Invalid timing arguments are rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() => session.StepFrame(double.NaN, cancellationToken: ct));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.StepFrame(double.PositiveInfinity, cancellationToken: ct));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.StepFrame(double.NegativeInfinity, cancellationToken: ct));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.StepFrame(-0.01, cancellationToken: ct));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.AdvanceBy(-0.1, cancellationToken: ct));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.AdvanceBy(1.0, frameDeltaSeconds: 0.0, cancellationToken: ct));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.AdvanceBy(1.0, frameDeltaSeconds: 1e-20, cancellationToken: ct));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.StepFrames(-1, 1.0 / 60.0, cancellationToken: ct));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.RunUntil("bad-delta", _ => true, frameDeltaSeconds: 0.0, maxFrames: 5, cancellationToken: ct));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.RunUntil("bad-limit", _ => true, frameDeltaSeconds: 1.0 / 60.0, maxFrames: 0, cancellationToken: ct));
    }

    [Fact]
    public async Task KeyboardGamepadProcessInputAndEdgeSemanticsMatchProductionContracts()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Diagonal keyboard movement is normalized by Game.Move, and releasing keys leaves zero residual movement.
        await using (var flight = await GameTestSession<VisualBeaconFlightScene>.CreateAsync(() => new VisualBeaconFlightScene(), cancellationToken: ct))
        {
            flight.KeyDown(KeyCode.W);
            flight.KeyDown(KeyCode.D);
            flight.StepFrame(1.0 / 60.0, cancellationToken: ct);

            var expectedDir = Vector3.Normalize(new Vector3(1f, 0f, -1f));
            var expectedPos = new Vector3(0f, 2f, 0f) + expectedDir * (8f * (1f / 60f));
            Assert.True(Vector3.Distance(expectedPos, flight.Read(g => g.ShipPosition)) < 1e-5f);

            // Release both keys -> zero residual movement.
            flight.KeyUp(KeyCode.W);
            flight.KeyUp(KeyCode.D);
            var afterHold = flight.Read(g => g.ShipPosition);
            flight.StepFrame(1.0 / 60.0, cancellationToken: ct);
            Assert.Equal(afterHold, flight.Read(g => g.ShipPosition));
            Assert.Equal(Vector3.Zero, flight.Read(g => g.CurrentMovement));

            // KeyCode.R triggers Restart once via ProcessInput; repeat R is ignored.
            flight.KeyDown(KeyCode.R);
            Assert.Equal(new Vector3(0f, 2f, 0f), flight.Read(g => g.ShipPosition));
            Assert.Equal(1, flight.Read(g => g.RestartCalls));
            flight.KeyDown(KeyCode.R, isRepeat: true);
            Assert.Equal(1, flight.Read(g => g.RestartCalls));
            flight.KeyUp(KeyCode.R);

            // Window commands (Resize, Focus loss, Escape) are distinguished from simulation commands.
            flight.ResizeWindow(1600, 900);
            Assert.Equal(1600, flight.Window.Width);
            Assert.Equal(900, flight.Window.Height);

            flight.KeyDown(KeyCode.W);
            flight.SetWindowFocus(false);
            Assert.False(flight.Keyboard.IsDown(KeyCode.W));

            var keepRunning = flight.PressKey(KeyCode.Escape);
            Assert.False(keepRunning);
            Assert.True(flight.IsCloseRequested);

            var history = flight.CommandHistory;
            Assert.Contains(history, c => c.Category == SimulationCommandCategory.Simulation && c.Name == "key_down" && c.Argument == "W");
            Assert.Contains(history, c => c.Category == SimulationCommandCategory.Window && c.Name == "resize_window");
            Assert.Contains(history, c => c.Category == SimulationCommandCategory.Window && c.Name == "window_focus_lost");
            Assert.Contains(history, c => c.Category == SimulationCommandCategory.Window && c.Name == "key_down" && c.Argument == "Escape");
        }

        // 2. Edges are preserved across 0-step frames and consumed once in multi-step frames.
        await using (var edgeSession = await GameTestSession<EdgeTrackingGame>.CreateAsync(() => new EdgeTrackingGame(), cancellationToken: ct))
        {
            edgeSession.Game.ObservedKeyboard = edgeSession.Keyboard;
            edgeSession.Game.ObservedGamepad = edgeSession.Gamepad;

            edgeSession.KeyDown(KeyCode.Space);
            edgeSession.GamepadConnect();
            edgeSession.GamepadButtonDown(GamepadButton.A);
            edgeSession.SetGamepadAxis(GamepadAxis.LeftX, 0.8f);

            // Two 0-step frames preserve WasPressed edges.
            var frame1 = edgeSession.StepFrame(0.005, cancellationToken: ct);
            var frame2 = edgeSession.StepFrame(0.005, cancellationToken: ct);
            Assert.Equal(0, frame1.FixedStepsExecuted);
            Assert.Equal(0, frame2.FixedStepsExecuted);
            Assert.True(edgeSession.Keyboard.WasPressed(KeyCode.Space));
            Assert.True(edgeSession.Gamepad.WasPressed(GamepadButton.A));
            Assert.True(edgeSession.Gamepad.LeftStick.X > 0.5f);

            // Multi-step frame (3 steps) consumes each press edge exactly once, while held Space stays down across all 3 steps.
            var multi = edgeSession.StepFrame(3.0 / 60.0, cancellationToken: ct);
            Assert.Equal(3, multi.FixedStepsExecuted);
            Assert.Equal(3, edgeSession.Game.FixedSteps);
            Assert.Equal(1, edgeSession.Game.SpacePressSteps);
            Assert.Equal(3, edgeSession.Game.SpaceHeldSteps);
            Assert.Equal(1, edgeSession.Game.GamepadAPressSteps);
            Assert.False(edgeSession.Keyboard.WasPressed(KeyCode.Space));
            Assert.True(edgeSession.Keyboard.IsDown(KeyCode.Space));
        }
    }

    [Fact]
    public async Task RecordedErrorsFailTheReportWhileWarningsKeepItPassing()
    {
        await using var session = await GameTestSession<VisualBeaconFlightScene>.CreateAsync(
            () => new VisualBeaconFlightScene(), cancellationToken: TestContext.Current.CancellationToken);
        session.RecordIssue(new SimulationIssue("warning", SimulationIssueSeverity.Warning, "Near limit"));
        Assert.Equal(SimulationReportStatus.Passed, session.Status);
        Assert.Null(session.FirstDivergence);

        var error = new SimulationIssue("limit", SimulationIssueSeverity.Error, "Exceeded limit");
        session.RecordIssue(error);
        var report = session.BuildReport("flight", "approach");
        Assert.Equal(SimulationReportStatus.Failed, report.Status);
        Assert.Same(error, report.FirstDivergence);
    }

    [Fact]
    public async Task LifecycleCancellationLoadFailureRepeatedDisposeAndEvidenceSafetyWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var runDirectory = CreateTempRunDirectory();
        try
        {
            // 1. Pre-cancelled token never calls LoadAsync or UnloadAsync.
            using var preCanceled = new CancellationTokenSource();
            preCanceled.Cancel();
            var preCanceledGame = new AsyncLifecycleGame();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await GameTestSession<AsyncLifecycleGame>.CreateAsync(() => preCanceledGame, cancellationToken: preCanceled.Token));
            Assert.Empty(preCanceledGame.Log);

            // 2. Cancellation during LoadAsync unloads once and exports status="error", phase="load".
            using var midLoadCts = new CancellationTokenSource();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var midLoadGame = new AsyncLifecycleGame
            {
                OnLoadAsync = async token =>
                {
                    started.SetResult();
                    await new TaskCompletionSource().Task.WaitAsync(token);
                }
            };

            var createTask = GameTestSession<AsyncLifecycleGame>.CreateAsync(
                () => midLoadGame,
                new GameTestSessionOptions
                {
                    Scenario = "load-cancel",
                    DefaultCheckpoint = "startup",
                    EvidenceRunDirectory = runDirectory
                },
                midLoadCts.Token).AsTask();

            await started.Task;
            midLoadCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => createTask);
            Assert.Equal(["LoadAsync", "UnloadAsync", "Unload"], midLoadGame.Log);

            var cancelReportPath = SimulationArtifactPath.Resolve(runDirectory, "load-cancel", "startup");
            Assert.True(File.Exists(cancelReportPath));
            using (var cancelJson = JsonDocument.Parse(await File.ReadAllTextAsync(cancelReportPath, ct)))
            {
                Assert.Equal("error", cancelJson.RootElement.GetProperty("status").GetString());
                Assert.Equal("load", cancelJson.RootElement.GetProperty("phase").GetString());
                Assert.Equal("game_load_canceled", cancelJson.RootElement.GetProperty("issues")[0].GetProperty("code").GetString());
            }

            // 3. LoadAsync exception is preserved even if evidence saving fails (file path collides with existing file).
            var blockedPath = Path.Combine(runDirectory, "not-a-directory");
            await File.WriteAllTextAsync(blockedPath, "occupied", ct);
            Exception? capturedExportError = null;
            var notifications = 0;
            var failingGame = new AsyncLifecycleGame
            {
                OnLoadAsync = _ => throw new InvalidOperationException("load boom")
            };

            var loadError = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await GameTestSession<AsyncLifecycleGame>.CreateAsync(
                    () => failingGame,
                    new GameTestSessionOptions
                    {
                        Scenario = "load-error",
                        DefaultCheckpoint = "startup",
                        EvidenceRunDirectory = blockedPath,
                        OnEvidenceExportError = ex =>
                        {
                            notifications++;
                            capturedExportError = ex;
                            throw new ApplicationException("diagnostic callback failed");
                        }
                    },
                    ct));

            Assert.Equal("load boom", loadError.Message);
            Assert.Equal(1, notifications);
            Assert.NotNull(capturedExportError);
            Assert.Equal(["LoadAsync", "UnloadAsync", "Unload"], failingGame.Log);

            // 4. Repeated DisposeAsync is idempotent and calls UnloadAsync once.
            var normalGame = new AsyncLifecycleGame();
            var session = await GameTestSession<AsyncLifecycleGame>.CreateAsync(() => normalGame, cancellationToken: ct);
            await session.DisposeAsync();
            await session.DisposeAsync();
            Assert.True(session.IsDisposed);
            Assert.Equal(["LoadAsync", "UnloadAsync", "Unload"], normalGame.Log);
            Assert.Throws<ObjectDisposedException>(() => session.StepFrame(1.0 / 60.0, cancellationToken: ct));
        }
        finally
        {
            CleanupDirectory(runDirectory);
        }
    }

    [Fact]
    public async Task WrongExpectationAndWaitTimeoutReportFirstDivergenceWithoutFailingSuite()
    {
        var ct = TestContext.Current.CancellationToken;
        var runDirectory = CreateTempRunDirectory();
        try
        {
            var parameters = new Dictionary<string, string> { ["route"] = "north" };
            await using (var waitSession = await GameTestSession<VisualBeaconFlightScene>.CreateAsync(
                () => new VisualBeaconFlightScene(),
                new GameTestSessionOptions
                {
                    RecordCommandHistory = true,
                    MaxCommandHistoryEntries = 3,
                    Seed = 42,
                    Parameters = parameters
                },
                ct))
            {
                parameters["route"] = "south";
                waitSession.SetMovement(new Vector3(0f, 0f, -1f));
                var timeout = Assert.Throws<SimulationExpectationException>(() =>
                    waitSession.RunUntil(
                        "ship-reaches-z-minus-12",
                        g => g.ShipPosition.Z,
                        z => z <= -12f,
                        frameDeltaSeconds: 1.0 / 60.0,
                        maxFrames: 10,
                        cancellationToken: ct));

                Assert.Contains("ship-reaches-z-minus-12", timeout.Message, StringComparison.Ordinal);
                Assert.Contains("maxFrames=10", timeout.Message, StringComparison.Ordinal);
                Assert.Contains("frameIndex=10", timeout.Message, StringComparison.Ordinal);
                Assert.Contains("simulationStep=10", timeout.Message, StringComparison.Ordinal);
                Assert.Equal(10UL, timeout.FrameIndex);
                Assert.Equal(10UL, timeout.SimulationStep);
                Assert.Equal(SimulationReportStatus.Failed, waitSession.Status);
                Assert.Equal("wait_condition_timeout", waitSession.FirstDivergence?.Code);

                var timeoutReportPath = await waitSession.ExportReportAsync(runDirectory, "beacon-flight", "timeout-check", ct);
                using var timeoutJson = JsonDocument.Parse(await File.ReadAllTextAsync(timeoutReportPath, ct));
                Assert.Equal("failed", timeoutJson.RootElement.GetProperty("status").GetString());
                Assert.Equal(42, timeoutJson.RootElement.GetProperty("seed").GetInt32());
                Assert.Equal("north", timeoutJson.RootElement.GetProperty("parameters").GetProperty("route").GetString());
                Assert.Equal("wait_condition_timeout", timeoutJson.RootElement.GetProperty("firstDivergence").GetProperty("code").GetString());
            }

            // 2. Wrong expectation caught as regression verifies xUnit message, firstDivergence, bounded history, and safe evidence failure.
            await using var session = await GameTestSession<VisualBeaconFlightScene>.CreateAsync(
                () => new VisualBeaconFlightScene(),
                new GameTestSessionOptions { RecordCommandHistory = true, MaxCommandHistoryEntries = 2 },
                ct);

            session.SetMovement(new Vector3(0f, 0f, -1f));
            session.KeyDown(KeyCode.Q);
            session.KeyUp(KeyCode.Q);
            session.AdvanceBy(1.0, cancellationToken: ct);

            var mismatch = Assert.ThrowsAny<Exception>(() =>
                session.Expect(
                    "wrong-beacon-z",
                    g => g.ShipPosition.Z,
                    z => Assert.InRange(z, -12.1f, -11.9f),
                    entityId: "ship"));

            Assert.Contains("InRange", mismatch.Message, StringComparison.Ordinal);
            Assert.Equal(SimulationReportStatus.Failed, session.Status);
            Assert.NotNull(session.FirstDivergence);
            Assert.Equal("expectation_failed", session.FirstDivergence.Code);
            Assert.Equal("ship", session.FirstDivergence.EntityId);
            Assert.Contains("wrong-beacon-z", session.FirstDivergence.Message, StringComparison.Ordinal);

            // Second failing expectation does not overwrite FirstDivergence.
            Assert.ThrowsAny<Exception>(() =>
                session.Expect("second-wrong-check", g => g.ShipPosition.Y, y => Assert.Equal(99f, y), entityId: "ship"));
            Assert.Contains("wrong-beacon-z", session.FirstDivergence.Message, StringComparison.Ordinal);
            Assert.Equal(2, session.Issues.Count);

            var reportPath = await session.ExportReportAsync(runDirectory, "beacon-flight", "wrong-expectation", ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath, ct));
            var root = json.RootElement;
            Assert.Equal("failed", root.GetProperty("status").GetString());
            Assert.Equal("expectation_failed", root.GetProperty("firstDivergence").GetProperty("code").GetString());
            Assert.Equal("ship", root.GetProperty("firstDivergence").GetProperty("entityId").GetString());
            Assert.Equal(2, root.GetProperty("history").GetProperty("recordedCount").GetInt32());
            Assert.Equal(1, root.GetProperty("history").GetProperty("droppedCount").GetInt32());
            Assert.Equal(2, root.GetProperty("commands").GetArrayLength());

            // TryExportReportAsync with unsafe segment returns error without throwing.
            var failedExport = await session.TryExportReportAsync(runDirectory, "../escape", "approach", ct);
            Assert.False(failedExport.Succeeded);
            Assert.IsType<ArgumentException>(failedExport.Error);
            Assert.Same(failedExport.Error, session.LastEvidenceExportError);
        }
        finally
        {
            CleanupDirectory(runDirectory);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("CON")]
    [InlineData("bad:name")]
    public void ArtifactPathValidationRejectsUnsafeSegments(string segment)
    {
        Assert.ThrowsAny<ArgumentException>(() => SimulationArtifactPath.ValidateSegment(segment, nameof(segment)));
    }

    private static string CreateTempRunDirectory()
    {
        // Evidence paths reject symlink ancestors, including the macOS temporary directory alias.
        var path = Path.Combine(AppContext.BaseDirectory, $"smoke-testing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
