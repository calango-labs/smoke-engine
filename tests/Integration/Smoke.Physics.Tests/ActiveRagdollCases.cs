using System.Numerics;

namespace Smoke.Physics.Tests;

internal static class ActiveRagdollCases
{
    public static void ValidateConstraintStabilityUnderGravity()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        world.AddStaticBox(new Vector3(20f, 1f, 20f), new Vector3(0f, -0.5f, 0f));

        using var rig = new RagdollRig(world, new Vector3(0f, 0.25f, 0f), Quaternion.Identity, collisionGroupId: 1);
        var targets = CreateIdentityPose();
        rig.SetTargetPose(targets, RagdollMotorProfile.Limp);

        Span<PhysicsBodyState> states = stackalloc PhysicsBodyState[RagdollRig.BoneCount];
        const float dt = 1f / 60f;
        for (var frame = 0; frame < 150; frame++)
        {
            world.Step(dt);
            rig.StepReflexes(dt);
        }

        rig.ReadBoneStates(states);
        for (var i = 0; i < RagdollRig.BoneCount; i++)
        {
            Require(IsFinite(states[i].Position) && IsFinite(states[i].LinearVelocity) && IsFinite(states[i].AngularVelocity),
                $"bone {i} must remain finite after gravity collapse");
            Require(MathF.Abs(states[i].Orientation.Length() - 1f) < 1e-2f,
                $"bone {i} orientation must remain unit-length");
            Require(states[i].Position.Y > -0.25f, $"bone {i} must not tunnel beneath the floor (Y={states[i].Position.Y})");
        }

