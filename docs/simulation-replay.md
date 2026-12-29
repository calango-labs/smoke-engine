# Record and replay a headless simulation

## Try the navigation example

Run from the repository root in PowerShell. The [integration consumer](../tests/Integration/Smoke.Platform.Tests/SimulationReplayTests.cs) owns the route factory, navigation assets, comparison fields and inspection providers. Hosting the example here keeps those fixtures out of Smoke.Perf and Smoke.WorldTool.

```powershell
$tests = 'tests/Integration/Smoke.Platform.Tests'
$filter = 'FullyQualifiedName~SimulationReplayTests.NavigationReplay'
$run = "$PWD/work/replay-$([guid]::NewGuid())"
$env:SMOKE_REPLAY_EXAMPLE = $run
dotnet test $tests -c Release --filter $filter

$part = 'route/end/simulation'
$env:SMOKE_REPLAY_INPUT = "$run/original/$part/replay.json"
$env:SMOKE_REPLAY_EXAMPLE = "$run/manual"
dotnet test $tests -c Release --no-build --filter $filter
Remove-Item Env:SMOKE_REPLAY_INPUT,Env:SMOKE_REPLAY_EXAMPLE

Get-ChildItem "$run/original/$part" -File | ForEach-Object {
    $copy = "$run/manual/repeat/$part/$($_.Name)"
    if ((Get-FileHash $_.FullName).Hash -ne (Get-FileHash $copy).Hash) { throw $_.Name }
}
Get-Content "$run/manual/changed/$part/divergence.json"
```

The first invocation creates a U-shaped detour with seed 2026 and the direct door open, commands a plan to `beacon.exit`, runs to physical arrival and checks the arrival snapshot. It disposes the session before loading the file. The second invocation reuses the file in another process. Both run a negative control that adds one unit to observed X starting after five completed frames. Expect a difference in `x` at frame 6, step 6. The test requires this difference to pass. The example accepts its own route fixture. Use a fresh output directory for each invocation.

## Use the API

Reference Smoke.Testing only in the test consumer. Supply a factory that creates a fresh game from the frozen setup, including any saved initial state. For example, given a consumer-defined Courier game with a position, a delivery count and a gate control method, the following records a gate decision.

```csharp
var scenario = new ReplayScenario<Courier>(
    "delivery",
    setup => new Courier(setup.Seed, setup.Parameters["route"], setup.InitialState),
    s => new Dictionary<string, ReplayValue>
    {
        ["x"] = new(Number: s.Game.Position.X, Tolerance: 0.0001),
        ["delivered"] = new(s.Game.Delivered.ToString(CultureInfo.InvariantCulture))
    },
    ContentVersion: "map-3",
    Apply: (game, command, argument) =>
    {
        if (command != "gate") throw new InvalidDataException();
        game.SetGateOpen(bool.Parse(argument));
    });
var setup = new ReplaySetup("delivery", 42,
    new Dictionary<string, string> { ["route"] = "west" }, "map-3");
await using (var recording = await SimulationRecording<Courier>.StartAsync(
    scenario, setup, options: new() { FixedStepSeconds = 1d / 60 }, cancellationToken: ct))
{
    await recording.RunAndExportAsync(originalDirectory, r =>
    {
        r.Session.KeyDown(KeyCode.Space);
        r.Session.StepFrame(0.005);
        r.Apply("gate", "true");
        r.Session.StepFrame(0.04);
        r.Session.KeyUp(KeyCode.Space);
        r.Session.Checkpoint("gate", _ => { });
    }, ct);
}

var path = SimulationArtifactPath.Resolve(originalDirectory, "delivery", "end", fileName: "replay.json");
var trace = await SimulationReplay.LoadAsync(path, ct);
var result = await SimulationReplayRunner.RunAsync(trace, scenario, ct,
    untilCheckpoint: "gate", maxSteps: 120, maxSeconds: 2, runDirectory: repeatDirectory);
```

Use `Finish()` for an in-memory recording or `ExportAsync` to finish and save one. Finish once. `RunAndExportAsync` also attempts export on a failing assertion and preserves the original exception. Secondary export failures appear in `Exception.Data["ReplayExportError"]`. For load failures supply `GameTestSessionOptions.EvidenceRunDirectory` at startup. The normal load failure report applies before there is a session to record.

## What is compared

