# Smoke Engine Modularity Benchmarks

## Environment

- **OS**: Microsoft Windows NT 10.0.26300.0 (X64, 16 logical CPUs)
- **SDK**: .NET `11.0.101` (Runtime `.NET 11.0.1`)
- **RID**: `win-x64`, Configuration: `Release`
- **PublishAot settings** (`Directory.Build.props`): `OptimizationPreference=Speed`, `IlcInstructionSet=x86-64-v3`, `TreatWarningsAsErrors=true`
- **Reference Commit**: `c56cc5b` (baseline) vs branch `refactor/engine-modularity` (after)

## How to Reproduce

```powershell
pwsh -File tools/Benchmarks/Modularity/measure.ps1 -Label after -IncludeTools
```

The command above writes `work/modularity/after.txt`. Git ignores this directory. The Native AOT workflow uploads `ci.txt` as the `modularity-report` artifact and keeps it for seven days.

The script publishes each Native AOT benchmark from its own C# file to keep the call graphs independent. It reads the CoreMath and physics maps from `work/modularity/publish/<label>/maps/<name>/` and runs `Bench.RuntimeMetrics.cs` on the managed runtime. `-IncludeTools` also publishes and runs the four probes in `tools/Aot`. The optional gameplay probes keep a project for scenario selection and comparisons against a separate source tree.

## Native AOT Binary Size Comparison (bytes, `win-x64`)

| Scenario | Before (B) | After (B) | Diff (B) | Var % |
|---|---:|---:|---:|---:|
| `Bench.MinimalAot` | 1,119,744 | 1,119,744 | 0 | 0.00% |
| `Bench.CoreMath` | 1,150,464 | 1,150,464 | 0 | 0.00% |
| `Bench.PhysicsEmpty` | 4,365,824 | 4,344,832 | -20,992 | -0.48% |
| `Bench.PhysicsRigidBodies` | 4,392,960 | 4,371,968 | -20,992 | -0.48% |
| `Bench.PhysicsCharacters` | 4,489,728 | 4,471,296 | -18,432 | -0.41% |
| `Bench.PhysicsVehiclesNoContacts` | 4,499,456 | 4,470,784 | -28,672 | -0.64% |
| `Bench.PhysicsVehiclesWithContacts` | 4,500,992 | 4,495,360 | -5,632 | -0.13% |
| `Bench.PhysicsFull` | 4,591,104 | 4,587,520 | -3,584 | -0.08% |
| `Smoke.Audio.Aot` | 1,415,168 | 1,415,168 | 0 | 0.00% |
| `Smoke.Physics.Aot` | 4,838,912 | 4,816,896 | -22,016 | -0.45% |
| `Smoke.Platform.Aot` | 3,098,112 | 3,098,112 | 0 | 0.00% |
| `BeaconRun` default (exe only; 1 non-PDB file) | 4,410,880 | 4,420,096 | +9,216 | +0.21% |
| `BeaconRun` minimal (`SmokeVolumetricFog=false`, `SmokeGrass=false`, `SmokeVolumetricClouds=false`) | 4,410,880 | 4,060,672 | -350,208 | -7.94% (-351.0 KiB vs default) |

## ILC Map Code-Elimination Evidence

| Scenario | Before (retained) | After (retained) |
|---|---|---|
| `Bench.PhysicsEmpty` | `VehicleContactBuffer`, `CollectVehicleContacts`, `FlushRagdollFlings`, `RagdollFlingEvent`, `CharacterController` | Only `IVehicleContactTracker` (40 B metadata) + `VehicleContactResistance` enum (96 B metadata). All vehicle contact and character controller implementations eliminated. |
| `Bench.PhysicsRigidBodies` | Same as above | Same as above — all vehicle contact, ragdoll fling, and character controller implementations eliminated. |
| `Bench.PhysicsCharacters` | `VehicleContactBuffer`, `CollectVehicleContacts`, `FlushRagdollFlings`, `RagdollFlingEvent`, `CharacterController` | `CharacterController` only (+ 40 B `IVehicleContactTracker` / 96 B `VehicleContactResistance` metadata). All vehicle contact and ragdoll fling implementations eliminated. |
| `Bench.PhysicsVehiclesNoContacts` | All vehicle contact + character types | `VehicleController` only (+ 40 B `IVehicleContactTracker` / 96 B `VehicleContactResistance` metadata). **`VehicleContactBuffer`, `VehicleContactTracker`, `RagdollFlingEvent`, and `CharacterController` are completely eliminated.** |
| `Bench.PhysicsVehiclesWithContacts` | All vehicle contact + character types | Same (expected — feature is used). |
| `Bench.PhysicsFull` | All vehicle contact + character + ragdoll types | Same (expected — all features used). |

## Runtime Construction & Simulation Metrics (`Bench.RuntimeMetrics`)

