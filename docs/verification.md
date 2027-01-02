# Engine verification

Three independent workflows run on pull requests, merge groups, main branch pushes, manual dispatch and a weekly schedule.

| Workflow | Required check |
| --- | --- |
| [Cross-platform build and tests](../.github/workflows/platform-tests.yml) | Platform tests passed |
| [Native AOT and runtime budgets](../.github/workflows/native-aot.yml) | Trimming, allocations and physics |
| [GitHub Actions validation](../.github/workflows/workflow-validation.yml) | Validate workflow definitions |

The matrix summary requires every platform to pass. The main branch ruleset requires a pull request and prevents deletion and force pushes. Reviews and CI results are advisory. Classic branch protection limits updates to the maintainers listed in [CODEOWNERS](../.github/CODEOWNERS) and GitHub administrators. They can merge their own pull requests. Other writers need a maintainer to merge even after approval. Configure the main branch push allowlist manually before applying the ruleset and keep it synchronized with CODEOWNERS. The setup script does not manage this allowlist. The jobs use GitHub-hosted machines, read-only repository contents, pinned action revisions and no deployment credentials. The separate publish workflow requests a temporary NuGet key only for version tags. Dependabot checks action pins and NuGet dependencies weekly.

## Module reviews

Use the [shared review guidance](../.github/copilot-instructions.md) and [module instructions](../.github/instructions) when reviewing a change. Each source project needs one matching scope. Run `./.github/scripts/review-guidance.ps1` after editing those files. The workflow runs `./.github/scripts/review-guidance.ps1 -Check` and rejects incomplete coverage or drift in the [CodeRabbit configuration](../.coderabbit.yaml). The integration needs a separate GitHub App installation scoped to this repository. Configuration alone grants no access. Automated comments are advisory.

## Changes against the target branch

For pull requests and merge groups, GitHub Actions checks out the exact base commit under `work/reference`. Both revisions use the same SDK. The Linux job builds both solutions, then [compares the dependencies](../tools/scripts/compare-dependencies.ps1). The script fails on added direct or transitive runtime dependency names in existing projects. Breaking API changes are expected and not checked. It compares resolved Release manifests, so switching a transitive dependency to direct is visible. NuGet audit covers package advisories separately. New assemblies enter the comparison once they are present on the target branch.

The Windows job publishes the same probe against both source trees. Reproduce with `./tools/Benchmarks/Modularity/verify-optional.ps1 -BaselineRoot work/reference`. A larger managed allocation count when initializing a second empty host or more than 4,096 bytes of executable growth fails the comparison. This initial allowance accommodates binary alignment. The first host warms process-wide caches. Review one-time initializers and unmanaged resources separately. Changes to shared contracts and budgets require review of the measured impact.

## Release tests

Use the .NET 11 SDK from [global.json](../global.json). The matrix covers Windows, macOS and headless Linux. Linux exercises portable code. Rendering and hardware validation still need a supported GPU and Vulkan validation layers.

```sh
dotnet restore smoke.slnx -p:NuGetAudit=true -p:NuGetAuditMode=all
dotnet build smoke.slnx -c Release --no-restore
dotnet test smoke.slnx -c Release --no-build -m:1 --logger trx --results-directory work/tests -- xUnit.ParallelizeTestCollections=false
```

Serial runs reduce interference between allocation measurements. Investigate failures before changing a budget. CI retains TRX results, the native map and the JSON report for seven days.

## Game tests

For a complete input trace and the first divergent simulation step, see [Record and replay a headless simulation](simulation-replay.md).

Run commands from the repository root. Test projects can reference [Smoke.Testing](../src/Smoke.Testing) and [Smoke.Inspection](../src/Smoke.Inspection). Keep both out of shipping projects. The [flight scene](../tests/Integration/Smoke.Platform.Tests/VisualTesting/VisualBeaconFlightScene.cs) is shared by headless and Vulkan tests. It advances a real game for one second at 8 m/s along -Z. The checkpoint expects the ship at (0, 2, -8) and the beacon at (0, 2, -12).

### Reproduce a checkpoint

