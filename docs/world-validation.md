# Automated 3D World Validation (`smoke world validate`)

`smoke world validate` runs headless, deterministic structural, spatial, physics, and navigation validation on 3D worlds before running the game. It accepts single-region `.glb` files, multi-region `world_index.glb` files, and cooked `world.smworld.json` outputs, without requiring Vulkan, a GPU, a window, or an audio device.

## CLI Usage

```sh
dotnet run --project tools/Smoke.Cli -c Release -- world \
  validate <world.glb|world_index.glb|world.smworld.json> \
  [--report <validation.json>] \
  [--groups <all|structure,spatial,physics,navigation>] \
  [--no-structure] [--no-spatial] [--no-physics] [--no-navigation] \
  [--config <rules.json>] \
  [--require-ids] \
  [--warnings-as-errors] \
  [--max-diagnostics <256>] \
  [--max-search-nodes <2048>] \
  [--max-waypoints <256>] \
  [--nav-tolerance <1.5>]
```

### Options

| Option | Default | Purpose |
| --- | --- | --- |
| `--report <path>` (`--out <path>`) | stdout only | Writes the deterministic JSON report to `<path>` in addition to printing it. |
| `--groups <list>` | `all` | Comma-separated list of groups to run: `all`, `structure`, `spatial`, `physics`, `navigation`. |
| `--no-structure`, `--no-spatial`, `--no-physics`, `--no-navigation` | enabled | Disables an individual validation group. Disabled subsystems allocate zero state and do no work. |
| `--config <rules.json>` | built-in defaults | Consumer-supplied JSON rules for placements, character volumes, interactions, overlaps, scale/dimension bounds, navigation routes, filters, and required region connections. |
| `--require-ids` | `false` | Requires every world node/entity to declare a `semanticId`. |
| `--warnings-as-errors` | `false` | Fails validation (exit code `1`) when any warning is emitted. |
| `--max-diagnostics <N>` | `256` | Caps the emitted `diagnostics` array and sets `summary.truncated = true` when exceeded. |
| `--max-search-nodes <N>` | `2048` | Overrides `NavMeshQuery.MaxSearchNodes` for navigation queries (`0` for unbounded). |
| `--max-waypoints <N>` | `256` | Overrides maximum waypoint buffer capacity for navigation queries. |
| `--nav-tolerance <m>` | `1.5` | Overrides NavMesh projection tolerance in metres. |

## Exit Codes

| Code | Meaning |
| --- | --- |
| `0` | Validation passed (`passed` or `passed_with_warnings` without `--warnings-as-errors`). |
| `1` | Validation failed (`failed` or `inconclusive` — errors found, warnings treated as errors, or a required check could not conclude). |
| `2` | Invalid CLI arguments, unknown option, invalid config file, or missing/unsupported input file. |
| `3` | Unexpected operational/infrastructure failure or cancellation. |

## Validation Groups & Optional Cost Isolation

- **`structure`**: Reuses `GlbWorldPipeline.InspectAndValidate` for `.glb` / `world_index.glb` inputs (container integrity, external URIs, duplicate semantic/region/portal IDs, invalid/non-finite/zero-scale transforms, degenerate geometry, unresolved cross-region references) and validates cooked `.smworld.json` manifest/region/asset consistency and bounds. Does not initialize `PhysicsWorld` or `NavMeshWorld`.
- **`spatial`**: Evaluates consumer-configured geometric/metadata rules through `Smoke.Inspection.SpatialValidation` (explicit forbidden overlaps with exclusions, scale bounds, dimension bounds, opening clearances, duplicate candidates). Does not initialize `PhysicsWorld` or `NavMeshWorld`.
- **`physics`**: Lazily constructs `PhysicsWorld` only for regions targeted by placement or interaction rules, checking point-inside-collider, character capsule/sphere volumes (`SpawnCapsule`, `SpawnSphere`), ground support (`GroundSupport`), and interaction reach/line-of-sight (`InteractionReach`). All physics worlds are disposed on completion or cancellation.
- **`navigation`**: Lazily builds `NavMeshWorld` only when navigation is enabled and projections, declared routes, required region connections, or declared cross-region portals exist. Uses `NavigationInspectionProvider.QueryRoute` (`NavMeshQuery.PlanPath`) to distinguish projection failures (`SPATIAL_PROJECTION_FAILED`), unreachable/disconnected routes (`SPATIAL_UNREACHABLE`, `NAV_REGION_DISCONNECTED`), and resource-limited inconclusive queries (`NAV_QUERY_INCONCLUSIVE`).