* Version 1 starts at creation with default headless game options and the recorded fixed step, catch-up limit and delta clamp. No arbitrary type names are activated. Match scenario and content version explicitly. Validate scenario-specific parameters, command names and values in consumer code before acting on them.
* Use the session input, movement, restart and window methods. The ordered stream includes raw portable events and each requested frame delta, explicit movement and pause. A shadow simulation clock validates tick order. Zero-step frames retain edges. The last fixed-update observer samples before clearing edges, so only the first step in a batch sees them. During that callback the host frame index counts completed frames and the host clock already covers the batch. Use the one-based frame and tick in the difference for localization.
* Keep observers and checkpoint assertions read-only. The runner compares snapshots at each fixed step, at checkpoint entry and at normal termination. It replays the recorded prefix through the first named checkpoint or the terminal event. It does not rerun arbitrary assertions, progress predicates or callbacks. A matching trace of a failed assertion means the observed state recurred. Consult the original simulation report for the assertion. A frame exception terminates recording. The same exception type at the same point sets `ReproducedFault` and retains error status.
* Supply stable ordinal field names and discrete strings or finite numbers with absolute tolerances. The recording controls the tolerance. Missing and extra fields count as differences. Encode large integer IDs as strings. The first field in ordinal order at the first differing observation wins. A frame can finish its remaining steps after a mismatch. The divergence snapshot identifies the earlier point.
* `Matched` covers only these observations and the requested prefix. Avoid relying on exact floating-point physics across platforms. Use `Apply` between frames for externally chosen region publication, clock samples, parameter changes or obstacle updates. Have the consumer defer asynchronous results until the corresponding decision. Seed all random sources explicitly. Direct writes through game, clock, keyboard or window objects bypass recording. Declare any uncontrolled dependency in `ReplaySetup.UncontrolledDependency` to prevent a confirmed match. Missing handlers stop replay. No GPU, audio device or wall-clock pacing is required.

## Evidence and budgets

The existing run layout is `<run>/<scenario>/<checkpoint>/simulation/`. The default terminal checkpoint is `end`. The caller authorizes the run root and explicit input file. Use private directories without concurrent writers. Portable segments are validated and replay paths reject links and junctions. File creation is exclusive. Treat the manifest, written last, as the completion marker.

* `simulation.json` keeps its existing schema, aggregate timing, issues, seed, parameters and bounded diagnostic history. That history can drop old commands, round analog values and omit frame timing and modifier details.
* `replay.json` independently stores the versioned setup, limits, completeness flag, ordered commands, frames, observations and termination. Truncating diagnostic history has no effect on replay. Source-generated JSON metadata keeps this path compatible with trimming. The file is a test input, not an authenticated record.
* `divergence.json` records the first differing field, expected and observed values, frame and step. `manifest.json` lists versions, status, failure, prerequisites, available files, missing optional parts and checkpoint associations.
* Optional `Inspect` and `CapturePng` delegates return owned byte arrays. Compose `SceneInspector.Capture` and `SceneInspectionJsonWriter.ToUtf8Bytes` in the consumer as in the example. Use a graphics adapter only on its owning thread. The delegates receive checkpoint names and can capture the first difference. File names are generated independently of those names. If one capture fails, the other provider and later checkpoints can still produce evidence. The manifest keeps the first error message in `attachmentError` and lists each failure in `attachmentErrors` with its checkpoint, file extension and message.
* Recording retains up to 100,000 events by default, configurable to 1,000,000. The JSON budget defaults to 64 MiB and can be lowered with `maxBytes`. Input commands, frames, steps, checkpoints and termination each consume a slot. Either limit stops capture and marks the recording incomplete. The runner rejects it. Attachments share a separate 64 MiB budget across 1,024 capture attempts, including failures. Oversized attachments are skipped so smaller ones may still fit. The manifest records the first skipped attempt when the attempt limit is reached. These are payload limits, not heap limits. Keep individual observations small. Exclude secrets and private data from parameters, text inputs, exception messages and snapshots.
* Replay defaults to one million steps and 3,600 seconds of requested frame time. It refuses an entire frame that would cross a limit. Cancellation is cooperative during loading, between events and at fixed-step observations. Consumer code must bound its own synchronous work. Disabled sessions allocate no trace or snapshot buffers. Recording allocates events and field snapshots and measures their serialized size in memory. Only explicit export writes the package.