```powershell
$tests = 'tests/Integration/Smoke.Platform.Tests'
$env:SMOKE_CHECKPOINT_RUN_DIR = "$PWD/work/check-$([guid]::NewGuid())"
dotnet test $tests -c Release --filter FullyQualifiedName~BeaconFlightUsesOneCheckpoint
Remove-Item Env:SMOKE_CHECKPOINT_RUN_DIR
```

Omit the environment variable to use disposable test storage. The retained run contains simulation, inspection and spatial JSON under `beacon-flight/approach/<kind>/<kind>.json`. The separate `negative-control` directory intentionally records a failing overlap followed by an assertion that restoring the target clears it. Compare scenario, checkpoint, frameIndex and simulationStep before correlating reports. A frame can contain zero or multiple fixed steps. The presented frame index is independent.

Use [GameTestSessionTests](../tests/Integration/Smoke.Platform.Tests/GameTestSessionTests.cs) for input, time and failure examples. The session owns the headless window adapter and host. Dispose it with `await using`. It never opens a native window or calls Draw. Games that require a native handle during loading need a platform test.

```csharp
await using var session = await GameTestSession<VisualBeaconFlightScene>.CreateAsync(
    () => new VisualBeaconFlightScene(), cancellationToken: token);
session.SetMovement(-Vector3.UnitZ);
session.AdvanceBy(1, cancellationToken: token);
session.Expect("ship Z", game => game.ShipPosition.Z,
    z => Assert.InRange(z, -8.001f, -7.999f), entityId: "ship");
session.Restart();
```

Use StepFrame for a particular delta, StepFrames for a fixed number of frames and a bounded wait for a condition. Inspect discarded time and actual fixed steps when a large delta is clamped. Report the first divergent expectation before retrying.

### Inspect and validate a scene

[SceneInspectionTests](../tests/Integration/Smoke.Platform.Tests/SceneInspectionTests.cs) captures the scene on its owning thread after advancing. Bind semantic IDs explicitly. Local IDs depend on creation order. Set EntityIds to restrict output. Attachments contribute to their parent's world bounds. Draw enabled, frustum intersection and actual pixel visibility are different observations. Without visibility evidence occlusion remains unknown.

Create a SpatialValidation per snapshot and opt into rules by calling them. Distances are metres. The tool schedules no game work.

- Overlap checks selected unordered pairs once, using the first call's tolerance or explicit exclusion. Each intersection length must exceed tolerance. Containment measures the smaller interval. Visual overlap is a warning unless warningsAsErrors is enabled.
- Spawn takes axis-aligned collision boxes selected by the caller. Exclude triggers and use the same ID for self. Touching the floor is allowed. Do not substitute a visual bound for a capsule.
- Ground compares each supplied support point to a sampled height along +Y. Provide a height from a plane, terrain or raycast. A missing sample is inconclusive.
- Clearance compares available width and height to the agent plus total margins. Route and InteractionReach delegate to `NavigationInspectionProvider.QueryRoute`, which uses `NavMeshQuery.PlanPath` in a single pass with the supplied filter and Euclidean projection tolerance. Diagnostics separate proven unreachability (`SPATIAL_UNREACHABLE` / `SPATIAL_INTERACTION_UNREACHABLE`), projection failures (`SPATIAL_PROJECTION_FAILED`), and inconclusive resource-limit or unavailable-navigation results (`SPATIAL_INCONCLUSIVE`). An opening alone cannot establish reachability.
- Check Status before accepting results. A required missing provider fails. Optional checks with no evaluated rules return Skipped. WriteToRunDirectory creates a fresh spatial report and refuses to overwrite it. `InspectionReportValidator` validates report envelopes and `subsystems.navigation.routes` invariants.

### Compare rendered frames

The portable comparer runs without hardware. The Vulkan test verifies repeatability and a deliberate change. To check for regressions between builds, keep approved PNGs outside the run directory. Use a separate reference root for each device and driver configuration. Run this PowerShell example on Windows with Vulkan 1.3 or newer.

```powershell
$tests = 'tests/Integration/Smoke.Platform.Tests'
$env:SMOKE_VISUAL_REQUIRE_VULKAN = '1'
$env:SMOKE_VISUAL_MODE = 'candidate'
$env:SMOKE_VISUAL_RUN_DIR = "$PWD/work/candidate-$([guid]::NewGuid())"
dotnet test $tests -c Release --filter FullyQualifiedName~CheckOrGenerateBeaconFlightReferences
```

