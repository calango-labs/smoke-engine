# Engine verification

Three independent workflows run on pull requests, merge groups, main branch pushes, manual dispatch and a weekly schedule.

| Workflow | Required check |
| --- | --- |
| [Cross-platform build and tests](../.github/workflows/platform-tests.yml) | Platform tests passed |
| [Native AOT and runtime budgets](../.github/workflows/native-aot.yml) | Trimming, allocations and physics |
| [GitHub Actions validation](../.github/workflows/workflow-validation.yml) | Validate workflow definitions |

The matrix summary requires every platform to pass. Changes to workflow definitions, build configuration and the performance probe request review from the [code owners](../.github/CODEOWNERS). Enforce those reviews through the main branch ruleset. The jobs use GitHub-hosted machines, read-only repository contents, pinned action revisions and no deployment credentials. Dependabot checks action pins and NuGet dependencies weekly.

## Release tests

Use the .NET 11 SDK from [global.json](../global.json). The matrix covers Windows, macOS and headless Linux. Linux exercises portable code. Rendering and hardware validation still need a supported GPU and Vulkan validation layers.

```sh
dotnet restore smoke.slnx -p:NuGetAudit=true -p:NuGetAuditMode=all
dotnet build smoke.slnx -c Release --no-restore
dotnet test smoke.slnx -c Release --no-build -m:1 --logger trx --results-directory work/tests -- xUnit.ParallelizeTestCollections=false
```

Serial runs reduce interference between allocation measurements. Investigate failures before changing a budget. CI retains TRX results, the native map and the JSON report for seven days.

## Windows x64 Native AOT

Install the Visual Studio C++ build tools and Windows SDK. Run from the engine root with PowerShell 7.

```powershell
./tools/Smoke.Modularity.Bench/verify-optional.ps1
dotnet publish tools/Smoke.Physics.Aot -c Release -r win-x64 --self-contained -p:TrimMode=full -o work/physics
./work/physics/Smoke.Physics.Aot.exe
```

The [empty host probe](../tools/Smoke.Modularity.Bench/Bench.OptionalGameplay/Program.cs) references the framework and assets. It checks for unexpected subsystem and save registrations, warms up for 10,000 frames, then measures 20 batches of 100,000 frames at a simulated 60 Hz. Any managed allocation on the measured thread fails the check. Compare timings on the same hardware. Shared runner timings are informational.

The script checks that host methods are present in the generated native map and rejects symbols for the listed optional contracts. Extend that list with new optional features. The initial executable measured 1,576,960 bytes on SDK 11.0.101. The 1,900,000-byte ceiling allows for toolchain variation. Review changes in the map and report before raising it. The report ranks directly attributed native method bytes by type. Inlining, generic sharing, runtime metadata and native dependencies prevent exact per-feature accounting. This check covers the empty host workload only.

## Navigation budgets

`GridNavMeshStreamer` limits resident chunks and concurrent bakes. The default ordering is nearest first with deterministic ties. Override `Priority` with a stable, allocation-free function to change it. `maxCacheEntryBytes` limits individual cached blobs and their decoded payloads. These limits do not bound the entire navigation process heap. A failed cache read falls back to baking. Inspect `CacheHits`, `CacheReadFailures`, `CacheWriteFailures` and `BakeFailures` when investigating a streaming workload.

## Public repository protections

The [administrative script](../tools/enable-public-protections.ps1) only targets calango-labs/smoke-engine on GitHub. It never changes repository visibility. Run it with PowerShell 7 and the GitHub CLI. The default invocation displays the target and required checks without making changes.

```powershell
./tools/enable-public-protections.ps1
```

After publication, verify the workflow runs on main and run the script with `-Apply` as a repository administrator. It checks for successful GitHub Actions results, creates the [branch ruleset](../.github/main-ruleset.json) if missing, requests approval for all external fork workflows, enables private vulnerability reporting, secret scanning and push protection, and requests CodeQL default setup. Review existing rules manually. Operations are sequential and a failed request may leave earlier settings active.
