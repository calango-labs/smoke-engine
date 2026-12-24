using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class HybridRagdollEvolutionTests
{
    [Fact]
    public void CapturePointTriggersInstantFallPayloadScalingAndRollRecoveryAtZeroAlloc()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(40f, 1f, 40f), new Vector3(0f, -0.5f, 0f));

        using var rig = new RagdollRig(world, Vector3.Zero, Quaternion.Identity, collisionGroupId: 1);

        // Standing upright at rest: positive stability margin, no instant fall.
        var resting = rig.EvaluateCapturePoint(maxStepReachMeters: 0.45f, payloadMassKg: 0f, applyInstantFallCut: false);
        Assert.False(resting.InstantFallTriggered);
        Assert.False(resting.ShouldRollRecovery);
        Assert.True(resting.StabilityMarginMeters > 0.2f);

        // Heavy payload shrinks effective reach and reduces stability margin.
        var heavy = rig.EvaluateCapturePoint(maxStepReachMeters: 0.45f, payloadMassKg: 40f, applyInstantFallCut: false);
        Assert.True(heavy.StabilityMarginMeters < resting.StabilityMarginMeters);

        // High tangential velocity >= 3.5 m/s triggers both Capture Point instant fall cut and rolling recovery flag.
        for (var i = 0; i < RagdollRig.BoneCount; i++)
            world.SetBodyVelocity(rig.GetBoneBodyId((RagdollBone)i), new Vector3(4.2f, 0f, 0f), Vector3.Zero);

        // Warmup JIT.
        _ = rig.EvaluateCapturePoint(maxStepReachMeters: 0.45f, payloadMassKg: 10f, applyInstantFallCut: false);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var capture = rig.EvaluateCapturePoint(maxStepReachMeters: 0.45f, payloadMassKg: 10f, applyInstantFallCut: true);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.True(capture.InstantFallTriggered);
        Assert.True(capture.ShouldRollRecovery);
        Assert.True(rig.IsInstantFallCutActive);
    }

    [Fact]
    public void LodTiersTransitionWithZeroAllocations()
    {
        Assert.Equal(RagdollLodTier.Full, RagdollRig.EvaluateLodTier(10f));
        Assert.Equal(RagdollLodTier.Reduced, RagdollRig.EvaluateLodTier(20f));
        Assert.Equal(RagdollLodTier.Sleep, RagdollRig.EvaluateLodTier(35f));

        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        using var rig = new RagdollRig(world, Vector3.Zero, Quaternion.Identity, collisionGroupId: 2);

        // Warmup JIT.
        rig.ApplyLodTier(RagdollLodTier.Reduced);
        rig.ApplyLodTier(RagdollLodTier.Full);

        var before = GC.GetAllocatedBytesForCurrentThread();
        rig.ApplyLodTier(RagdollLodTier.Reduced);
        rig.ApplyLodTier(RagdollLodTier.Sleep);
        rig.ApplyLodTier(RagdollLodTier.Full);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(RagdollLodTier.Full, rig.ActiveLodTier);
    }

    [Fact]
    public void NonAdjacentCollisionMaskExcludesSelfAndDirectParentChildOnly()
    {
        var forearmMask = RagdollRig.GetNonAdjacentCollisionMask(RagdollBone.LeftForearm);
        Assert.Equal(0, forearmMask & (1 << (int)RagdollBone.LeftForearm));
        Assert.Equal(0, forearmMask & (1 << (int)RagdollBone.LeftUpperArm));
        Assert.NotEqual(0, forearmMask & (1 << (int)RagdollBone.Chest));
        Assert.NotEqual(0, forearmMask & (1 << (int)RagdollBone.LeftThigh));

        var chestMask = RagdollRig.GetNonAdjacentCollisionMask(RagdollBone.Chest);
        Assert.Equal(0, chestMask & (1 << (int)RagdollBone.Chest));
        Assert.Equal(0, chestMask & (1 << (int)RagdollBone.Pelvis));
        Assert.Equal(0, chestMask & (1 << (int)RagdollBone.Head));
        Assert.Equal(0, chestMask & (1 << (int)RagdollBone.LeftUpperArm));
        Assert.Equal(0, chestMask & (1 << (int)RagdollBone.RightUpperArm));
        Assert.NotEqual(0, chestMask & (1 << (int)RagdollBone.LeftForearm));
    }
}