Review both actual.png files under the run's beacon-flight directory. If approved, save them in an independent reference root. Candidate generation never updates the approved images.

```powershell
dotnet run --project src/Smoke.Cli -c Release -- capture approve $env:SMOKE_VISUAL_RUN_DIR --references "$PWD/work/approved"
```

Pass a scenario or checkpoint folder to approve only part of a run. The command changes nothing when an approved image differs, unless you add `--overwrite`. Use a new run directory for each comparison.

```powershell
$env:SMOKE_VISUAL_MODE = 'compare'
$env:SMOKE_VISUAL_REFERENCES = "$PWD/work/approved"
$env:SMOKE_VISUAL_RUN_DIR = "$PWD/work/compare-$([guid]::NewGuid())"
dotnet test $tests -c Release --filter FullyQualifiedName~CheckOrGenerateBeaconFlightReferences
Remove-Item Env:SMOKE_VISUAL_MODE, Env:SMOKE_VISUAL_REFERENCES, Env:SMOKE_VISUAL_RUN_DIR, Env:SMOKE_VISUAL_REQUIRE_VULKAN
```

To repeat the comparison without a GPU, for example on images downloaded from CI, run `smoke capture compare <run> --references <approved> --diff <directory>`. It uses the tolerances recorded by each test and leaves the run unchanged. `smoke capture validate <run>` checks that the reports are well formed and agree on each checkpoint. Add `--require-passed` to also fail on reports that recorded a failure.

Read visual.json for capture metadata, issue codes and metrics. Inspect actual.png and diff.png on mismatch. The flight test counts pixels where any RGBA channel differs by more than one level and fails above 0.1% divergent pixels. A missing reference fails separately. Hardware unavailability skips optional tests and fails a required run. The reference workflow skips when no mode is set.

### Optional external consumer check