| Metric | Before | After | Diff | Var % |
|---|---:|---:|---:|---:|
| `PhysicsWorld` empty alloc (w=1) | 144,144 B | 87,352 B | -56,792 B | -39.40% |
| `PhysicsWorld` empty managed delta (w=1) | 154,614 B | 99,278 B | -55,336 B | -35.79% |
| `PhysicsWorld` empty alloc (w=4) | 165,000 B | 107,248 B | -57,752 B | -35.00% |
| `PhysicsWorld` empty managed delta (w=4) | 201,070 B | 146,086 B | -54,984 B | -27.35% |
| `RIGID_100_w1` mean / median / p95 (ms) | 0.2568 / 0.0470 / 0.4068 | 0.2318 / 0.0335 / 0.3334 | -0.0250 / -0.0135 / -0.0734 | -9.7% / -28.7% / -18.0% |
| `RIGID_100_w4` mean / median / p95 (ms) | 0.1418 / 0.0340 / 0.3392 | 0.1303 / 0.0339 / 0.2981 | -0.0115 / -0.0001 / -0.0411 | -8.1% / -0.3% / -12.1% |
| `VEHICLE_UNTRACKED_w1` mean / median (ms) | 0.2601 / 0.1125 | 0.2465 / 0.1112 | -0.0136 / -0.0013 | -5.2% / -1.2% |
| `VEHICLE_TRACKED_w1` mean / median (ms) | 0.1200 / 0.1219 | 0.1018 / 0.1119 | -0.0182 / -0.0100 | -15.2% / -8.2% |
| `FULL_w1` mean / median (ms) | 0.2773 / 0.2682 | 0.2427 / 0.2409 | -0.0346 / -0.0273 | -12.5% / -10.2% |
| `FULL_w4` mean / median (ms) | 0.2416 / 0.2545 | 0.2191 / 0.2439 | -0.0225 / -0.0106 | -9.3% / -4.2% |

BeaconRun measurements below and in the size table are historical. To measure the external consumer, follow the [sample benchmark instructions](https://github.com/calango-labs/smoke-samples/blob/main/docs/development.md).

## Vulkan Startup Timing (`BeaconRun.exe` Native AOT, `SMOKE_VULKAN_VALIDATION=1`, `SMOKE_STARTUP_TIMING=1`)

Both runs loaded the warm driver pipeline cache (`36,127,964 B`) with zero stdout/stderr/validation errors.

| Metric | Before | After | Diff | Var % |
|---|---:|---:|---:|---:|
| `app.Prepare` | 1,079.0 ms | 1,019.1 ms | -59.9 ms | -5.55% |
| `pipelines` | 574.4 ms | 469.6 ms | -104.8 ms | -18.25% |
| `firstPresent` | 1,137.3 ms | 1,091.4 ms | -45.9 ms | -4.04% |
| `firstRender` | 2.4 ms | 23.2 ms* | +20.8 ms | — |

*\*Includes one-time lazy upgrade of `VulkanShadowMapTarget` from 1×1 placeholder to 2048×2048×4 (~64 MiB) on BeaconRun's first shadow-enabled frame. Games with `ShadowsEnabled = false`, 0 spot shadow lights, or `VolumetricClouds = null` avoid ~64 MiB + ~16 MiB + ~1 MiB (~81 MiB VRAM) upfront.*

## Phase 3 Vulkan Conditional Builds & Lazy Post-Processing Verification

Both `BeaconRun.exe` variants ran 5 s with `SMOKE_VULKAN_VALIDATION=1` and `SMOKE_STARTUP_TIMING=1`, loading warm pipeline cache (`36,127,964 B`) with **zero stderr / Vulkan validation errors**:

| Variant | Exe Size (B) | Diff vs Default | `app.Prepare` | `pipelines` | `firstPresent` | `firstRender` |
|---|---:|---:|---:|---:|---:|---:|
| `BeaconRun` DEFAULT | 4,420,096 | — | 1,081.3 ms | 520.4 ms | 1,153.3 ms | 2.0 ms |
| `BeaconRun` MINIMAL (no fog/grass/clouds) | 4,060,672 | **-359,424 B (-351.0 KiB)** | 1,015.3 ms | 533.4 ms | 1,091.3 ms | 2.0 ms |

## Known Residual Costs

1. **`BufferPool.EnsureCapacityForPower` (1.5 MiB native/unmanaged reservation)** in `PhysicsWorld` constructor: experimentally confirmed required for core zero-allocation rigid-body contact batches and sleeping islands (removing it caused `StaggeredLandingsAndSleepingIslandsDoNotAllocate` to allocate 152 B and `RigidBodySteppingWithoutVehiclesAllocatesZeroBytesInSteadyState` to allocate 40 B).
2. **`CollisionFilter.VehicleResistance`** (1 byte inside the 16-byte struct, within existing padding): preserved to avoid dictionary lookups on the narrow-phase hot path.
3. **Skinned `.spv` shaders (~39.7 KiB) & monolithic Set 1 descriptor layout**: directional shadow map (~64 MiB), local shadow atlas (~16 MiB), cloud shadow map (1 MiB), SSAO/SSIL, Bloom pyramid, TAA history (~44+ MiB @ 1080p), and AutoExposure compute pipelines + 128 KiB LUT scratch are now all lazy/placeholder until enabled. Splitting Set 1 into separate descriptor sets or making skinned `.spv` shaders build-conditional remains optional future work.
4. **`Smoke.Runtime` umbrella references** (`Smoke.Assets`, `Smoke.Audio`, `Smoke.Graphics.Vulkan`): still referenced at compile time by `AudioPreferences.cs` and `AuthoredSceneViewport.cs`, though trimmable when unused. `Smoke.Assets.Authoring` is now completely separated from `Smoke.Assets` and `Smoke.Runtime`.