## Consumer Rule Configuration (`rules.json`)

The engine never hardcodes gameplay names (such as `PlayerSpawn`, `BossRoom`, or `QuestTarget`). Consumers bind their own semantic IDs, roles, character volumes, tolerances, and connectivity rules in JSON:

```json
{
  "schemaVersion": 1,
  "structure": {
    "requireSemanticIds": true,
    "maxWorldExtentMeters": 500
  },
  "spatial": {
    "placements": [
      {
        "id": "entry_clearance",
        "semanticId": "courtyard.spawn",
        "capsuleRadius": 0.4,
        "capsuleHeight": 1.8,
        "requireGroundSupport": true,
        "groundGapLimit": 0.15,
        "groundBurialLimit": 0.15
      }
    ],
    "interactions": [
      {
        "id": "console_reach",
        "targetSemanticId": "courtyard.console",
        "actorOffset": [0.0, 0.0, 1.0],
        "maxReach": 2.0,
        "checkLineOfSight": true
      }
    ],
    "forbiddenOverlaps": [
      {
        "firstRole": "obstacle",
        "secondRole": "interactable",
        "tolerance": 0.01
      }
    ],
    "scaleBounds": {
      "minScale": 0.1,
      "maxScale": 25.0
    }
  },
  "navigation": {
    "projectionTolerance": 1.5,
    "maxSearchNodes": 2048,
    "verifyDeclaredPortals": true,
    "filters": {
      "avoid_hazards": {
        "includeFlags": ["all"],
        "excludeFlags": ["hazard"]
      }
    },
    "projections": [
      { "semanticId": "courtyard.spawn" }
    ],
    "routes": [
      {
        "id": "spawn_to_exit",
        "fromSemanticId": "courtyard.spawn",
        "toSemanticId": "gallery.exit"
      }
    ],
    "regionConnections": [
      {
        "id": "courtyard_rampway",
        "fromRegionId": "courtyard",
        "toRegionId": "rampway",
        "bidirectional": true
      }
    ]
  }
}
```

## Mesh colliders and surface tags

A node with `collision: true` cooks to an oriented box. Two more node extras change that:

| Extra | Value | Effect |
| --- | --- | --- |
| `meshCollider` | `true` | Collides with the mesh triangles instead of its box, for banked turns, loops and tunnels. Faces are one-sided, like rendered faces. |
| `surfaceTag` | whole number, 0 to 4294967295 | Reported as `PhysicsRayHit.SurfaceTag` and `VehicleWheelState.SurfaceTag`. The game defines the meaning. Split a track into one mesh per surface. |

`GlbWorldMappingProfile` renames both keys. The box heuristics for spawn and collider overlaps skip mesh colliders.

## CI Integration Example (GitHub Actions)

```yaml
- name: Validate 3D world (headless)
  run: |
    dotnet run --project tools/Smoke.Cli -c Release -- world \
      validate assets/world/world_index.glb \
      --config assets/world/validation.rules.json \
      --report work/world-validation.json \
      --require-ids \
      --warnings-as-errors

- name: Upload world validation report
  if: always()
  uses: actions/upload-artifact@v4
  with:
    name: world-validation-report
    path: work/world-validation.json
```
