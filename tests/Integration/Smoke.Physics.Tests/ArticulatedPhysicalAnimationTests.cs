using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class PhysicalAnimationPhysicsAllocations { }

public sealed class ArticulatedPhysicalAnimationTests
{
    [Fact]
    public void KinematicRigBodiesRemainQueryableWithoutBecomingCharacterProxies()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        using var controller = new CharacterController(world,
            new CharacterControllerSettings { EnableCharacterContacts = true }, new Vector3(5, 0, 0));
        using var rig = new ArticulatedBodyRig(world, CreateSingleBodyRig(), 71);
        rig.ActivateAtRestPose(Vector3.Zero, Quaternion.Identity, dynamicBodyMask: 0);
        Assert.True(rig.TryGetBodyId(0, out var id));
        Assert.True(world.Raycast(Vector3.UnitZ, -Vector3.UnitZ, 2, CollisionLayer.Ragdoll, controller, out var ray));
        Assert.False(ray.IsCharacter);
        Assert.Equal(id, ray.Body);
        Assert.True(world.SweepSphere(Vector3.UnitZ, 0.1f, -Vector3.UnitZ, CollisionLayer.Ragdoll, null, out PhysicsRayHit sweep));
        Assert.False(sweep.IsCharacter);
        Assert.Equal(id, sweep.Body);
    }

    [Fact]
    public void FullyKinematicPairReleasesAndRestoresJointConstraints()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        using var rig = new ArticulatedBodyRig(world, CreateTwoBodyRig(), 72);
        rig.ActivateAtRestPose(Vector3.Zero, Quaternion.Identity, enableActiveDrive: true);
        var initial = rig.ActiveConstraintCount;
        rig.SetTargetPose([Quaternion.Identity, Quaternion.Identity], PhysicalDriveSettings.DefaultActive);
        rig.SetRootDrive(0, Vector3.UnitY, Quaternion.Identity,
            new RootDriveSettings(EnableOrientationDrive: true, MaxTorque: 10f));
        Assert.Equal(initial + 1, rig.ActiveConstraintCount);
        rig.SetDynamicBodyMask(0);
        Assert.Equal(0, rig.ActiveConstraintCount);
        rig.SetDynamicBodyMask(2);
        Assert.Equal(initial, rig.ActiveConstraintCount);
        Assert.Equal(1, rig.ActiveServoCount);
        rig.SetDynamicBodyMask(1);
        rig.SetDynamicBodyMask(2);
        rig.SetTargetPose([Quaternion.Identity, Quaternion.Identity], PhysicalDriveSettings.DefaultActive);
        world.Step(1f / 60f);
        rig.Deactivate();
    }

    private static ArticulatedRigDefinition CreateSingleBodyRig(float mass = 5f) =>
        new(
            [ArticulatedBodyDescriptor.Box(new Vector3(0.4f, 0.4f, 0.4f), mass, Vector3.Zero)],
            []);

    private static ArticulatedRigDefinition CreateTwoBodyRig() =>
        new(
            [
                ArticulatedBodyDescriptor.Box(new Vector3(0.4f, 0.4f, 0.4f), 10f, new Vector3(0f, 1.0f, 0f)),
                ArticulatedBodyDescriptor.Capsule(0.08f, 0.4f, 2f, new Vector3(0f, 1.5f, 0f))
            ],
            [
                ArticulatedJointDescriptor.BallSocket(
                    parentBodyIndex: 0,
                    childBodyIndex: 1,
                    localOffsetA: new Vector3(0f, 0.25f, 0f),
                    localOffsetB: new Vector3(0f, -0.25f, 0f),
                    maxSwingAngleRadians: 1.2f,
                    minTwistAngleRadians: -0.6f,
                    maxTwistAngleRadians: 0.6f)
            ]);

    private static ArticulatedRigDefinition CreateFourBodyChainRig() =>
        new(
            [
                ArticulatedBodyDescriptor.Box(new Vector3(0.35f, 0.3f, 0.25f), 12f, new Vector3(0f, 1.0f, 0f)),
                ArticulatedBodyDescriptor.Capsule(0.08f, 0.3f, 4f, new Vector3(0f, 1.45f, 0f)),
                ArticulatedBodyDescriptor.Capsule(0.06f, 0.3f, 2f, new Vector3(0f, 1.85f, 0f)),
                ArticulatedBodyDescriptor.Sphere(0.1f, 1.2f, new Vector3(0f, 2.2f, 0f))
            ],
            [
                ArticulatedJointDescriptor.BallSocket(0, 1, new Vector3(0f, 0.2f, 0f), new Vector3(0f, -0.25f, 0f), 1.0f, -0.5f, 0.5f),
                ArticulatedJointDescriptor.BallSocket(1, 2, new Vector3(0f, 0.2f, 0f), new Vector3(0f, -0.2f, 0f), 1.1f, -0.5f, 0.5f),
                ArticulatedJointDescriptor.BallSocket(2, 3, new Vector3(0f, 0.2f, 0f), new Vector3(0f, -0.15f, 0f), 0.9f, -0.5f, 0.5f)
            ]);

    private static ArticulatedRigDefinition CreateBranchedCreatureRig() =>
        new(
            [
                // 0: core
                ArticulatedBodyDescriptor.Box(new Vector3(0.4f, 0.3f, 0.5f), 14f, new Vector3(0f, 1.0f, 0f)),
                // 1 -> 2: left appendage
                ArticulatedBodyDescriptor.Capsule(0.06f, 0.3f, 2.5f, new Vector3(0.35f, 1.0f, 0f)),
                ArticulatedBodyDescriptor.Capsule(0.05f, 0.28f, 1.5f, new Vector3(0.35f, 0.6f, 0f)),
                // 3 -> 4: right appendage
                ArticulatedBodyDescriptor.Capsule(0.06f, 0.3f, 2.5f, new Vector3(-0.35f, 1.0f, 0f)),
                ArticulatedBodyDescriptor.Capsule(0.05f, 0.28f, 1.5f, new Vector3(-0.35f, 0.6f, 0f))
            ],
            [
                ArticulatedJointDescriptor.BallSocket(0, 1, new Vector3(0.25f, 0f, 0f), new Vector3(-0.1f, 0f, 0f), 1.3f, -0.7f, 0.7f),
                ArticulatedJointDescriptor.BallSocket(1, 2, new Vector3(0f, -0.2f, 0f), new Vector3(0f, 0.2f, 0f), 1.1f, -0.4f, 0.4f),
                ArticulatedJointDescriptor.BallSocket(0, 3, new Vector3(-0.25f, 0f, 0f), new Vector3(0.1f, 0f, 0f), 1.3f, -0.7f, 0.7f),
                ArticulatedJointDescriptor.BallSocket(3, 4, new Vector3(0f, -0.2f, 0f), new Vector3(0f, 0.2f, 0f), 1.1f, -0.4f, 0.4f)
            ]);

    [Fact]
    public void DefinitionHierarchySubtreeAndDistanceQueriesWorkForBranchedRigs()
    {
        var def = CreateBranchedCreatureRig();
        Assert.Equal(-1, def.GetParentBody(0));
        Assert.Equal(0, def.GetParentBody(1));
        Assert.Equal(1, def.GetParentBody(2));
        Assert.Equal(0, def.GetParentBody(3));
        Assert.Equal(3, def.GetParentBody(4));

        Assert.Equal((1ul << 1) | (1ul << 2), def.GetSubtreeMask(1));
        Assert.Equal((1ul << 3) | (1ul << 4), def.GetSubtreeMask(3));
        Assert.Equal(def.AllBodiesMask, def.GetSubtreeMask(0));

        Assert.Equal(0, def.GetJointDistance(2, 2));
        Assert.Equal(1, def.GetJointDistance(1, 2));
        Assert.Equal(2, def.GetJointDistance(0, 2));
        Assert.Equal(4, def.GetJointDistance(2, 4));

        Span<int> neighbors = stackalloc int[8];
        var count = def.GetConnectedBodies(0, neighbors);
        Assert.Equal(2, count);
        Assert.Contains(1, neighbors[..count].ToArray());
        Assert.Contains(3, neighbors[..count].ToArray());
    }

    [Fact]
    public void LocalizedImpulsesApplyExactLinearAndAngularResponseAndValidateEdgeCases()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        var def = CreateSingleBodyRig(mass: 5f);
        using var rigA = new ArticulatedBodyRig(world, def, collisionGroupId: 1);
        using var rigB = new ArticulatedBodyRig(world, def, collisionGroupId: 2);

        // Inactive rig rejects impulses cleanly.
        Assert.False(rigA.TryApplyLinearImpulse(0, new Vector3(10f, 0f, 0f)));
        Assert.False(rigA.TryApplyImpulseAtPoint(0, new Vector3(10f, 0f, 0f), Vector3.Zero));

        rigA.ActivateAtRestPose(new Vector3(0f, 2f, 0f), Quaternion.Identity);
        rigB.ActivateAtRestPose(new Vector3(10f, 2f, 0f), Quaternion.Identity);

        // Put rigB to sleep to verify impulse on rigA does not wake unrelated rigB.
        Assert.True(rigB.TryGetBodyId(0, out var bodyB));
        world.PutBodyToSleep(bodyB);
        Assert.False(world.IsBodyAwake(bodyB));

        // Invalid & zero impulses return false without mutating velocity.
        Assert.False(rigA.TryApplyLinearImpulse(0, Vector3.Zero));
        Assert.False(rigA.TryApplyLinearImpulse(0, new Vector3(float.NaN, 0f, 0f)));
        Assert.False(rigA.TryApplyImpulseAtPoint(0, new Vector3(10f, 0f, 0f), new Vector3(float.PositiveInfinity, 0f, 0f)));
        Assert.False(rigA.TryApplyImpulseAtPoint(5, new Vector3(10f, 0f, 0f), Vector3.Zero));
        Assert.Equal(Vector3.Zero, rigA.GetBodyState(0).LinearVelocity);

        // Impulse through center of mass: deltaV = J / m = (10, 0, 0) / 5 = (2, 0, 0), angular velocity = 0.
        Assert.True(rigA.TryApplyImpulseAtPoint(0, new Vector3(10f, 0f, 0f), new Vector3(0f, 2f, 0f)));
        var stateAfterCom = rigA.GetBodyState(0);
        Assert.Equal(2f, stateAfterCom.LinearVelocity.X, precision: 3);
        Assert.True(stateAfterCom.AngularVelocity.Length() < 1e-4f);
        Assert.False(world.IsBodyAwake(bodyB));

        // Off-center impulse above COM (+Y offset = (0, 0.2, 0)) along +X produces torque r x J = (0, 0.2, 0) x (5, 0, 0) = (0, 0, -1).
        Assert.True(rigA.TryApplyImpulseAtPoint(0, new Vector3(5f, 0f, 0f), new Vector3(0f, 2.2f, 0f)));
        var stateAfterOffset = rigA.GetBodyState(0);
        Assert.Equal(3f, stateAfterOffset.LinearVelocity.X, precision: 3);
        Assert.True(stateAfterOffset.AngularVelocity.Z < -0.1f, $"Expected negative Z spin, got {stateAfterOffset.AngularVelocity}");

        // Kinematic body rejects impulses cleanly.
        rigA.SetDynamicBodyMask(0ul, preserveVelocities: false);
        Assert.False(rigA.TryApplyImpulseAtPoint(0, new Vector3(20f, 0f, 0f), new Vector3(0f, 2f, 0f)));
        Assert.Equal(Vector3.Zero, rigA.GetBodyState(0).LinearVelocity);
    }

    [Fact]
    public void PartialRagdollDrivesKinematicBodiesSmoothlyWhileSimulatingDynamicSubtree()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        var def = CreateBranchedCreatureRig();
        using var rig = new ArticulatedBodyRig(world, def, collisionGroupId: 10);

        // Only left appendage (bodies 1 & 2) is dynamic; core (0) and right appendage (3 & 4) are kinematic!
        var leftMask = def.GetSubtreeMask(1);
        rig.ActivateAtRestPose(Vector3.Zero, Quaternion.Identity, dynamicBodyMask: leftMask, enableActiveDrive: false);

        Assert.Equal(0, rig.ActiveServoCount);
        Assert.True(rig.TryGetBodyId(0, out var coreId) && world.IsBodyKinematic(coreId));
        Assert.True(rig.TryGetBodyId(1, out var leftUpperId) && !world.IsBodyKinematic(leftUpperId));
        Assert.True(rig.TryGetBodyId(2, out var leftLowerId) && !world.IsBodyKinematic(leftLowerId));
        Assert.True(rig.TryGetBodyId(3, out var rightUpperId) && world.IsBodyKinematic(rightUpperId));

        // Apply localized impulse to dynamic left appendage.
        Assert.True(rig.TryApplyImpulseAtPoint(2, new Vector3(0f, 0f, 12f), rig.GetBodyState(2).Position));

        const float dt = 1f / 60f;
        Span<PhysicsBodyState> targets = stackalloc PhysicsBodyState[def.BodyCount];
        for (var step = 1; step <= 30; step++)
        {
            var yaw = step * 0.02f;
            var rootRot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
            var rootPos = new Vector3(step * 0.03f, 0f, 0f);
            for (var i = 0; i < def.BodyCount; i++)
            {
                var spec = def.Bodies[i];
                targets[i] = new PhysicsBodyState(
                    rootPos + Vector3.Transform(spec.RestLocalPosition, rootRot),
                    Quaternion.Normalize(rootRot * spec.RestLocalOrientation),
                    Vector3.Zero,
                    Vector3.Zero);
            }

            rig.DriveKinematicBodies(targets, dt);
            world.Step(dt);
        }

        // Kinematic core and right appendage must track their animated targets accurately.
        var finalCore = rig.GetBodyState(0);
        Assert.True(Vector3.Distance(finalCore.Position, targets[0].Position) < 0.01f,
            $"Kinematic core drifted: {finalCore.Position} vs {targets[0].Position}");
        Assert.True(MathF.Abs(Quaternion.Dot(finalCore.Orientation, targets[0].Orientation)) > 0.999f);

        var finalRight = rig.GetBodyState(4);
        Assert.True(Vector3.Distance(finalRight.Position, targets[4].Position) < 0.01f);

        // Dynamic left appendage reacted physically (deviated from rigid animated target) while staying attached to the moving core!
        var finalLeftTip = rig.GetBodyState(2);
        var deviationFromAnimated = Vector3.Distance(finalLeftTip.Position, targets[2].Position);
        Assert.True(deviationFromAnimated > 0.05f, $"Expected dynamic limb physical deviation from animated target, got {deviationFromAnimated}m");
        var distFromCore = Vector3.Distance(finalLeftTip.Position, finalCore.Position);
        Assert.True(distFromCore < 1.2f, $"Dynamic limb stretched away from kinematic parent: {distFromCore}m");

        // Switch dynamically to full ragdoll in place without recreating rig.
        rig.SetDynamicBodyMask(def.AllBodiesMask, preserveVelocities: true);
        Assert.False(world.IsBodyKinematic(coreId));
        Assert.False(world.IsBodyKinematic(rightUpperId));
    }

    [Fact]
    public void ActiveRagdollConvergesToTargetOrientationDeflectsOnImpactAndDeactivatesCleanly()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        var def = CreateTwoBodyRig();
        using var activeRig = new ArticulatedBodyRig(world, def, collisionGroupId: 20);
        using var passiveRig = new ArticulatedBodyRig(world, def, collisionGroupId: 21);

        // Keep root body (0) kinematic and child body (1) dynamic so we cleanly test joint angular servo tracking vs gravity.
        ulong childOnlyDynamic = 1ul << 1;
        activeRig.ActivateAtRestPose(new Vector3(-2f, 0f, 0f), Quaternion.Identity, dynamicBodyMask: childOnlyDynamic, enableActiveDrive: true);
        passiveRig.ActivateAtRestPose(new Vector3(2f, 0f, 0f), Quaternion.Identity, dynamicBodyMask: childOnlyDynamic, enableActiveDrive: false);

        Assert.Equal(1, activeRig.ActiveServoCount);
        Assert.Equal(0, passiveRig.ActiveServoCount);

        var targetChildRot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.55f);
        Quaternion[] targetPose = [Quaternion.Identity, targetChildRot];
        var drive = new PhysicalDriveSettings(SpringFrequency: 14f, DampingRatio: 0.9f, MaxTorque: 80f, MaxAngularSpeed: 16f, GlobalWeight: 1f);
        activeRig.SetTargetPose(targetPose, in drive);

        const float dt = 1f / 60f;
        for (var i = 0; i < 90; i++)
            world.Step(dt);

        var activeDiag = activeRig.CaptureDiagnostics();
        Assert.True(activeDiag.MaxJointAngularErrorRadians < 0.12f,
            $"Active servo failed to converge: error={activeDiag.MaxJointAngularErrorRadians} rad");

        // External impulse deflects the active limb away from target, then servo recovers it.
        Assert.True(activeRig.TryApplyImpulseAtPoint(1, new Vector3(12f, 0f, 0f), activeRig.GetBodyState(1).Position + new Vector3(0f, 0.2f, 0f)));
        for (var i = 0; i < 5; i++)
            world.Step(dt);
        var deflectedError = activeRig.CaptureDiagnostics().MaxJointAngularErrorRadians;
        Assert.True(deflectedError > activeDiag.MaxJointAngularErrorRadians + 0.05f, "Active limb should yield to external impulse.");

        for (var i = 0; i < 90; i++)
            world.Step(dt);
        var recoveredError = activeRig.CaptureDiagnostics().MaxJointAngularErrorRadians;
        Assert.True(recoveredError < deflectedError, "Active limb should recover toward target pose after impulse.");

        // Disabling active drive removes the servo constraint cleanly.
        activeRig.SetActiveDriveEnabled(false);
        Assert.Equal(0, activeRig.ActiveServoCount);
    }

    [Theory]
    [InlineData(1f / 30f, 600)]
    [InlineData(1f / 60f, 600)]
    [InlineData(1f / 120f, 600)]
    public void LongRunStabilityRemainsFiniteAndBoundedAcrossTimesteps(float dt, int steps)
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(40f, 1f, 40f), new Vector3(0f, -0.5f, 0f));

        var def = CreateFourBodyChainRig();
        using var rig = new ArticulatedBodyRig(world, def, collisionGroupId: 30);
        rig.ActivateAtRestPose(new Vector3(0f, 0.5f, 0f), Quaternion.Identity, enableActiveDrive: true);

        Quaternion[] targets =
        [
            Quaternion.Identity,
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.2f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.25f),
            Quaternion.Identity
        ];
        var drive = PhysicalDriveSettings.DefaultActive;
        rig.SetTargetPose(targets, in drive);

        Span<PhysicsBodyState> states = stackalloc PhysicsBodyState[def.BodyCount];
        for (var s = 0; s < steps; s++)
        {
            if (s == 100 || s == 300)
                rig.TryApplyImpulseAtPoint(2, new Vector3(8f, 1f, -5f), rig.GetBodyState(2).Position);

            world.Step(dt);
        }

        rig.ReadBodyStates(states);
        for (var i = 0; i < states.Length; i++)
        {
            Assert.True(float.IsFinite(states[i].Position.X) && float.IsFinite(states[i].Position.Y) && float.IsFinite(states[i].Position.Z));
            Assert.True(float.IsFinite(states[i].LinearVelocity.X) && float.IsFinite(states[i].LinearVelocity.Y) && float.IsFinite(states[i].LinearVelocity.Z));
            Assert.True(MathF.Abs(states[i].Orientation.Length() - 1f) < 1e-2f);
            Assert.True(states[i].LinearVelocity.Length() < 100f);
        }

        // Verify joint anchor separation remains bounded.
        for (var j = 0; j < def.JointCount; j++)
        {
            var spec = def.Joints[j];
            var a = states[spec.ParentBodyIndex];
            var b = states[spec.ChildBodyIndex];
            var anchorA = a.Position + Vector3.Transform(spec.LocalOffsetA, a.Orientation);
            var anchorB = b.Position + Vector3.Transform(spec.LocalOffsetB, b.Orientation);
            Assert.True(Vector3.Distance(anchorA, anchorB) < 0.15f, $"Joint {j} separated by {Vector3.Distance(anchorA, anchorB)}m");
        }
    }

    [Fact]
    public void StabilityMonitorAndOrientationQueryHandleMotionImpactsAndDegenerateAxes()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(40f, 1f, 40f), new Vector3(0f, -0.5f, 0f));

        var def = CreateSingleBodyRig(mass: 6f);
        using var rig = new ArticulatedBodyRig(world, def, collisionGroupId: 40);
        rig.ActivateAtRestPose(new Vector3(0f, 0.25f, 0f), Quaternion.Identity);

        var monitor = new RigStabilityMonitor(maxLinearSpeedMetersPerSec: 0.15f, maxAngularSpeedRadPerSec: 0.35f, requiredStableSeconds: 0.25f);
        const float dt = 1f / 60f;
        for (var i = 0; i < 60; i++)
        {
            world.Step(dt);
            monitor.Step(rig.EvaluateStability(), dt);
        }
        Assert.True(monitor.IsStabilized);

        // New impulse breaks stabilization immediately.
        Assert.True(rig.TryApplyLinearImpulse(0, new Vector3(18f, 0f, 0f)));
        world.Step(dt);
        Assert.False(monitor.Step(rig.EvaluateStability(), dt));

        // Orientation query: upright, face-up (localForward pointing +Y), face-down (-Y), tilted, near-vertical fallback.
        var upright = new PhysicsBodyState(Vector3.Zero, Quaternion.Identity, Vector3.Zero, Vector3.Zero);
        var uprightResult = RigOrientationQuery.Evaluate(in upright, Vector3.UnitZ, Vector3.UnitY, Vector3.UnitY);
        Assert.Equal(0f, uprightResult.ForwardDotWorldUp, precision: 3);
        Assert.Equal(1f, uprightResult.UpDotWorldUp, precision: 3);
        Assert.False(uprightResult.UsedFallbackForward);

        // Rotated -90 deg around X -> local +Z points +Y (straight up, degenerate horizontal projection -> uses fallback!).
        var faceUp = new PhysicsBodyState(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI * 0.5f), Vector3.Zero, Vector3.Zero);
        var faceUpResult = RigOrientationQuery.Evaluate(in faceUp, Vector3.UnitZ, Vector3.UnitY, Vector3.UnitY);
        Assert.True(faceUpResult.ForwardDotWorldUp > 0.99f);
        Assert.True(faceUpResult.UsedFallbackForward);
        Assert.True(MathF.Abs(faceUpResult.ProjectedPlanarForward.Length() - 1f) < 1e-3f);
        Assert.True(float.IsFinite(faceUpResult.PlanarYawRadians));

        // Rotated +90 deg around X -> local +Z points -Y (face down).
        var faceDown = new PhysicsBodyState(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI * 0.5f), Vector3.Zero, Vector3.Zero);
        var faceDownResult = RigOrientationQuery.Evaluate(in faceDown, Vector3.UnitZ, Vector3.UnitY, Vector3.UnitY);
        Assert.True(faceDownResult.ForwardDotWorldUp < -0.99f);
        Assert.True(MathF.Abs(faceDownResult.ProjectedPlanarForward.Length() - 1f) < 1e-3f);
    }

    [Fact]
    public void RecoverySpaceValidationChecksGroundSlopeCeilingWallsOtherCharactersAndIgnoresOwnRagdoll()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        // Flat floor at Y = 0
        world.AddStaticBox(new Vector3(40f, 1f, 40f), new Vector3(0f, -0.5f, 0f));
        // Low ceiling at X = 5 (underside at Y = 1.1m, too low for 1.8m capsule)
        world.AddStaticBox(new Vector3(3f, 0.5f, 3f), new Vector3(5f, 1.35f, 0f));
        // Vertical wall at X = -5
        world.AddStaticBox(new Vector3(0.5f, 4f, 4f), new Vector3(-5f, 2f, 0f));
        // Steep ramp at X = 10 (60 deg)
        world.AddStaticBox(new Vector3(4f, 0.2f, 4f), new Vector3(10f, 1.0f, 0f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 3f));

        var settings = new CharacterControllerSettings { Radius = 0.35f, Height = 1.8f, EnableCharacterContacts = true };
        using var selfController = new CharacterController(world, settings, new Vector3(0f, 0f, 0f));
        using var otherController = new CharacterController(world, settings, new Vector3(0f, 0f, 6f));

        // Own ragdoll resting at origin with group 77.
        var def = CreateSingleBodyRig(mass: 10f);
        using var ownRagdoll = new ArticulatedBodyRig(world, def, collisionGroupId: 77);
        ownRagdoll.ActivateAtRestPose(new Vector3(0f, 0.25f, 0f), Quaternion.Identity);

        var query = CharacterRecoverySpaceQuery.FromControllerSettings(
            settings, ignoredCharacter: selfController, ignoredNonCollidingGroup: ownRagdoll.CollisionGroupId);

        // 1. Flat ground with own ragdoll present -> VALID because own group is excluded.
        var flat = world.ValidateCharacterRecoverySpace(new Vector3(0f, 0.3f, 0f), in query);
        Assert.True(flat.IsValid);
        Assert.Equal(CharacterRecoverySpaceFailure.None, flat.Failure);
        Assert.InRange(flat.ResolvedFeetPosition.Y, 0f, 0.05f);

        // 2. Low ceiling -> BLOCKED.
        var lowCeiling = world.ValidateCharacterRecoverySpace(new Vector3(5f, 0.2f, 0f), in query);
        Assert.False(lowCeiling.IsValid);
        Assert.Equal(CharacterRecoverySpaceFailure.BlockedByObstacle, lowCeiling.Failure);

        // 3. Embedded in wall -> BLOCKED.
        var wall = world.ValidateCharacterRecoverySpace(new Vector3(-5f, 0.2f, 0f), in query);
        Assert.False(wall.IsValid);

        // 4. Another character occupying space -> BLOCKED.
        var occupied = world.ValidateCharacterRecoverySpace(new Vector3(0f, 0.2f, 6f), in query);
        Assert.False(occupied.IsValid);
        Assert.Equal(CharacterRecoverySpaceFailure.BlockedByObstacle, occupied.Failure);

        // 5. No ground (off the floor at X = 50) -> NoGround.
        var voidCheck = world.ValidateCharacterRecoverySpace(new Vector3(50f, 0.2f, 0f), in query);
        Assert.False(voidCheck.IsValid);
        Assert.Equal(CharacterRecoverySpaceFailure.NoGround, voidCheck.Failure);

        // 6. Candidate list falls back from blocked ceiling spot to open flat spot.
        ReadOnlySpan<Vector3> candidates = [new Vector3(5f, 0.2f, 0f), new Vector3(0f, 0.3f, 0f)];
        Assert.True(world.TryFindValidRecoverySpace(candidates, in query, out var chosen, out var chosenIdx));
        Assert.Equal(1, chosenIdx);
        Assert.True(chosen.IsValid);
    }

    [Fact]
    public void LifecycleDeactivateAndReuseLeavesZeroBodiesAndRejectsStaleHandles()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        var def = CreateTwoBodyRig();
        using var rig = new ArticulatedBodyRig(world, def, collisionGroupId: 50);

        rig.ActivateAtRestPose(new Vector3(0f, 2f, 0f), Quaternion.Identity, enableActiveDrive: true);
        Assert.True(rig.TryGetBodyId(0, out var firstHandle));
        Assert.True(world.IsBodyValid(firstHandle));

        rig.Deactivate();
        Assert.False(rig.IsActive);
        Assert.Equal(0, rig.ActiveBodyCount);
        Assert.Equal(0, rig.ActiveConstraintCount);
        Assert.Equal(0, rig.ActiveServoCount);
        Assert.False(world.IsBodyValid(firstHandle));
        Assert.False(world.TryApplyLinearImpulse(firstHandle, Vector3.UnitX));

        // Raycast at old position must not hit any ghost body!
        Assert.False(world.Raycast(new Vector3(0f, 3f, 0f), -Vector3.UnitY, 5f, CollisionLayer.Ragdoll, out _));

        // Re-activate cleanly.
        rig.ActivateAtRestPose(new Vector3(5f, 2f, 0f), Quaternion.Identity, enableActiveDrive: false);
        Assert.True(rig.TryGetBodyId(0, out var secondHandle));
        Assert.NotEqual(firstHandle, secondHandle);
        Assert.False(world.IsBodyValid(firstHandle));
        Assert.True(world.IsBodyValid(secondHandle));
    }
}

