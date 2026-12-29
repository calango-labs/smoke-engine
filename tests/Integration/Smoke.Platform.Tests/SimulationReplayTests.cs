using Smoke.Inspection;
using Smoke.Platform.Tests.NavMeshTraversal;
using Smoke.Testing;
using System.Numerics;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SimulationReplayTests : IDisposable
{
    // The macOS temporary directory can have a symlink ancestor, which replay evidence rejects.
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(AppContext.BaseDirectory, $"smoke-replay-{Guid.NewGuid():N}")).FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string FilePath(string name = "replay.json") => Path.Combine(_root, "edges", "end", "simulation", name);
    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Counter(ReplaySetup setup, int changeAt) : Game
    {
        public int Count = setup.Seed + int.Parse(setup.Parameters["offset"]);
        public int Steps;
        protected override void Update(float deltaTime)
        {
            Steps++;
            if (changeAt == -2 && Steps == 2)
                throw new InvalidOperationException("step failure");
            Count += Steps == changeAt ? 2 : 1;
        }
    }

    private static ReplaySetup Setup => new("edges", 13, new Dictionary<string, string> { ["offset"] = "2" }, "v1");

    private static ReplayScenario<Counter> Scenario(int changeAt = -1, double noise = 0) => new(
        "edges", setup => new(setup, changeAt),
        s => new Dictionary<string, ReplayValue>
        {
            ["count"] = new(Number: s.Game.Count),
            ["axis"] = new(Number: s.Gamepad.GetRawAxis(GamepadAxis.LeftX) + noise, Tolerance: 0.000001),
            ["edges"] = new($"{s.Keyboard.WasPressed(KeyCode.Space)}/{s.Keyboard.IsDown(KeyCode.Space)}/{s.Keyboard.WasReleased(KeyCode.Space)}/{s.Gamepad.WasPressed(GamepadButton.A)}/{s.Gamepad.WasReleased(GamepadButton.A)}")
        }, "v1", (game, _, value) => game.Count += int.Parse(value));

    [Fact]
    public async Task RoundTripPreservesFrameBoundariesAndFindsFirstChangedStep()
    {
        var setup = Setup;
        await using (var recording = await SimulationRecording<Counter>.StartAsync(Scenario(), setup,
            options: new() { FixedStepSeconds = 0.01, MaxCommandHistoryEntries = 1 }, cancellationToken: Token))
        {
            ((Dictionary<string, string>)setup.Parameters)["offset"] = "100";
            var s = recording.Session;
            Assert.Equal(15, s.Game.Count);
            s.GamepadConnect();
            s.GamepadButtonDown(GamepadButton.A);
            s.SetGamepadAxis(GamepadAxis.LeftX, 0.724581f);
            s.KeyDown(KeyCode.Space, ModifierKeys.Shift);
            s.SetMovement(Vector3.UnitX);
            Assert.Equal(0, s.StepFrame(0.005, cancellationToken: Token).FixedStepsExecuted);
            Assert.Equal(3, s.StepFrame(0.026, Vector3.UnitZ, cancellationToken: Token).FixedStepsExecuted);
            s.Checkpoint("held", _ => { });
            s.KeyUp(KeyCode.Space);
            s.GamepadButtonUp(GamepadButton.A);
            s.StepFrame(0.02, pauseSimulation: true, cancellationToken: Token);
            recording.Apply("add", "4");
            s.StepFrame(0.02, cancellationToken: Token);
            Assert.True(s.BuildReport("edges", "end").History!.DroppedCount > 0);
            await recording.ExportAsync(_root, Token);
        }
        var replay = await SimulationReplay.LoadAsync(FilePath(), Token);
        Assert.Equal("2", replay.Setup.Parameters["offset"]);
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(FilePath(), Token));
        var edges = document.RootElement.GetProperty("Events").EnumerateArray()
            .Where(e => e.GetProperty("Kind").GetString() == "step")
            .Select(e => e.GetProperty("State").GetProperty("edges").GetProperty("Exact").GetString()).ToArray();
        Assert.Equal(["True/True/False/True/False", "False/True/False/False/False",
            "False/True/False/False/False", "False/False/True/False/True", "False/False/False/False/False"], edges);
        var result = await SimulationReplayRunner.RunAsync(replay, Scenario(noise: 1e-7), Token);
        Assert.True(result.Matched);
        Assert.Equal(5UL, result.Report.SimulationStep);
        var partial = await SimulationReplayRunner.RunAsync(replay, Scenario(), Token, "held");
        Assert.True(partial.Matched);
        Assert.Equal(3UL, partial.Report.SimulationStep);
        var changed = await SimulationReplayRunner.RunAsync(replay, Scenario(2), Token, runDirectory: Path.Combine(_root, "changed"));
        Assert.Equal(new ReplayDifference(2, 2, "count", new(Number: 17), new(Number: 18)), changed.Difference);
        Assert.Equal(SimulationReportStatus.Failed, changed.Report.Status);
        Assert.Equal("axis", (await SimulationReplayRunner.RunAsync(replay, Scenario(noise: 0.01), Token)).Difference?.Field);
        Assert.False((await SimulationReplayRunner.RunAsync(replay, Scenario(), Token, maxSteps: 2)).Matched);
        Assert.False((await SimulationReplayRunner.RunAsync(replay, Scenario(), Token, maxSeconds: 0.01)).Matched);
        Assert.False((await SimulationReplayRunner.RunAsync(replay, Scenario() with { Apply = null }, Token)).Matched);
        await Assert.ThrowsAsync<InvalidDataException>(() => SimulationReplayRunner.RunAsync(replay, Scenario() with { Scenario = "other" }, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => SimulationReplayRunner.RunAsync(replay, Scenario() with { ContentVersion = "v2" }, Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => SimulationReplayRunner.RunAsync(replay, Scenario(), new(true)));
        await Assert.ThrowsAsync<IOException>(() => SimulationReplayRunner.RunAsync(replay, Scenario() with { Create = _ => throw new IOException() }, Token));
    }

    [Fact]
    public async Task FrameFaultIsATerminalEvent()
    {
        await using var recording = await SimulationRecording<Counter>.StartAsync(Scenario(-2), Setup, cancellationToken: Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recording.RunAndExportAsync(_root,
            r => r.Session.StepFrame(0.08, cancellationToken: Token), Token));
        var replay = await SimulationReplay.LoadAsync(FilePath(), Token);
        var same = await SimulationReplayRunner.RunAsync(replay, Scenario(-2), Token);
        Assert.True(same.ReproducedFault);
        Assert.Equal(SimulationReportStatus.Error, same.Report.Status);
        var repaired = await SimulationReplayRunner.RunAsync(replay, Scenario(), Token);
        Assert.Equal("exception", repaired.Difference?.Field);
        Assert.Equal(2UL, repaired.Difference?.Step);
    }

    [Fact]
    public async Task FailedCheckpointCanBeReplayedButUncontrolledDependenciesPreventConfirmation()
    {
        var scenario = Scenario();
        await using var recording = await SimulationRecording<Counter>.StartAsync(scenario,
            Setup with { UncontrolledDependency = "stream completion" }, cancellationToken: Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recording.RunAndExportAsync(_root, r =>
        {
            r.Session.StepFrame(0.05, cancellationToken: Token);
            r.Session.Checkpoint("broken", _ => throw new InvalidOperationException("bad state"));
        }, Token));
        var replay = await SimulationReplay.LoadAsync(FilePath(), Token);
        var result = await SimulationReplayRunner.RunAsync(replay, scenario, Token, "broken");
        Assert.False(result.Matched);
        Assert.Equal("stream completion", result.Limitation);
        Assert.Null(result.Difference);
        var json = await File.ReadAllTextAsync(FilePath(), Token);
        await File.WriteAllTextAsync(FilePath(), json.Replace("\"Sequence\":2", "\"Sequence\":7"), Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => SimulationReplay.LoadAsync(FilePath(), Token));
    }

    [Fact]
    public async Task RejectsIncompleteAndInvalidFiles()
    {
        await using var small = await SimulationRecording<Counter>.StartAsync(Scenario(), Setup,
            maxBytes: 1024, cancellationToken: Token);
        small.Session.StepFrames(30, 0.02, cancellationToken: Token);
        Assert.False(small.Finish().Complete);
        await using var recording = await SimulationRecording<Counter>.StartAsync(Scenario(), Setup, 1, cancellationToken: Token);
        recording.Session.StepFrame(0.1, cancellationToken: Token);
        await recording.ExportAsync(_root, Token);
        var replay = await SimulationReplay.LoadAsync(FilePath(), Token);
        Assert.False(replay.Complete);
        await Assert.ThrowsAsync<InvalidDataException>(() => SimulationReplayRunner.RunAsync(replay, Scenario(), Token));
        var json = await File.ReadAllTextAsync(FilePath(), Token);
        await File.WriteAllTextAsync(FilePath(), json.Replace("\"Version\":1", "\"Version\":9"), Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => SimulationReplay.LoadAsync(FilePath(), Token));
        await File.WriteAllTextAsync(FilePath(), "{", Token);
        await Assert.ThrowsAsync<JsonException>(() => SimulationReplay.LoadAsync(FilePath(), Token));
    }

    [Fact]
    public async Task ProtectsPathsAndOriginalFailure()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => SimulationRecording<Counter>.StartAsync(
            Scenario() with { Scenario = "../bad" }, Setup with { Scenario = "../bad" }, cancellationToken: Token));
        var blocked = Path.Combine(_root, "file");
        await File.WriteAllTextAsync(blocked, "", Token);
        await using var recording = await SimulationRecording<Counter>.StartAsync(Scenario(), Setup, cancellationToken: Token);
        var original = new InvalidOperationException("scenario");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            recording.RunAndExportAsync(blocked, _ => throw original, Token));
        Assert.Same(original, thrown);
        Assert.IsAssignableFrom<IOException>(thrown.Data["ReplayExportError"]);
    }

    [Fact]
    public async Task AttachmentFailuresPreserveOtherCapturesDuringRecordingAndReplay()
    {
        var scenario = Scenario() with
        {
            Inspect = (_, name) => name == "first" ? throw new IOException("inspection failed") : "{}"u8.ToArray(),
            CapturePng = (_, name) => name == "second" ? throw new IOException("image failed") : [1, 2, 3]
        };
        await using var recording = await SimulationRecording<Counter>.StartAsync(scenario, Setup, cancellationToken: Token);
        recording.Session.Checkpoint("first", _ => { });
        recording.Session.Checkpoint("second", _ => { });
        var replay = await recording.ExportAsync(_root, Token);
        var repeat = Path.Combine(_root, "repeat");
        Assert.True((await SimulationReplayRunner.RunAsync(replay, scenario, Token, runDirectory: repeat)).Matched);

        foreach (var root in new[] { _root, repeat })
        {
            var folder = Path.Combine(root, "edges", "end", "simulation");
            using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(folder, "manifest.json"), Token));
            var checkpoints = manifest.RootElement.GetProperty("checkpoints");
            Assert.Equal("first", checkpoints.GetProperty("checkpoint-0000.png").GetString());
            Assert.Equal("second", checkpoints.GetProperty("checkpoint-0001.inspection.json").GetString());
            Assert.Equal("{}", await File.ReadAllTextAsync(Path.Combine(folder, "checkpoint-0001.inspection.json"), Token));
            Assert.Equal("inspection failed", manifest.RootElement.GetProperty("attachmentError").GetString());
            var errors = manifest.RootElement.GetProperty("attachmentErrors");
            Assert.Equal(2, errors.GetArrayLength());
            Assert.Equal("first", errors[0].GetProperty("checkpoint").GetString());
            Assert.Equal("inspection.json", errors[0].GetProperty("extension").GetString());
            Assert.Equal("second", errors[1].GetProperty("checkpoint").GetString());
            Assert.Equal("image failed", errors[1].GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task FailedAttachmentsCountTowardsCaptureLimit()
    {
        var attempts = 0;
        var scenario = Scenario() with
        {
            Inspect = (_, _) =>
            {
                attempts++;
                throw new IOException("offline");
            }
        };
        await using var recording = await SimulationRecording<Counter>.StartAsync(scenario, Setup, cancellationToken: Token);
        for (var i = 0; i < 1026; i++)
            recording.Session.Checkpoint($"check-{i}", _ => { });
        await recording.ExportAsync(_root, Token);
        Assert.Equal(1024, attempts);
        using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(FilePath("manifest.json"), Token));
        var errors = manifest.RootElement.GetProperty("attachmentErrors");
        Assert.Equal(1025, errors.GetArrayLength());
        Assert.Equal("check-1024", errors[1024].GetProperty("checkpoint").GetString());
    }

    [Fact]
    public async Task OrdinarySessionsDoNotWriteReplay()
    {
        await using var s = await GameTestSession<Counter>.CreateAsync(() => new(Setup, -1),
            new GameTestSessionOptions { EvidenceRunDirectory = _root, Scenario = "edges" }, Token);
        s.StepFrame(0.1, cancellationToken: Token);
        await s.ExportReportAsync(_root, "edges", "end", Token);
        Assert.False(File.Exists(FilePath()));
    }

    [Fact]
    public async Task NavigationReplay()
    {
        var root = Environment.GetEnvironmentVariable("SMOKE_REPLAY_EXAMPLE") ?? _root;
        var scenario = new ReplayScenario<TraversalScenarioGame>("route",
            setup => new(new TraversalScenarioOptions
            {
                Layout = TraversalWorldLayout.CreateUDetour(setup.Seed, bool.Parse(setup.Parameters["closed"]))
            }),
            s => new Dictionary<string, ReplayValue>
            {
                ["x"] = new(Number: s.Game.AgentFeetPosition.X, Tolerance: 1e-5),
                ["z"] = new(Number: s.Game.AgentFeetPosition.Z, Tolerance: 1e-5),
                ["arrived"] = new(s.Game.HasReachedGoal.ToString())
            },
            Apply: (game, _, goal) => Assert.True(game.TryPlanToSemanticGoal(goal, PlanTriggerReason.Initial)),
            Inspect: (s, name) => SceneInspectionJsonWriter.ToUtf8Bytes(SceneInspector.Capture(s.Game.World,
                new SceneInspectionRequest
                {
                    Scenario = "route", Checkpoint = name, FrameIndex = (long)s.FrameIndex,
                    SimulationStep = (long)s.SimulationStep, Bindings = s.Game.GetBindings()
                })));
        var setup = new ReplaySetup("route", 2026, new Dictionary<string, string> { ["closed"] = "false" });
        var input = Environment.GetEnvironmentVariable("SMOKE_REPLAY_INPUT");
        if (input == null)
        {
            await using var recording = await SimulationRecording<TraversalScenarioGame>.StartAsync(scenario, setup, cancellationToken: Token);
            recording.Apply("plan", "beacon.exit");
            recording.Session.RunUntil("arrival", g => g.HasReachedGoal, 1.0 / 60, 600, cancellationToken: Token);
            recording.Session.Checkpoint("arrival", o => Assert.True(o.Game.HasReachedGoal));
            await recording.ExportAsync(Path.Combine(root, "original"), Token);
        }
        string Folder(string run) => Path.Combine(root, run, "route", "end", "simulation");
        var replay = await SimulationReplay.LoadAsync(input ?? Path.Combine(Folder("original"), "replay.json"), Token);
        var result = await SimulationReplayRunner.RunAsync(replay, scenario, Token, runDirectory: Path.Combine(root, "repeat"));
        Assert.True(result.Matched);
        Assert.True(File.Exists(Path.Combine(Folder("repeat"), "checkpoint-0000.inspection.json")));
        var changed = scenario with
        {
            Observe = s => s.FrameIndex >= 5
                ? new Dictionary<string, ReplayValue>(scenario.Observe(s)) { ["x"] = new(Number: s.Game.AgentFeetPosition.X + 1) }
                : scenario.Observe(s)
        };
        var mismatch = await SimulationReplayRunner.RunAsync(replay, changed, Token, runDirectory: Path.Combine(root, "changed"));
        Assert.Equal("x", mismatch.Difference?.Field);
        Assert.Equal(6UL, mismatch.Difference?.Step);
    }
}
