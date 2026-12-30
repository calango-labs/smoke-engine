# Physical Character Animation and Recovery

All physical character animation, articulated ragdoll, active drive, pose-blending, pooling, and recovery mechanisms in Smoke Engine are **opt-in**, **anatomy-agnostic**, and **instance-owned**. The default host does not register a rig or schedule drive updates. The optional gameplay probe measures the empty host workload.

## Module placement and dependencies

| Capability | Assembly | Namespace | Optional dependencies |
| --- | --- | --- | --- |
| `ArticulatedRigDefinition`, `ArticulatedBodyRig`, `PhysicalDriveSettings`, `RootDriveSettings` | `Smoke.Physics` | `Smoke.Physics` | BepuPhysics (existing backend) |
| `RigStabilityMetrics`, `RigStabilityMonitor`, `RigOrientationQuery`, `ArticulatedRigDiagnostics` | `Smoke.Physics` | `Smoke.Physics` | None |
| `CharacterRecoverySpaceQuery`, `PhysicsWorld.ValidateCharacterRecoverySpace`, `PhysicsWorld.TryFindValidRecoverySpace` | `Smoke.Physics` | `Smoke.Physics` | None |
| `PhysicsWorld.TryApplyImpulseAtPoint`, `DriveKinematicBody`, `AddOneBodyAngularServoConstraint`, `AddOneBodyLinearServoConstraint` | `Smoke.Physics` | `Smoke.Physics` | BepuPhysics (existing backend) |
| `RagdollPoseBinder` (joint-to-body lookup, nearest physical ancestor resolution, zero-alloc calibration, per-body masked pose blending, local pose extraction) | `Smoke.Animation` | `Smoke.Animation` | None (`System.Numerics`) |
| `PoseVelocityEstimator`, `PhysicalInfluenceTrack`, `PoseMatcher` | `Smoke.Animation` | `Smoke.Animation` | None (`System.Numerics`) |
| `ArticulatedRigPool`, `PhysicalRecoveryCoordinator` | `Smoke.GameFramework` | `Smoke.Characters` | `Smoke.Physics` (existing reference) |

No cross-subsystem project references were added between `Smoke.Physics`, `Smoke.Animation`, and `Smoke.GameFramework`. Consumers compose them explicitly through `System.Numerics` transforms, `RagdollWorldPose`, and `PhysicsBodyState`.

## Key distinctions

- **Visual pose blending vs. partial ragdoll**:
  - *Visual pose blending* (`RagdollPoseBinder.BlendWorldBodyPoses`) blends evaluated model-space joint transforms with physical body poses using global and per-body weights (`PhysicalInfluenceTrack`), without changing which bodies are dynamically simulated.
  - *Partial ragdoll* (`ArticulatedBodyRig.SetDynamicBodyMask` + `DriveKinematicBodies`) runs real dynamic simulation only on the selected body bitmask (`ulong`, up to 64 bodies) while unselected bodies are **kinematic** in BepuPhysics, driven by velocity integration (`v = Δx / Δt`, `ω = rotVec(q_target · q_current⁻¹) / Δt`) so connected dynamic limbs receive consistent joint velocity coupling. Joints with two kinematic endpoints are suspended until one endpoint becomes dynamic. Making the root kinematic removes its root drives. Reapply them explicitly after returning to dynamic mode.
- **Passive ragdoll vs. Active ragdoll**:
  - *Passive ragdoll* (`enableActiveDrive: false`) creates only ball-socket, swing-limit, and twist-limit constraints—**zero** angular servo constraints are allocated in the solver.
  - *Active ragdoll* (`enableActiveDrive: true`) adds native BepuPhysics `AngularServo` constraints per joint with spring frequency (`Hz`), damping ratio, maximum angular speed (`rad/s`), per-joint drive weights, and a strict torque ceiling (`MaxTorque`, N·m). Optional root orientation/position control (`SetRootDrive`) uses explicit, bounded `OneBodyAngularServo` / `OneBodyLinearServo` constraints and is **disabled by default** so rigs respond freely to gravity.

## Coordinate spaces, units, and transform conventions

- **Units**: Metres (`float`), radians (`float`), kilograms (`float`), seconds (`float`), Newton-metres (`float`).
- **Matrix order**: `System.Numerics` row-vector order (`local * parentModel * actorWorld`). Never pass skinning palette matrices (`inverseBind * model`) to `RagdollPoseBinder` or `SkeletalHitboxSet`; always pass model-space joint transforms from `SkeletonPose.ComputeModelTransforms`.
- **Quaternions**: Shortest-arc hemisphere alignment (`q` and `-q` treated identically) is applied in `PoseVelocityEstimator`, `RagdollPoseBinder`, `PoseMatcher`, and `DriveKinematicBody`.
- **Scale and reflections**: BepuPhysics rigid bodies are unscaled rigid frames (position + unit orientation). `RagdollPoseBinder.ExtractBodyPose` orthonormalizes the local basis (preserving the capsule longitudinal `+Y` axis) when extracting body poses from scaled or sheared joint matrices; non-uniform physical scaling of rigid colliders is not represented by the physics backend.

## Update order and temporal contracts

Recommended fixed-step order (on the simulation thread):