        // Verify ball-socket chains remain anatomically connected.
        Require(Vector3.Distance(states[(int)RagdollBone.Pelvis].Position, states[(int)RagdollBone.Chest].Position) < 0.55f,
            "pelvis-chest joint must remain intact");
        Require(Vector3.Distance(states[(int)RagdollBone.Chest].Position, states[(int)RagdollBone.Head].Position) < 0.55f,
            "chest-head joint must remain intact");
        Require(Vector3.Distance(states[(int)RagdollBone.LeftUpperArm].Position, states[(int)RagdollBone.LeftForearm].Position) < 0.55f,
            "left shoulder-elbow chain must remain intact");
        Require(Vector3.Distance(states[(int)RagdollBone.LeftThigh].Position, states[(int)RagdollBone.LeftShin].Position) < 0.70f,
            "left hip-knee chain must remain intact");
    }

    public static void ValidateActiveMusclesHoldTargetPostureBetterThanLimp()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        world.AddStaticBox(new Vector3(40f, 1f, 40f), new Vector3(0f, -0.5f, 0f));

        using var activeRig = new RagdollRig(world, new Vector3(-3f, 0.2f, 0f), Quaternion.Identity, collisionGroupId: 1);
        using var limpRig = new RagdollRig(world, new Vector3(3f, 0.2f, 0f), Quaternion.Identity, collisionGroupId: 2);

        // Target pose raises both arms outward from the chest.
        var targets = CreateIdentityPose();
        targets[(int)RagdollBone.LeftUpperArm] = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1.15f);
        targets[(int)RagdollBone.LeftForearm] = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1.15f);
        targets[(int)RagdollBone.RightUpperArm] = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -1.15f);
        targets[(int)RagdollBone.RightForearm] = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -1.15f);

        var activeProfile = RagdollMotorProfile.ActiveLocomotion;
        var limpProfile = RagdollMotorProfile.Limp;

        const float dt = 1f / 60f;
        for (var frame = 0; frame < 40; frame++)
        {
            activeRig.SetTargetPose(targets, in activeProfile);
            limpRig.SetTargetPose(targets, in limpProfile);
            world.Step(dt);
            activeRig.StepReflexes(dt);
            limpRig.StepReflexes(dt);
        }

        var activeChest = activeRig.GetBoneState(RagdollBone.Chest).Orientation;
        var activeLeftArm = activeRig.GetBoneState(RagdollBone.LeftUpperArm).Orientation;
        var activeRelative = Quaternion.Normalize(Quaternion.Conjugate(activeChest) * activeLeftArm);

        var limpChest = limpRig.GetBoneState(RagdollBone.Chest).Orientation;
        var limpLeftArm = limpRig.GetBoneState(RagdollBone.LeftUpperArm).Orientation;
        var limpRelative = Quaternion.Normalize(Quaternion.Conjugate(limpChest) * limpLeftArm);

        var desiredRelative = targets[(int)RagdollBone.LeftUpperArm];
        var activeMatch = MathF.Abs(Quaternion.Dot(activeRelative, desiredRelative));
        var limpMatch = MathF.Abs(Quaternion.Dot(limpRelative, desiredRelative));

        Require(activeMatch > 0.90f && activeMatch > limpMatch + 0.15f,
            $"active servo must track raised arm target much closer than limp (active={activeMatch:F3}, limp={limpMatch:F3})");
    }

    public static void ValidateHitImpulseDeflectsLimbAndRecovers()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        world.AddStaticBox(new Vector3(20f, 1f, 20f), new Vector3(0f, -0.5f, 0f));

        using var rig = new RagdollRig(world, new Vector3(0f, 0.15f, 0f), Quaternion.Identity, collisionGroupId: 1);
        var targets = CreateIdentityPose();
        var profile = RagdollMotorProfile.ActiveLocomotion;
        const float dt = 1f / 60f;

        for (var i = 0; i < 6; i++)
        {
            rig.SetTargetPose(targets, in profile);
            world.Step(dt);
            rig.StepReflexes(dt);
        }

        Require(rig.GetBoneHitWeakening(RagdollBone.RightUpperArm) == 0f, "hit weakening must start at zero");
        var armBefore = rig.GetBoneState(RagdollBone.RightUpperArm);

        rig.ApplyHitImpulse(
            RagdollBone.RightUpperArm,
            new Vector3(0f, 1.5f, -18f),
            armBefore.Position,
            stiffnessDrop: 0.80f,
            recoverySeconds: 0.40f);

        Require(rig.GetBoneHitWeakening(RagdollBone.RightUpperArm) >= 0.79f,
            "ApplyHitImpulse must immediately weaken the struck bone");

        for (var i = 0; i < 4; i++)
        {
            rig.SetTargetPose(targets, in profile);
            world.Step(dt);
            rig.StepReflexes(dt);
        }

        var armAfterHit = rig.GetBoneState(RagdollBone.RightUpperArm);
        Require(armAfterHit.Position.Z < armBefore.Position.Z - 0.05f,
            $"struck arm must deflect backward under impulse (beforeZ={armBefore.Position.Z:F3}, afterZ={armAfterHit.Position.Z:F3})");

        for (var i = 0; i < 36; i++)
        {
            rig.SetTargetPose(targets, in profile);
            world.Step(dt);
            rig.StepReflexes(dt);
        }

        Require(rig.GetBoneHitWeakening(RagdollBone.RightUpperArm) == 0f,
            "bone stiffness weakening must recover completely after recovery duration");
    }

    public static void ValidateStumbleToDeathFadesToSettledOrientation()
    {
        ValidateDeathDirection(new Vector3(0f, 0f, -16f), RagdollLyingOrientation.FaceUp);
        ValidateDeathDirection(new Vector3(0f, 0f, 16f), RagdollLyingOrientation.FaceDown);
    }

    private static void ValidateDeathDirection(Vector3 chestImpulse, RagdollLyingOrientation expectedOrientation)
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        world.AddStaticBox(new Vector3(20f, 1f, 20f), new Vector3(0f, -0.5f, 0f));

        using var rig = new RagdollRig(world, new Vector3(0f, 0.05f, 0f), Quaternion.Identity, collisionGroupId: 1);
        var targets = CreateIdentityPose();
        var profile = RagdollMotorProfile.Staggered;
        const float dt = 1f / 60f;

        var chestPos = rig.GetBoneState(RagdollBone.Chest).Position;
        rig.SetTargetPose(targets, in profile);
        rig.ApplyHitImpulse(RagdollBone.Chest, chestImpulse, chestPos, stiffnessDrop: 0.85f, recoverySeconds: 0.75f);
        rig.BeginStumbleToDeath(fadeDurationSeconds: 0.50f);

        Require(rig.IsStumblingToDeath && rig.CurrentMotorMultiplier == 1f, "death fade must start at full multiplier");

        for (var i = 0; i < 15; i++)
        {
            rig.SetTargetPose(targets, in profile);
            world.Step(dt);
            rig.StepReflexes(dt);
        }

        Require(rig.CurrentMotorMultiplier is > 0.1f and < 0.9f,
            $"motor strength must decay smoothly during stumble-to-death (got {rig.CurrentMotorMultiplier:F3})");

        for (var i = 0; i < 240; i++)
        {
            rig.SetTargetPose(targets, in profile);
            world.Step(dt);
            rig.StepReflexes(dt);
        }

        Require(rig.CurrentMotorMultiplier == 0f, "motor multiplier must reach zero after fade duration");
        Require(rig.IsSettled, "fallen ragdoll must settle on floor");
        Require(rig.LyingOrientation == expectedOrientation,
            $"expected settled orientation {expectedOrientation}, got {rig.LyingOrientation}");
    }

    public static void ValidateLimpRagdollDampsHeadTwist()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        using var rig = new RagdollRig(world, Vector3.Zero, Quaternion.Identity, collisionGroupId: 1);
        rig.BeginStumbleToDeath(fadeDurationSeconds: 0f);

        // A small twist stays inside the neck limits, so only passive resistance can dissipate it.
        world.ApplyAngularImpulse(rig.GetBoneBodyId(RagdollBone.Head), Vector3.UnitY * 0.04f);
        const float dt = 1f / 60f;
        for (var i = 0; i < 24; i++)
        {
            world.Step(dt);
            rig.StepReflexes(dt);
        }

        var head = rig.GetBoneState(RagdollBone.Head);
        var chest = rig.GetBoneState(RagdollBone.Chest);
        var neckSpeed = (head.AngularVelocity - chest.AngularVelocity).Length();
        Require(neckSpeed < 0.1f, $"limp neck must dissipate twist within 0.4 s (got {neckSpeed:F3} rad/s)");
        Require(MathF.Abs(head.Orientation.Y) > 0.001f, "the head must still yield to angular impulse");
    }

    public static void ValidateResetToPoseRestoresBaseNeckDampingAfterDeath()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        using var freshRig = new RagdollRig(world, new Vector3(-3f, 0f, 0f), Quaternion.Identity, collisionGroupId: 1);
        using var reusedRig = new RagdollRig(world, new Vector3(3f, 0f, 0f), Quaternion.Identity, collisionGroupId: 2);
        const float dt = 1f / 60f;

        // Warm up both rigs and put reusedRig through death (activates limp neck damping boost) then reuse it.
        reusedRig.BeginStumbleToDeath(fadeDurationSeconds: 0f);
        world.Step(dt);
        reusedRig.StepReflexes(dt);

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        reusedRig.ResetToPose(new Vector3(3f, 0f, 0f), Quaternion.Identity);
        var allocReset = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Require(allocReset == 0, $"ResetToPose must allocate 0 bytes (allocated {allocReset})");

        // Compare identical angular impulse response between a fresh rig and the reset rig.
        // If limp damping (48/42) leaked past ResetToPose, reusedRig's neck would twist far less than freshRig's.
        world.ApplyAngularImpulse(freshRig.GetBoneBodyId(RagdollBone.Head), Vector3.UnitY * 0.08f);
        world.ApplyAngularImpulse(reusedRig.GetBoneBodyId(RagdollBone.Head), Vector3.UnitY * 0.08f);
        for (var i = 0; i < 6; i++)
            world.Step(dt);

        var freshYaw = MathF.Abs(freshRig.GetBoneState(RagdollBone.Head).Orientation.Y);
        var reusedYaw = MathF.Abs(reusedRig.GetBoneState(RagdollBone.Head).Orientation.Y);
        Require(freshYaw > 0.001f && MathF.Abs(reusedYaw - freshYaw) < 0.002f,
            $"reset rig neck response must match fresh rig (fresh={freshYaw:F5}, reused={reusedYaw:F5})");
    }

    public static void ValidateBraceForImpactWhenFalling()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        world.AddStaticBox(new Vector3(20f, 1f, 20f), new Vector3(0f, -0.5f, 0f));

        using var rig = new RagdollRig(world, new Vector3(0f, 1.8f, 0f), Quaternion.Identity, collisionGroupId: 1);
        var targets = CreateIdentityPose();
        var profile = RagdollMotorProfile.ActiveLocomotion;
        const float dt = 1f / 60f;

        var braced = false;
        for (var i = 0; i < 60; i++)
        {
            rig.SetTargetPose(targets, in profile);
            world.Step(dt);
            rig.StepReflexes(dt);
            if (rig.IsBracingForImpact)
            {
                braced = true;
                break;
            }
        }

        Require(braced, "falling ragdoll must trigger BraceForImpact when approaching ground below velocity threshold");
    }

    public static void ValidateNonCollidingGroupPreventsSelfCollisionOnly()
    {
        var group1 = CollisionFilter.ForRagdoll(1);
        var group1Other = CollisionFilter.ForRagdoll(1);
        var group2 = CollisionFilter.ForRagdoll(2);
        Require(!group1.CollidesWith(in group1Other), "same ragdoll group must not self-collide");
        Require(group1.CollidesWith(in group2), "distinct ragdoll groups must collide with each other");
        Require(group1.CollidesWith(CollisionFilter.DefaultStatic), "ragdoll must collide with static geometry");
        Require(!group1.CollidesWith(CollisionFilter.DefaultCharacter), "ragdoll must ignore kinematic character proxy");

        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        world.AddStaticBox(new Vector3(30f, 1f, 30f), new Vector3(0f, -0.5f, 0f));

        using var striker = new RagdollRig(world, new Vector3(0f, 0.1f, -0.55f), Quaternion.Identity, collisionGroupId: 1);
        using var target = new RagdollRig(world, new Vector3(0f, 0.1f, 0f), Quaternion.Identity, collisionGroupId: 2);

        var targets = CreateIdentityPose();
        var profile = RagdollMotorProfile.ActiveLocomotion;
        striker.ApplyHitImpulse(RagdollBone.Chest, new Vector3(0f, 0f, 95f), striker.GetBoneState(RagdollBone.Chest).Position);

        const float dt = 1f / 60f;
        for (var i = 0; i < 20; i++)
        {
            striker.SetTargetPose(targets, in profile);
            target.SetTargetPose(targets, in profile);
            world.Step(dt);
            striker.StepReflexes(dt);
            target.StepReflexes(dt);
        }

        var targetChest = target.GetBoneState(RagdollBone.Chest);
        Require(targetChest.Position.Z > 0.05f || targetChest.LinearVelocity.LengthSquared() > 0.05f,
            "distinct ragdoll groups must transfer collision impulses");
    }

    public static void ValidateZeroAllocationHotLoop()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        world.AddStaticBox(new Vector3(20f, 1f, 20f), new Vector3(0f, -0.5f, 0f));
        using var rig = new RagdollRig(world, new Vector3(0f, 0.1f, 0f), Quaternion.Identity, collisionGroupId: 1);

        var targets = CreateIdentityPose();
        var profile = RagdollMotorProfile.ActiveLocomotion;
        Span<PhysicsBodyState> states = stackalloc PhysicsBodyState[RagdollRig.BoneCount];
        const float dt = 1f / 60f;

        for (var i = 0; i < 15; i++)
        {
            rig.SetTargetPose(targets, in profile);
            world.Step(dt);
            rig.StepReflexes(dt);
            rig.ReadBoneStates(states);
        }

        // Keep the rig actively awake while measuring RagdollRig's hot-path methods without counting Bepu's lazy sleeper batch setup.
        rig.ApplyHitImpulse(RagdollBone.Chest, new Vector3(0f, 0f, -6f), rig.GetBoneState(RagdollBone.Chest).Position,
            stiffnessDrop: 0.5f, recoverySeconds: 0.4f);

        long allocated = 0;
        for (var i = 0; i < 120; i++)
        {
            var t0 = GC.GetAllocatedBytesForCurrentThread();
            rig.SetTargetPose(targets, in profile);
            allocated += GC.GetAllocatedBytesForCurrentThread() - t0;

            world.Step(dt);

            var t1 = GC.GetAllocatedBytesForCurrentThread();
            rig.StepReflexes(dt);
            rig.ReadBoneStates(states);
            allocated += GC.GetAllocatedBytesForCurrentThread() - t1;
        }
        Require(allocated == 0, $"active ragdoll hot loop must allocate 0 bytes (allocated {allocated})");
    }

    private static Quaternion[] CreateIdentityPose()
    {
        var pose = new Quaternion[RagdollRig.BoneCount];
        Array.Fill(pose, Quaternion.Identity);
        return pose;
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