After the engine suite passes, follow the [official samples setup](https://github.com/calango-labs/smoke-samples) and verify the pinned version first. From that repository, repeat against the candidate checkout.

```powershell
$env:SmokeEngineRoot = (Resolve-Path '../smoke-engine').Path
dotnet build smoke-samples.slnx -c Release
dotnet test smoke-samples.slnx -c Release
```

On Windows with Vulkan 1.3+, run both examples using their READMEs and compare controls, reset, camera and feedback with the pinned revision. Record API or behavior differences and coordinate consumer changes separately. Clear the variable after testing. Engine tests and the synthetic flight captures above run independently.

## Embedded Vulkan shaders

Run `dotnet run --file tools/Shaders/ShaderTool.cs -- verify` from the repository root to check the committed SPIR-V headers and fingerprints, including quoted GLSL includes. CI runs this check without a GPU or Vulkan SDK.

After editing an engine shader, run `dotnet run --file tools/Shaders/ShaderTool.cs -- compile`. This requires `glslc` or `glslangValidator` and `spirv-val` in the Vulkan SDK or on PATH. The tool targets Vulkan 1.3, validates all outputs before replacing the binaries and updates `compiled-shaders.sha256`. Review the resulting changes with the shader sources. Both commands accept an optional repository root after the command name.

## NuGet packages

`Calango.Smoke` contains the engine assemblies and lists external libraries as dependencies. `Calango.Smoke.Testing` contains `Smoke.Testing` and `Smoke.Inspection` and requires the engine package of exactly the same version, because it uses engine internals. Reference it from test projects, not from the game. `Calango.Smoke.Cli` is a .NET tool with the [`smoke` command](../src/Smoke.Cli/README.md). All three take their version from [Directory.Build.props](../Directory.Build.props).

```powershell
dotnet pack src/Smoke -c Release -p:SmokePack=true -o work/package
dotnet pack src/Smoke.Testing -c Release -p:SmokePack=true -o work/package
dotnet pack src/Smoke.Cli -c Release -o work/package
./tests/Packaging/verify-package.ps1 -Run
```

The check needs Windows x64 and the Native AOT toolchain. It publishes games that reference only the engine package, then tests one of them from a project that references the testing package. It also installs the command line from its package, opens each command group, and tests and publishes the game that `smoke new` creates. It fails if a game that uses no physics, navigation, audio or animation retains that code, or if disabled renderer effects remain. A physics game confirms that the symbol patterns match. `-Run` also starts each game and needs a Vulkan GPU. Results are written to `work/package-check/report.json`.

When adding an optional renderer effect, add its shaders and hooks to [ILLink.Substitutions.xml](../src/Smoke.Graphics.Vulkan/ILLink.Substitutions.xml) and its property to [Calango.Smoke.targets](../src/Smoke/Package/buildTransitive/Calango.Smoke.targets).

### Publish a version

The [publish workflow](../.github/workflows/publish.yml) runs when a `v*` tag is pushed. It requires a commit from main and a tag that matches the package version. It tests and checks the packages, then publishes those same files through NuGet Trusted Publishing, so the repository stores no API key.

Configure these once:

- On nuget.org, add a Trusted Publishing policy for owner `calango-labs`, repository `smoke-engine`, workflow `publish.yml` and environment `nuget`.
- On GitHub, create the `nuget` environment with a required reviewer and set the `NUGET_USER` variable to the nuget.org user name that created the policy.

Published versions cannot be replaced.

## Performance measurements

Use [Smoke.Perf](../tools/Benchmarks/Smoke.Perf) to measure repeatable headless or Vulkan scenarios and compare two JSON reports with stable exit codes (`0` Passed, `1` Regression, `2` Inconclusive, `3` Error). `compare` and headless scenarios never initialize a window, audio device, or GPU, so they run on headless Linux as well as Windows and macOS.

### Measure and compare

```powershell
$run = "$PWD/work/perf-$([guid]::NewGuid())"
dotnet run --project tools/Benchmarks/Smoke.Perf -c Release -- measure --scenario sim-workload --seed 1337 --warmup 30 --frames 120 --runs 3 --output "$run/base"
dotnet run --project tools/Benchmarks/Smoke.Perf -c Release -- measure --scenario sim-workload --seed 1337 --warmup 30 --frames 120 --runs 3 --output "$run/cand"
dotnet run --project tools/Benchmarks/Smoke.Perf -c Release -- compare --baseline "$run/base/measurement.json" --candidate "$run/cand/measurement.json" --output "$run/cmp"
```

Run `dotnet run --project tools/Benchmarks/Smoke.Perf -c Release -- list-scenarios` to inspect built-in scenarios:

- Headless: `sim-empty-control` (empty `GameHost` control), `sim-workload` (`GameHost` with two opt-in regions: `simulation.kinematics` and `simulation.spatial_query`), `physics-rigid` (`PhysicsWorld` with vehicles disabled), `gameplay-patrol` (agent updates, proximity queries, character movement and a real physics step inside the same fixed-step host), and the optional feature pair `physics-vehicle-off` / `physics-vehicle-on` (vehicle contact tracking off vs on).
- Rendered GPU (explicit Windows/macOS Vulkan): `render-shadows-scene` (instanced 3D geometry with directional shadows and GPU timestamps), `render-characters` (`--entities` animated characters with 53 joints and about 11,000 triangles each, adding the `game.animate` and `render.skin_pack` regions), `render-characters-lod` (the same characters with two generated levels of detail), `render-static` and `render-static-lod` (`--entities` static meshes of about 6,000 triangles without and with two levels of detail) and the optional feature pair `render-clouds-off` / `render-clouds-on`.

Each measurement writes a versioned `measurement.json` and `summary.txt` into a fresh output directory without overwriting existing files. Startup, loading, and warmup are recorded separately from the steady-state window; reused in-process runs are labeled `warm-host-reused-process` rather than cold start. GPU timing reuses `VulkanGpuTimer` via `IViewportRendererDiagnostics` and correlates samples strictly to presented frame indices (`GpuTimingCorrelator`) without recycling stale `LastCompletedGpuTiming` values or issuing per-frame `DeviceWaitIdle`. `estimatedPostMs` is reported as a computed residual (`max(0, total - shadow - scene)`), not an independent pass timestamp. Unobserved optional metrics stay `null` with an explicit reason and valid sample count.

Use a different, nonexistent output directory for each invocation. The runner publishes the report and summary together. Exit codes are 0 for success, 1 for regression, 2 for incompatible runs and 3 for invalid data or infrastructure failure. Compare rebuilds statistics from measured runs and applies the baseline budget. Match SDK, runtime, device, driver, frame counts, regions and instrumentation settings. Missing allocation measurements stay null. An uninstrumented run cannot prove a zero-allocation budget.

Each repetition must supply required GPU timings and draw counters. Optional metrics missing from any repetition are reported as unavailable. For an even number of repetitions, the comparator averages the two middle values for each median. Unknown CPU models or missing GPU identity on rendered runs make comparisons inconclusive.

The patrol summary orders CPU regions by median of per-run means. Compare the same seed and entity count with identical switches. Inspect the per-run distributions and repeat noisy measurements before attributing a change to a subsystem. Rendered workloads verify presented frames separately from fixed simulation steps. The graphics API version and the device's raw driver version are separate fields.

### External consumers

Games and tools can reference `Smoke.Diagnostics` directly. Record CPU regions with PerformanceRegionRecorder, correlate GPU timestamps with GpuTimingCorrelator, and use PerformanceReportSerializer and PerformanceComparator for native reports. Consumers own any conversion to or from other formats.

## GLB world authoring, streaming, and optimization

Multi-region worlds authored in GLB can be generated, edited by `semanticId`, inspected, validated, cooked incrementally, diffed semantically, analyzed, optimized under quality gates, and simulated headlessly from cooked outputs using `smoke world` from [Smoke.Cli](../src/Smoke.Cli) (pure C#, Native AOT-compatible; also accepts GLB files authored in external tools such as Blender).

```powershell
dotnet run --project src/Smoke.Cli -c Release -- world generate --out "$run/v1-src" --seed 1337
dotnet run --project src/Smoke.Cli -c Release -- world validate "$run/v1-src/world_index.glb" --require-ids --report "$run/validation.json"
dotnet run --project src/Smoke.Cli -c Release -- world cook "$run/v1-src/world_index.glb" --out "$run/v1-cooked" --require-ids
dotnet run --project src/Smoke.Cli -c Release -- world validate "$run/v1-cooked/world.smworld.json" --report "$run/cooked-validation.json"
dotnet run --project src/Smoke.Cli -c Release -- world simulate "$run/v1-cooked/world.smworld.json" --seed 1337 --max-resident 2 --block-gate
dotnet run --project src/Smoke.Cli -c Release -- world edit --input "$run/v1-src/rampway.glb" --output "$run/v2-src/rampway.glb" --ops "$run/ops.json"
dotnet run --project src/Smoke.Cli -c Release -- world optimize "$run/v1-cooked/world.smworld.json" --out "$run/v1-opt" --ratio 0.5 --max-error 0.05 --max-bounds-drift 0.05 --max-loss 0.75
```

See [Automated 3D World Validation](world-validation.md) for validation groups (`structure`, `spatial`, `physics`, `navigation`), consumer rule configuration, deterministic CI reports, and documented exit codes (`0` passed, `1` failed/inconclusive, `2` invalid arguments/input, `3` operational failure).

`CookedWorldIndex` and `CookedWorldRegion` live in `Smoke.Assets` without glTF importer dependencies. `WorldRegionStreamer<TPayload>` and `SharedAssetLeasePool<TKey, TResource>` in `Smoke.GameFramework` are opt-in and add no state or per-frame work to games that do not instantiate them.



## Windows x64 Native AOT

Install the Visual Studio C++ build tools and Windows SDK. Run from the engine root with PowerShell 7.

```powershell
dotnet build tools/Benchmarks/Smoke.Clouds.Bench.cs -c Release
./tools/Benchmarks/Modularity/measure.ps1 -Label local -IncludeTools
./tools/Benchmarks/Modularity/verify-optional.ps1
./tools/Benchmarks/Modularity/verify-scene-layers.ps1 -BaselineRoot work/reference
./tools/Benchmarks/Modularity/verify-modular-capabilities.ps1
dotnet publish tools/Aot/Smoke.Physics.Aot.cs -c Release -r win-x64 --self-contained -p:TrimMode=full -o work/physics
./work/physics/Smoke.Physics.Aot.exe
dotnet publish tools/Aot/Smoke.Networking.Aot.cs -c Release -r win-x64 --self-contained -p:TrimMode=full -o work/networking
./work/networking/Smoke.Networking.Aot.exe
```

The [empty host probe](../tools/Benchmarks/Modularity/Bench.OptionalGameplay/EmptyHostProbe.cs) references the framework and assets. It checks for unexpected subsystem and save registrations, warms up for 10,000 frames, then measures 20 batches of 100,000 frames at a simulated 60 Hz. Any managed allocation on the measured thread fails the check. Compare timings on the same hardware. Shared runner timings are informational.

The [plain scene control probe](../tools/Benchmarks/Modularity/Bench.OptionalGameplay/ScenePlainProbe.cs) and [layered scene probe](../tools/Benchmarks/Modularity/Bench.OptionalGameplay/SceneLayersProbe.cs) share `Bench.OptionalGameplay.csproj` via compile-time `-p:Probe=ScenePlain|SceneLayers` selection so each Native AOT publish keeps an isolated compilation root. They verify cost-of-absence and steady-state zero allocations for `SceneLayerController` (1,024 roots across persistent, Area A and Area B with shared meshes and attached parts, plus scalability checks across growing independent populations). `verify-scene-layers.ps1` compares `ScenePlain` against `-BaselineRoot` (failing fast if `-BaselineRoot` is invalid unless `-AllowNoBaseline` is passed explicitly, checking workload comparability, requiring zero `SceneLayer` symbols in the native map, and enforcing bounded binary growth) and verifies positive `SceneLayerController` code/metadata presence in `SceneLayers`, writing a reproducible report to `work/scene-layers-bench/report.json`.

Stage transitions accept cancellation until the coordinator claims the prepared destination at the frame boundary. During commit, callbacks cannot cancel or replace that operation. If source cleanup throws after retirement, the destination remains current and the coordinator publishes one completion event. Inspect `LastFailure` for the cleanup error even after a successful transition. With the default budget policy, failed uploads leave the source intact. With explicit `EvictSourceFirst`, a failed upload after eviction leaves no current stage. Recover with `EnterDirect`.

Additional static Native AOT probes (`-p:Probe=ResidencyOnly|EquipmentOnly|IntegratedLoop`, automated via `verify-modular-capabilities.ps1`) verify opt-in trimming independence and zero steady-state allocations across `SceneResidencyController`, `StageTransitionCoordinator`, `CheckpointCoordinator`, `WorldTriggerTracker`, `WorldSequenceRunner`, `ModularEquipmentAssembly`, `EquipmentUpgradeTracker`, `EquipmentInspectionController`, `ImpactResolver`, `EncounterDirector`, and `CinematicSequencer`.

The script checks that host methods are present in the generated native map and rejects framework and asset symbols outside the small set of host infrastructure types. New optional gameplay types are checked automatically. Investigate the retention path before allowing another symbol. The initial executable measured 1,576,960 bytes on SDK 11.0.101. The 1,900,000-byte ceiling allows for toolchain variation. Review changes in the map and report before raising it. The report ranks directly attributed native method bytes by type. Inlining, generic sharing, runtime metadata and native dependencies prevent exact per-feature accounting. This check covers the empty host workload only.

## Navigation budgets

`GridNavMeshStreamer` limits resident chunks and concurrent bakes. The default ordering is nearest first with deterministic ties. Override `Priority` with a stable, allocation-free function to change it. `maxCacheEntryBytes` limits individual cached blobs and their decoded payloads. These limits do not bound the entire navigation process heap. A failed cache read falls back to baking. Inspect `CacheHits`, `CacheReadFailures`, `CacheWriteFailures` and `BakeFailures` when investigating a streaming workload.

## Public repository protections

The [administrative script](../.github/scripts/enable-public-protections.ps1) only targets calango-labs/smoke-engine on GitHub. It never changes repository visibility. Run it with PowerShell 7 and the GitHub CLI. The default invocation displays the target and setup checks without making changes.

```powershell
./.github/scripts/enable-public-protections.ps1
```

After publication, verify the workflow runs on main and run the script with `-Apply` as a repository administrator. It checks for successful GitHub Actions results, creates the [branch ruleset](../.github/main-ruleset.json) if missing, requests approval for all external fork workflows, enables private vulnerability reporting, secret scanning and push protection, and requests CodeQL default setup. Review existing rules manually. Operations are sequential and a failed request may leave earlier settings active.