1. Evaluate simulation animation pose (`SkeletonPose.ComputeModelTransforms`).
2. Update `PoseVelocityEstimator.Observe` on fixed steps if animation-to-ragdoll velocity transfer is needed (never mix interpolated visual frames with fixed steps).
3. Drive kinematic bodies on partial rigs (`ArticulatedBodyRig.DriveKinematicBodies`) and update active servo targets (`ArticulatedBodyRig.SetTargetPose`).
4. Apply pending localized impulses (`ArticulatedBodyRig.TryApplyImpulseAtPoint`).
5. Advance physics (`PhysicsWorld.Step(fixedDt)`).
6. Read resulting body states (`ArticulatedBodyRig.ReadBodyStates`), step influence envelopes (`PhysicalInfluenceTrack.Step`), and blend into model transforms (`RagdollPoseBinder.BlendWorldBodyPoses`).
7. On demand, evaluate stabilization (`EvaluateStability` + `RigStabilityMonitor`), orientation (`RigOrientationQuery.Evaluate`), and spatial recovery clearance (`PhysicalRecoveryCoordinator.TryPrepareRecovery`).

## Ownership, lifecycle, and pooling

- **Constraint-before-body teardown**: `ArticulatedBodyRig.Deactivate()` and `Dispose()` always remove root servos, joint servos, twist limits, swing limits, and ball sockets before removing bodies from `PhysicsWorld`.
- **Parked rigs cost zero physics world entities**: When deactivated or parked in `ArticulatedRigPool`, a rig owns **0 bodies** and **0 constraints** in `PhysicsWorld` and does not participate in broad-phase, narrow-phase, solver, or raycast/overlap queries.
- **CharacterController coexistence**: Call `PhysicalRecoveryCoordinator.EnterPhysicalControl(controller)` when handing off to ragdoll so the controller's kinematic contact proxy is disabled (`SetContactProxyEnabled(false)`). Call `TryPrepareRecovery` before `TryCommitRecoveryStart`; commit checks the original candidate again using the current controller height. Commit while the reference body is still live and the coordinator is in physical control. If clearance or ground placement changes, prepare a new plan.

## Usage examples

### 1. Create a rig, map joints, initialize from animated pose with velocity transfer

```csharp
var rigDef = new ArticulatedRigDefinition(
[
    ArticulatedBodyDescriptor.Box(new Vector3(0.3f, 0.3f, 0.25f), mass: 12f, restLocalPosition: new Vector3(0f, 0.8f, 0f)),
    ArticulatedBodyDescriptor.Capsule(radius: 0.06f, cylinderLength: 0.24f, mass: 2.5f, restLocalPosition: new Vector3(0.3f, 1.4f, 0f))
],
[
    ArticulatedJointDescriptor.BallSocket(0, 1, new Vector3(0.18f, 0.6f, 0f), new Vector3(-0.12f, 0f, 0f))
]);

var binder = new RagdollPoseBinder(skeleton, [rootJoint, limbJoint]);
binder.CalibrateBodyFramesFromLocalOffsets([Vector3.Zero, Vector3.Zero], [Quaternion.Identity, Quaternion.Identity], bodyToJoint);

binder.ReadWorldBodyPoses(modelTransforms, actorWorld, bodyToJoint, worldBodies);
velocityEstimator.Observe(worldBodies, fixedDt);

for (var i = 0; i < rigDef.BodyCount; i++)
    initialStates[i] = new PhysicsBodyState(worldBodies[i].Position, worldBodies[i].Orientation,
        velocityEstimator.LinearVelocities[i], velocityEstimator.AngularVelocities[i]);

using var rig = new ArticulatedBodyRig(world, rigDef, collisionGroupId: 100);
rig.Activate(initialStates, dynamicBodyMask: rigDef.GetSubtreeMask(1), enableActiveDrive: true);
```

### 2. Apply a localized impulse from a skeletal hit and blend partial physical pose

```csharp
if (binder.TryResolveNearestBodySlot(skeleton, hit.JointIndex, out var bodySlot, out _))
{
    rig.TryApplyImpulseAtPoint(bodySlot, consumerImpulse, hit.Position);
    influenceTrack.Trigger(bodySlot, peakWeight: 1f, attackSeconds: 0.02f, holdSeconds: 0.15f, releaseSeconds: 0.25f);
}

// Per fixed step:
rig.DriveKinematicBodies(kinematicTargets, fixedDt);
rig.SetTargetPose(targetBodyOrientations, PhysicalDriveSettings.DefaultActive);
world.Step(fixedDt);
influenceTrack.Step(fixedDt);

rig.ReadBodyStates(liveStates);
for (var i = 0; i < liveStates.Length; i++)
    liveWorldBodies[i] = new RagdollWorldPose(liveStates[i].Position, liveStates[i].Orientation);

binder.BlendWorldBodyPoses(skeleton, localPose, modelTransforms, actorWorld, bodyToJoint,
    liveWorldBodies, globalWeight: 1f, perBodyWeights: influenceTrack.Weights, affectRootJoints: false);
```

### 3. Detect stabilization, validate recovery space, and return to CharacterController

```csharp
if (stabilityMonitor.Step(rig.EvaluateStability(), fixedDt) &&
    PhysicalRecoveryCoordinator.TryPrepareRecovery(
        world, rig, referenceBodyIndex: 0, Vector3.UnitZ, Vector3.UnitY, Vector3.UnitY,
        controller, out var plan, candidateOffsets: [Vector3.Zero, new(0.4f, 0f, 0f), new(-0.4f, 0f, 0f)]))
{
    recoveryCoordinator.TryCommitRecoveryStart(controller, in plan, blendDurationSeconds: 0.35f);
}
```

## Known limitations

- `ArticulatedRigDefinition` supports tree/forest hierarchies up to 64 bodies per rig (no closed kinematic loops in the joint parent graph).
- Active drive uses solver-native relative `AngularServo` constraints; full autonomous bipedal balance/muscular locomotion is intentionally out of scope.
- Non-uniform scale and shear on animated skeletons are orthonormalized when projecting to rigid physics bodies.