[Collection(typeof(PhysicalAnimationPhysicsAllocations))]
public sealed class ArticulatedPhysicalAnimationAllocationTests
{
    [Fact]
    public void SteadyStateHotPathsAllocateZeroManagedBytes()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(40f, 1f, 40f), new Vector3(0f, -0.5f, 0f));

        var def = new ArticulatedRigDefinition(
            [
                ArticulatedBodyDescriptor.Box(new Vector3(0.4f, 0.3f, 0.3f), 12f, new Vector3(0f, 1f, 0f)),
                ArticulatedBodyDescriptor.Capsule(0.08f, 0.3f, 3f, new Vector3(0f, 1.45f, 0f))
            ],
            [
                ArticulatedJointDescriptor.BallSocket(0, 1, new Vector3(0f, 0.2f, 0f), new Vector3(0f, -0.25f, 0f))
            ]);

        using var rig = new ArticulatedBodyRig(world, def, collisionGroupId: 99);
        rig.ActivateAtRestPose(Vector3.Zero, Quaternion.Identity, dynamicBodyMask: 1ul << 1, enableActiveDrive: true);

        var drive = PhysicalDriveSettings.DefaultActive;
        var targets = new Quaternion[] { Quaternion.Identity, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f) };
        var kinematicTargets = new PhysicsBodyState[]
        {
            new(new Vector3(0f, 1f, 0f), Quaternion.Identity, Vector3.Zero, Vector3.Zero),
            new(new Vector3(0f, 1.45f, 0f), Quaternion.Identity, Vector3.Zero, Vector3.Zero)
        };
        var readBuffer = new PhysicsBodyState[2];
        var query = new CharacterRecoverySpaceQuery(0.35f, 1.8f, IgnoredNonCollidingGroup: rig.CollisionGroupId);

        // Warm up the exact measured path.
        for (var i = 0; i < 16; i++)
        {
            rig.DriveKinematicBodies(kinematicTargets, 1f / 60f);
            rig.SetTargetPose(targets, in drive);
            rig.TryApplyImpulseAtPoint(1, new Vector3(0.2f, 0f, 0f), new Vector3(0f, 1.5f, 0f));
            world.Step(1f / 60f);
            rig.ReadBodyStates(readBuffer);
            _ = rig.EvaluateStability();
            _ = rig.CaptureDiagnostics();
            _ = world.ValidateCharacterRecoverySpace(new Vector3(0f, 0.3f, 0f), in query);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++)
        {
            rig.DriveKinematicBodies(kinematicTargets, 1f / 60f);
            rig.SetTargetPose(targets, in drive);
            rig.TryApplyImpulseAtPoint(1, new Vector3(0.2f, 0f, 0f), new Vector3(0f, 1.5f, 0f));
            rig.ReadBodyStates(readBuffer);
            _ = rig.EvaluateStability();
            _ = rig.CaptureDiagnostics();
            _ = world.ValidateCharacterRecoverySpace(new Vector3(0f, 0.3f, 0f), in query);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }
}
