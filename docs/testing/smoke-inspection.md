# Smoke.Inspection

Structured, read-only, on-demand scene inspection for Smoke Engine (`03`). It extracts detached C# snapshots and trimming-safe UTF-8 JSON reports (`inspection.json`) describing gameplay entities, attachments, world bounds, visibility state, and the observed camera without invoking `Draw`, `Seal`, `Initialize`, or reflection over private members.

## Scope and dependency direction

- **`src/Smoke.GameFramework/Hosting/GameScene.cs`** owns the minimal read-only surface:
  - `Entity.IsValid` and value equality (`IEquatable<Entity>`, `==`, `!=`) without exposing `Owner` or internal indices.
  - `EntityPart` (`MeshName`, `Offset`, `Scale`, `LocalBounds`).
  - `GameScene.EntityCount`, `GameScene.IsSealed`, `GameScene.Contains(Entity)`, `GameScene.CopyEntities(Span<Entity>)`, `GameScene.GetPartCount(Entity)`, and `GameScene.CopyParts(Entity, Span<EntityPart>)`.
  - No mutable lists, batch indices, pointers, Vulkan handles, or per-entity strings are stored or exposed.
- **`tools/Smoke.Inspection`** owns snapshot construction, binding resolution, camera/frustum evaluation, path safety checks, and `Utf8JsonWriter` serialization.
  - Depends only on `Smoke.GameFramework` and `Smoke.Mathematics`.
  - Not referenced by `Smoke.GameFramework`, `Smoke.GameFramework.Runtime`, `Smoke.Runtime`, or shipping games.
  - Compatible with Native AOT and trimming (`IsAotCompatible=true`, no reflection serialization).
- Out of scope for v1: remote servers, write/mutation APIs, full subsystem dumps, pixel occlusion readback, and spatial validation rules.

## Coordinate space, transforms, and attachments

- **Space:** `world`
- **Handedness:** `right-handed`
- **Units:** `meters`
- **Axes:** `+X` right, `+Y` up, `-Z` forward
- **Projection convention:** `row-vector` matrices with Vulkan clip depth range `[0, 1]` (`Camera3D.CreateVulkanViewProjection` / `ViewFrustum`)
- **Supported transforms:** `GameScene` is translation-only for entities (`Entity.Position`) with per-part `Offset` and positive `Scale`. Orientation is identity; inspection does not invent rotation, arbitrary hierarchy, or missing fields.
- **Attachments:** Visual parts added via `GameScene.Attach` are reported inside the owning entity's `parts` array (`partIndex: 0` is `"primary"`, subsequent entries are `"attachment"` in insertion order). Attachments never increment `counts.totalEntities` or `counts.reportedEntities`. `counts.totalParts` counts all reported visual parts.
- **Bounds:** Each part computes its world axis-aligned box as `worldPosition + min/max(localBounds.Min * scale, localBounds.Max * scale)`. The entity's `boundsWorld` is the union of all its parts. Non-finite overflow produces `boundsWorld: null`, `boundsUnavailableReason`, and an `entity.invalid_bounds` / `entity.invalid_field` diagnostic without emitting invalid JSON.

## Entity identity and unnamed key stability

- Callers provide optional semantic IDs via `SceneInspectionRequest.Bindings` (e.g., `"ship"`, `"beacon"`).
- Normal games never need to allocate or store strings per entity inside `GameScene`.
- Unnamed entities receive local keys formatted as `entity:<ordinal>`, where `<ordinal>` is the entity's index in `GameScene.CopyEntities` (append-only creation order within that single `GameScene` instance).
  - Stable across `Seal()`, position/visibility updates, and batch regrouping for the lifetime of that `GameScene`.
  - Never derived from `GetHashCode()`, memory addresses, or mesh batch order.
- Binding errors reported with actionable `issues` entries:
  - `binding.invalid_id`: empty, whitespace-only, or untrimmed ID.
  - `binding.duplicate_id`: repeated semantic ID (first valid binding is kept).
  - `binding.duplicate_entity`: two semantic IDs pointing to the same `Entity` handle.
  - `binding.local_id_collision`: semantic ID colliding with another unnamed entity's `entity:<ordinal>` key (unnamed entity is disambiguated as `entity:<ordinal>~<suffix>`).
  - `entity.absent`: default/uninitialized `Entity` handle.
  - `entity.foreign_scene`: `Entity` belonging to a different `GameScene`.
- Query errors:
  - `query.invalid_id`: blank or untrimmed requested ID.
  - `query.duplicate_requested_id` (`warning`): repeated requested ID (deduplicated).
  - `query.unknown_id`: requested ID absent from the scene or snapshot.

## Threading, snapshot stability, and side effects

