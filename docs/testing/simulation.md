# Headless Game Simulation Testing (`Smoke.Testing`)

`Smoke.Testing` is an optional test library for running short deterministic sessions of a real `Smoke.Game` without a native window, GPU, physical audio output, or wall-clock waiting.

Shipping games and runtime assemblies do not reference `Smoke.Testing`. Reference it only from test projects (such as `tests/Integration/Smoke.Platform.Tests`).

## Copyable example: initialize, move, checkpoint, restart, and rerun

```csharp
using Smoke;
using Smoke.Hosting;
using Smoke.Testing;
using System.Numerics;
using Xunit;

public sealed class BeaconFlightSimulationTests
{
    private sealed class BeaconFlightGame : Game
    {
        private Entity _ship;
        private Entity _beacon;

        public Vector3 ShipPosition => _ship.Position;

        protected override void Load()
        {
            _ship = Scene.Add(Primitives.Cube(), new(0f, 2f, 0f));
            _beacon = Scene.Add(Primitives.Box(new(0.85f, 1.8f, 0.85f)), new(0f, 2f, -12f));
            Camera.Follow(_ship);
        }

        protected override void Update(float deltaTime) =>
            _ship.Position += Movement * (8f * deltaTime);

        protected override void Restart() =>
            _ship.Position = new(0f, 2f, 0f);
    }

    [Fact]
    public async Task ApproachCheckpointIsRepeatable()
    {
        var ct = TestContext.Current.CancellationToken;
        var runDirectory = Path.Combine(Path.GetTempPath(), $"smoke-run-{Guid.NewGuid():N}");

        await using var session = await GameTestSession<BeaconFlightGame>.CreateAsync(
            () => new BeaconFlightGame(),
            options =>
            {
                options.Window.Title = "Beacon Flight";
                options.Window.Width = 1280;
                options.Window.Height = 720;
            },
            ct);

        // 1. Move along -Z for 1 second of simulated time and verify the approach checkpoint.
        session.SetMovement(new Vector3(0f, 0f, -1f));
        session.AdvanceBy(1.0, cancellationToken: ct);

        var firstPosition = session.Expect(
            "ship-reaches-approach-z",
            g => g.ShipPosition,
            pos => Assert.InRange(pos.Z, -8.15f, -7.85f),
            entityId: "ship");

        // Export simulation.json to <run>/beacon-flight/approach/simulation/simulation.json.
        await session.ExportReportAsync(runDirectory, "beacon-flight", "approach", ct);

        // 2. Restart clears movement and resets the fixture, then rerun the same sequence.
        session.Restart();
        session.SetMovement(new Vector3(0f, 0f, -1f));
        session.AdvanceBy(1.0, cancellationToken: ct);

        var secondPosition = session.Read(g => g.ShipPosition);
        Assert.True(Vector3.Distance(firstPosition, secondPosition) <= 1e-5f);
    }
}
```

## Time advancement semantics

`GameTestSession<TGame>` drives the real `GameWindow` and `GameHost` accumulator (`SimulationClock` / `FixedStepClock`) without calling `Game.Update` directly or sleeping on wall-clock time.

- `StepFrame(deltaSeconds)`: advances **one logical frame** with an explicit delta. A single frame may execute `0`, `1`, or multiple fixed steps depending on the accumulated remainder and `FixedStepSeconds`. Large deltas saturate at `MaxFrameDeltaSeconds` / `MaxCatchUpSteps`, distinguishing `RequestedSeconds`, `SimulatedSeconds`, `DiscardedSeconds`, and `AccumulatedSeconds`.
- `StepFrames(frameCount, frameDeltaSeconds)`: advances `N` logical frames with `frameDeltaSeconds` each (`frameCount = 0` runs zero frames).
- `AdvanceBy(durationSeconds, frameDeltaSeconds?)`: subdivides `durationSeconds` into frames that respect the active `SimulationClock` ceiling (`min(MaxFrameDeltaSeconds, MaxCatchUpSteps * FixedStepSeconds - AccumulatedSeconds)`) so time is not silently dropped, and processes any fractional remainder in the final frame (`durationSeconds = 0` runs zero frames).
- `RunUntil(...)`: advances frame-by-frame until a typed selector satisfies a predicate, with a mandatory `maxFrames` bound (and optional `maxSimulatedSeconds`). On timeout it records `wait_condition_timeout` (`status: "failed"`) and throws `SimulationExpectationException` with condition name, last observed value, delta, `FrameIndex`, `SimulationStep`, and limits.
- **Invalid inputs**: `NaN`, `Infinity`, negative durations/deltas, non-positive limits, and frame deltas too small to make forward progress throw `ArgumentOutOfRangeException`.
- **Pause & cancellation**: `pauseSimulation: true` advances render time while flushing the fixed-step accumulator and running zero fixed steps; `CancellationToken` is checked before every frame and during `LoadAsync`.

## Input and window commands

- **Production mapping**: `KeyDown`, `KeyUp`, `PressKey`, gamepad helpers, and `InjectInput` feed real `KeyboardState`, `GamepadState`, and `GameWindow.ProcessInput` / `GameWindow.UpdateInput`. Diagonal movement is normalized by `Game.Move`.
- **Edge preservation and single-shot commands**: press/release edges on `KeyboardState` and `GamepadState` are preserved across `0`-step frames and consumed after the first fixed step of a multi-step frame so one-shot actions are never repeated across catch-up steps.
- **Window vs simulation commands**: `ResizeWindow`, `CloseWindow`, `SetWindowFocus`, and `KeyCode.Escape` are recorded under category `window`; movement, keyboard/gamepad gameplay inputs, and `Restart` (`KeyCode.R`) are recorded under category `simulation`.

## Evidence export (`simulation.json`)

Call `ExportReportAsync(runDirectory, scenario, checkpoint)` or `TryExportReportAsync(...)` to write `<runDirectory>/<scenario>/<checkpoint>/simulation/simulation.json` atomically using reflection-free UTF-8 JSON (`schemaVersion: 1`, `kind: "simulation"`):

- Distinguishes **loading/infrastructure errors** (`status: "error"`, `phase: "load"`, e.g. `game_load_failed` or `game_load_canceled`) from **gameplay expectation failures** (`status: "failed"`, `phase: "simulation"`, `firstDivergence` with `expectation_failed` or `wait_condition_timeout`).
- Command history is bounded (`MaxCommandHistoryEntries`, default `256`) and exists only inside `GameTestSession<TGame>`.
- Evidence export failures during error handling never mask or replace the original load or assertion exception.

## Limits and pending integration

- **Native-service limits**: `GameTestSession<TGame>` does not create a Win32/SDL window, initialize Vulkan, open an audio device, or invoke `ConfigureRenderer` / `Draw`. Games that require GPU readback, native window handles, or physical audio devices during `LoadAsync` or `Update` cannot be exercised solely in headless simulation.
- **Pending integration with companion parts**:
  - **03 (Inspection)** and **05 (Spatial)**: observe any checkpoint through `onCompleted` callbacks or `Checkpoint(...)` using `session.Game`, `session.FrameIndex`, and `session.SimulationStep`.
  - **04 (Visual)**: replay the same deterministic input sequence and timing cadence on the rendered path using the shared `simulation.json` checkpoint contract (`scenario`, `checkpoint`, `frameIndex`, `simulationStep`).

## Running the tests

```sh
dotnet test tests/Integration/Smoke.Platform.Tests/Smoke.Platform.Tests.csproj -c Release --filter "FullyQualifiedName~GameTestSessionTests"
dotnet test smoke.slnx -c Release
```
