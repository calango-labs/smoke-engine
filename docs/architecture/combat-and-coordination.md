# Localized Combat, Reactions, and Agent Coordination

All combat, localized hit detection, pose reaction, and agent coordination mechanisms in Smoke Engine are **opt-in** and **instance-owned**. The empty host does not register or update these features. Use the optional gameplay probe to check allocation and trimming for that workload.

## Module placement and dependencies

| Capability | Assembly | Namespace | Optional dependencies |
| --- | --- | --- | --- |
| `SkeletalHitboxSet`, `SkeletalHitQuery`, `Hitscan.TraceLocalized`, `ProjectileFlight.StepLocalized`, `MeleeContactTracker` | `Smoke.GameFramework` | `Smoke.Combat` | None (`System.Numerics` + `IRaycastSource` / optional `IFilteredRaycastSource` & `ISphereSweepSource`) |
| `RegionIntegritySet`, `PostureMeter` | `Smoke.GameFramework` | `Smoke.Combat` | None |
| `LocalizedPoseReaction`, `InteractionSyncCoordinator`, `MotionWarper` | `Smoke.Animation` | `Smoke.Animation` | None |
| `ActivityOpportunityRegistry` (timed windows & single-use) | `Smoke.GameFramework` | `Smoke.Interaction` | None |
| `ActionReservationPool`, `ApproachReservation` | `Smoke.GameFramework` | `Smoke.AI` | None |
| `ObservationMemory.TryReceiveShared` / `TryShareObservation` | `Smoke.GameFramework` | `Smoke.Perception` | None |

No cross-subsystem project references were added between `Smoke.Animation`, `Smoke.Physics`, and `Smoke.GameFramework`. Consumers compose them explicitly using `System.Numerics.Matrix4x4` model-space joint transforms and `SimulationTime`.

## Coordinate spaces, units, and conventions

- **Units**: Metres (`float`), radians (`float`), and simulation microseconds (`SimulationTime` / `long`).
- **Matrix order**: `System.Numerics` row-vector order (`local * parentModel * actorWorld`).
- **Model vs skinning matrices**: `SkeletalHitboxSet.UpdateFromModelTransforms` requires **model-space joint transforms** (for example from `SkeletonPose.ComputeModelTransforms`), **never** skinning palette matrices (`inverseBind * model`).
- **Normals**: Unit-length outward surface normals in world space. When a ray or sweep starts inside a volume, `Distance` is `0` and `Normal` is `-unitDirection`.
- **Tie-breaking**: `SkeletalHitQuery` sorts deterministically by `(Distance, -Priority, TargetId, RegionId, VolumeId)`.
- **Scale & transform contract**: Uniform and non-uniform scales are extracted along each volume's local basis axes. Spheres use `max(sx, sy, sz)` (conservative bound under non-uniform scale); capsules scale half-segment length by `sy` (local `+Y`) and radius by `max(sx, sz)`; oriented boxes scale each half-extent by its axis scale. Shear is approximated by orthonormalizing the local basis; reflections (negative scale) are supported. Non-finite, singular, or degenerate (`<= 1e-6`) transforms mark the volume inactive without throwing.
- **Enable vs active state**: Disabling a volume immediately marks it inactive in world space. Re-enabling a volume before the next `UpdateFromModelTransforms` reactivates it only if it was validly evaluated during the most recent pose update; volumes that were disabled or had invalid transforms during the last update stay inactive until the next pose update.
- **Invalid inputs**: Non-finite or zero ray directions, negative max distances, and disabled volumes return no hit without allocating or throwing.
- **Projectile sweeps**: `ProjectileFlight.StepLocalized` with `sweepRadius > 1e-5f` and a non-empty `worldOccluderMask` sweeps a sphere of `sweepRadius` against both physics (`ISphereSweepSource`, implemented by `PhysicsWorld`) and skeletal volumes using matching sphere-center travel distances. Supplying a raycast-only `IRaycastSource` with `sweepRadius > 1e-5f` and a non-empty `worldOccluderMask` throws `NotSupportedException` before advancing the flight. Radii at or below this tolerance use the raycast path. A stationary skeletal sweep reports zero travel for every initial contact before ranking hits. `OverlapSphere` keeps its center-to-volume distance.
- **Timed opportunities**: `ActivityOpportunityRegistry` owns no implicit clock; callers using `TrySetExpiration` must call `PruneExpired(currentTime)` before querying or acquiring on each simulation step.