- Call `SceneInspector.Capture` or `SceneInspector.CaptureEntity` at a safe point (end of a step or frame) on the thread owning the `GameScene`.
- Captured `SceneInspectionSnapshot` instances copy all values into immutable detached arrays/objects. Subsequent mutations to `GameScene`, `Entity`, `FollowCameraController`, or disposal of `GameWindow` never affect previously captured snapshots.
- Inspecting never calls `GameScene.Seal()`, `GameScene.Initialize()`, or `GameScene.Draw()`, never advances fixed simulation steps, and never mutates the camera controller.

## Visibility semantics

Each entity reports three separate facts under `visibility`:

- `drawEnabled` (also mirrored as `visible`): the entity's CPU `Entity.Visible` flag.
- `frustumIntersection`: `"inside"`, `"partial"`, `"outside"`, or `"unknown"` (conservative test via `ViewFrustum` against Vulkan `[0, 1]` clip conventions).
  - Returns `"unknown"` when no camera is supplied, when observed viewport dimensions are missing (aspect ratio is never invented), when camera parameters are invalid, or when `boundsWorld` is unavailable.
  - Entities with `drawEnabled: false` still report their geometric `frustumIntersection`.
- `occlusion`: always `"unknown"` in v1 with an explicit `occlusionReason`. Pixel visibility is never inferred from `visible` or frustum intersection alone.

## Interoperability contract v1 and artifacts

Artifact path layout:

```text
<run>/<scenario>/<checkpoint>/inspection/inspection.json
```

`InspectionArtifactPaths.GetReportPath` enforces safe ASCII path segments (`[a-zA-Z0-9._-]`, starting with a letter or digit, max 128 chars, rejecting `.`, `..`, trailing `.`/space, separators, and Windows reserved device names).

`SceneInspectionJsonWriter` writes UTF-8 JSON (without BOM) using `Utf8JsonWriter`, invariant number formatting, finite numbers only, vectors as `[x, y, z]`, and `entities` sorted by `id` using `StringComparer.Ordinal`. `WriteToFile` and `WriteToRunDirectory` write to a sibling temp file and move atomically.

Metadata fields in `inspection.json`:

- `schemaVersion`: `1`
- `kind`: `"inspection"`
- `scenario`, `checkpoint`
- `frameIndex`, `simulationStep`, `presentedFrameIndex` (non-negative integers or `null`; never inferred from one another)
- `status`: `"passed"`, `"failed"`, `"skipped"`, or `"error"`
- `issues`: array of `{ code, severity, message, entityId, details }`
- `coordinateSpace`, `scene`, `counts`, `camera`, `entities`

## Consuming snapshots in C# (`05` spatial validator)

Consumers such as `05` read `SceneInspectionSnapshot` directly without writing or parsing JSON:

```csharp
var snapshot = SceneInspector.Capture(scene, new SceneInspectionRequest
{
    Scenario = "beacon-flight",
    Checkpoint = "approach",
    FrameIndex = 60,
    SimulationStep = 60,
    Bindings =
    [
        new("ship", ship),
        new("beacon", beacon)
    ],
    Camera = InspectionCameraInput.FromFollowCamera(camera, new InspectionViewport(1280, 720))
});

if (snapshot.TryGetEntity("ship", out var shipState) &&
    snapshot.TryGetEntity("beacon", out var beaconState) &&
    shipState?.Position is { } shipPos &&
    beaconState?.Position is { } beaconPos)
{
    var distance = Vector3.Distance(shipPos, beaconPos);
    var shipBounds = shipState.BoundsWorld;
    var inFrustum = shipState.Visibility.FrustumIntersection;
}
```

For a single-entity lookup, call `SceneInspector.CaptureEntity(scene, "ship", request)` or `snapshot.CreateFiltered(["ship"])`.

## Reproducible test commands

Run from the repository root (or the worktree root):

```powershell
# Focused inspection, scene, and modularity tests
dotnet test tests/Integration/Smoke.Platform.Tests/Smoke.Platform.Tests.csproj -c Release --filter "FullyQualifiedName~SceneInspectionTests|FullyQualifiedName~GameSceneTests|FullyQualifiedName~ArchitectureModularityTests"

# Full solution build and test suite
dotnet test smoke.slnx -c Release

# Review guidance synchronization check
python tools/review-guidance.py --check
```

## Pending integrations

- **`02` (simulation runner):** supplies explicit `frameIndex`, `simulationStep`, checkpoint timing, and run directory to `SceneInspector.Capture` and `SceneInspectionJsonWriter.WriteToRunDirectory`.
- **`04` (visual capture):** records `presentedFrameIndex` and pixel occlusion/comparison separately from `inspection.json`.
- **`05` (spatial validator):** consumes `SceneInspectionSnapshot` directly in memory to evaluate spatial assertions without modifying `GameScene`.
