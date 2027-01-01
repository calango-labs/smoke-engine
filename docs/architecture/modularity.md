# Smoke Engine Modularity Architecture

## Principles

Smoke is a modular, editor-free **3D-only** C# engine designed around **"you only pay for what you use"** across binary size, managed memory, native/GPU memory, CPU step/frame time, startup time, and threads.

- **3D-only scope**: 2D primitives exist exclusively for UI, HUDs, menus, text, icons, textures, screen coordinates, and post-processing.
- **No container/plugin overhead**: Use explicit object composition, narrow internal extension contracts, lazy optional state, and direct Native AOT-friendly call graphs.
- **Zero-cost optional paths**: Unused optional features should allocate no feature-specific buffers, run no per-step or per-contact loops, compile no unnecessary GPU pipelines, and remain trimmable by Native AOT whenever the call graph does not reach them.

## Module Dependency Graph

```mermaid
flowchart TD
    Ext[Smoke.Extensions]
    Diag[Smoke.Diagnostics]
    Core[Smoke.Core] --> Ext
    Math[Smoke.Mathematics] --> Core
    Plat[Smoke.Platform] --> Ext
    PlatWin[Smoke.Platform.Windows] --> Plat
    PlatSdl[Smoke.Platform.Sdl] --> Plat
    Anim[Smoke.Animation] --> Core
    Anim --> Ext
    Audio[Smoke.Audio] --> Core
    Audio --> Math
    Nav[Smoke.Navigation] --> Math
    Net[Smoke.Networking] --> Core
    Phys[Smoke.Physics] --> Core
    Phys --> Math
    GfxAbs[Smoke.Graphics.Abstractions] --> Math
    Assets[Smoke.Assets] --> Anim
    Assets --> Core
    Assets --> GfxAbs
    AssetsAuth[Smoke.Assets.Authoring] --> Assets
    AssetsAuth --> Anim
    AssetsAuth --> Core
    AssetsAuth --> GfxAbs
    GfxVk[Smoke.Graphics.Vulkan] --> GfxAbs
    GfxVk --> Math
    GfxVk --> Plat
    GF[Smoke.GameFramework] --> Core
    GF --> Math
    GF --> GfxAbs
    GF --> Nav
    GF --> Phys
    RT[Smoke.Runtime] --> Assets
    RT --> Audio
    RT --> Core
    RT --> GfxVk
    RT --> PlatWin
    RT --> PlatSdl
    Smoke[Smoke] --> GF
    Smoke --> RT
    Beacon[External consumer: smoke-samples] --> Smoke
```

## Before vs After Internal Coupling

```mermaid
flowchart LR
    subgraph Before
        PW1[PhysicsWorld] -->|owns dicts & worker lists| VCB1[VehicleContactBuffer]
        PW1 -->|owns| RF1[RagdollFlingEvent list]
        PW1 -->|calls every manifold| CVC1[CollectVehicleContacts]
        PW1 -->|unconditional| CC1[CharacterController proxy dict]
        RT1[SmokeRuntime.RunMainLoop] -->|direct type check| VK1[VulkanViewportRenderer]
        Asset1[StaticModelAsset.Load] -->|private ReadCooked| GLB1[GlbMeshImporter]
        VkInit1[VulkanScenePipelines.Create] -->|eager| Sk1[7 Skinned + Sky + Debug + HiZ/Culler]
    end
    subgraph After
        PW2[PhysicsWorld] -->|nullable field| IVCT[IVehicleContactTracker]
        VC2[VehicleController] -.EnableContactTracking.-> VCT2[VehicleContactTracker]
        VCT2 -.implements.-> IVCT
        VCT2 --> VCB2[VehicleContactBuffer & RagdollFlingEvent]
        PW2 -->|lazy when used| CC2[CharacterContacts / Constraints / Triggers / Breakables]
        RT2[SmokeRuntime.RunMainLoop] -->|interface check| PCD[IPipelineCacheDiagnostics]
        VK2[VulkanViewportRenderer] -.implements.-> PCD
        Asset2[StaticModelAsset.LoadCooked] -->|cooked-only path| SM2[.smasset reader]
        Asset3[SkinnedModelAsset.LoadCooked] -->|cooked-only path| SM3[.smchar reader]
        VkInit2[VulkanScenePipelines.Create] -->|on demand| Sk2[Skinned / Sky / Debug / HiZ / Culler]
    end
```

## Subsystem Responsibilities & Boundaries

Enforced by `tests/Integration/Smoke.Platform.Tests/ArchitectureModularityTests.cs`:

- **No circular dependencies** across `src/*.csproj`.
- **No engine → sample/test references**.
- **`Smoke.GameFramework`** stays portable: no references to `Smoke.Graphics.Vulkan`, `Smoke.Platform.Windows`, `Smoke.Platform.Sdl`, `Smoke.Runtime`, or `Smoke`.
- **Core subsystems** (`Smoke.Core`, `Smoke.Mathematics`, `Smoke.Physics`, `Smoke.Audio`, `Smoke.Animation`, `Smoke.Navigation`, `Smoke.Networking`) stay free of graphics and platform backends.

## Adding an Optional Feature Without Native AOT Retention

1. **Keep the core type blind to the concrete extension.** Hold a nullable internal interface or state reference (`internal IVehicleContactTracker? _vehicleContactTracker`) rather than constructing or calling the concrete optional class from the core loop.
2. **Attach from the feature constructor/entry point.** Only callers that invoke `VehicleController.EnableContactTracking()` root the concrete implementation (`VehicleContactTracker`). Vehicles that do not call it pay zero runtime and zero Native AOT cost for contact tracking.
3. **Avoid generic virtual methods on internal extension interfaces.** Dispatch concrete types explicitly (e.g., `CollectConvex` / `CollectNonconvex` with `Unsafe.As`) so Native AOT generates compact, non-generic devirtualizable calls.
4. **Detach on removal of the last consumer.** When `Untrack` removes the last consumer, reset the core field to `null` so buffers are reclaimable and per-step/per-contact checks return to a single null check.
5. **Maintain cheap presence counters for filter-driven paths.** `_vehicleBodyCount` and `_triggerColliderCount` guard lateral scraping and trigger callbacks so worlds without vehicles or triggers skip those branches completely.
6. **Defer optional GPU pipelines and targets.** In `Smoke.Graphics.Vulkan`, create skinned, sky, debug-draw, Hi-Z, and GPU-culler pipelines only when the corresponding feature is active; start directional shadow map, local shadow atlas, and volumetric cloud shadow map as 1×1 placeholders and upgrade strictly before `vkBeginCommandBuffer` when enabled; avoid blocking static depth pre-pass on unused skinned pipelines.
7. **Provide cooked-only asset entry points.** Offline GLB import and cooking tools live in `Smoke.Assets.Authoring` (`StaticModelAuthoring.LoadGlb`, `AnimationPackAuthoring.LoadGlb`, `GlbMeshImporter`, `SceneAssetCooker`, `SceneBuilder`, `SkinnedMeshFitter`, `SkinnedMeshMerge`, `MeshVertexCacheOptimizer`). `Smoke.Assets` and `Smoke.Runtime` never reference `Smoke.Assets.Authoring`, enforced by `ArchitectureModularityTests`. Games load cooked `.smasset`, `.smchar` and `.smanim` files. The `smoke model cook`, `smoke character cook` and `smoke animation cook` commands write them from GLB files.
8. **Make optional Vulkan shader modules build-conditional.** `SmokeVolumetricFog=false`, `SmokeVolumetricClouds=false`, and `SmokeGrass=false` omit their C# pass files, partial hooks, and embedded `.spv` shaders as one unit (saving ~351 KiB in Native AOT `BeaconRun.exe`). `SmokeLakeWater=false` omits the `LakeWater` material shader the same way. Games that use the NuGet package set the same properties, which remove the features when the game is trimmed or published with Native AOT.

## Lifecycle & Thread-Ownership Rules

- `VehicleController.Dispose()` calls `PhysicsWorld.TryRemoveBody(...)`, making disposal safe and idempotent even after `PhysicsWorld.Dispose()` or direct `PhysicsWorld.RemoveBody(...)` (matching `CharacterController.Dispose()`).
- `PhysicsWorld.Dispose()` clears optional dictionaries, arrays, trigger counters, breakable constraint entries, and detaches `_vehicleContactTracker`.
- Vulkan resources are created and destroyed strictly on the rendering thread; lazy pipeline helpers (`EnsureSkinnedPipelines`, `EnsureSkyPipeline`, `EnsureDebugDrawPipelines`, `EnsureHiZAndGpuCuller`) guard on `_device.Handle != 0` and clean up on swapchain recreation and disposal.

### Loading source models in tools

Reference `Smoke.Assets.Authoring` in tools that import GLB files. Use `StaticModelAuthoring.LoadStaticModelCompressed(path)` for cached compression. The first load rebuilds entries created with the previous single-file cache key.

For scenes that mix GLB and cooked models, pass the authoring loader to either projection API.

```csharp
var projection = document.Project(StaticModelAuthoring.Load);
var batches = SceneBatchProjection.Create(document, StaticModelAuthoring.Load);
```

Games using only cooked models can call `document.Project()` and `SceneBatchProjection.Create(document)` with just `Smoke.Assets`.