## Update order and temporal semantics

1. Evaluate the simulation pose (`SkeletonPose.ComputeModelTransforms`) on the simulation thread.
2. Update active `SkeletalHitboxSet` instances explicitly (`UpdateFromModelTransforms`).
3. Resolve aim (`ThirdPersonAim.ConvergeOnCrosshair`) and queries (`Hitscan.TraceLocalized`, `ProjectileFlight.StepLocalized`, `SkeletalHitQuery.SweepSphere`).
4. Apply consumer-defined rules to `RegionIntegritySet`, `Vitality`, and `PostureMeter` strictly on fixed simulation steps.
5. Advance `LocalizedPoseReaction.Step`, `ActivityOpportunityRegistry.PruneExpired`, `ActionReservationPool.PruneExpired`, and `InteractionSyncCoordinator.StepWithMarkers` using simulation time.

## Ownership and allocation contracts

- Every container (`SkeletalHitboxSet`, `RegionIntegritySet`, `MeleeContactTracker`, `LocalizedPoseReaction`, `ActionReservationPool`) allocates its fixed backing arrays at construction and performs **zero managed heap allocations** during steady-state update and query calls.
- Consumers own all gameplay rules: region IDs, damage multipliers, health coupling, vulnerability consequences, attack selection, and UI prompts remain outside the engine.

## Usage examples

### Skeletal hitboxes with localized hitscan and world occlusion

```csharp
const int RegionTorso = 1;
const int RegionHead = 2;

var hitboxes = new SkeletalHitboxSet(targetId: 500,
[
    SkeletalHitVolumeDescriptor.Capsule(1, torsoJoint, RegionTorso, Vector3.Zero, Quaternion.Identity, 0.3f, 0.3f),
    SkeletalHitVolumeDescriptor.Sphere(2, headJoint, RegionHead, Vector3.Zero, 0.22f, priority: 2)
]) { MovementProxy = targetController };

SkeletonPose.ComputeModelTransforms(skeleton, localPose, modelTransforms);
hitboxes.UpdateFromModelTransforms(modelTransforms, in targetWorldTransform);

var worldMask = CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic;
var shot = Hitscan.TraceLocalized(
    physicsWorld, muzzle, convergedAim.Direction, cameraForward, range: 30f,
    worldMask, shooter: playerController, [hitboxes], excludedTargetId: playerId,
    fallbackPhysicsMask: CollisionLayer.Character);

if (shot.Kind == LocalizedHitKind.SkeletalVolume)
{
    regions.TryApplyImpact(shot.SkeletalHit.RegionId, damage, out var delta);
    var response = posture.ApplyImpact(impulse, shot.Direction, targetForward, simTime);
    poseReaction.Trigger(new LocalizedPoseReactionSpec(
        shot.SkeletalHit.JointIndex, Vector3.UnitX, 0.4f, 0.05f, 0.25f));
}
```

Keep movement capsules out of `worldOccluderMask`. When using `fallbackPhysicsMask` with mixed skeletal and non-skeletal populations, assign `SkeletalHitboxSet.MovementProxy` (and clear it to `null` when the `CharacterController` is disposed). `PhysicsWorld` implements `IFilteredRaycastSource`, so `Hitscan.TraceLocalized` skips registered movement proxies during closest-hit selection without hiding valid fallback colliders behind them. Custom `IRaycastSource` implementations that do not implement `IFilteredRaycastSource` fall back to single-hit post-filtering.

### Agent action coordination and spaced approach

```csharp
var reservations = new ActionReservationPool(maxTargets: 8, maxReservationsPerTarget: 4);
reservations.RegisterTarget(targetId: 1, capacity: 2);

if (reservations.TryAcquire(targetId: 1, agentId: 10, simTime, durationMicroseconds: 1_500_000, out var handle))
{
    var ring = new ApproachRingQuery(targetPos, MinDistanceMeters: 2f, MaxDistanceMeters: 3.5f, AgentClearanceMeters: 1.2f);
    if (ApproachReservation.TrySelectPosition(in ring, agentPos, otherAgentPositions, out var slotPos))
    {
        // Navigate agent to slotPos; release handle on completion or interruption.
    }
}
```
