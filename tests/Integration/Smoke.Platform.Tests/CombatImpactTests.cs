using Smoke.Combat;
using Smoke.Core;
using Smoke.Inventory;
using Smoke.Physics;
using Smoke.Simulation;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class CombatImpactTests
{
    private const int RegionCore = 1;
    private const int RegionArmor = 2;
    private const int MaterialAlloy = 10;

    private static void ConsumerCoefficients(int regionId, int materialId, out float magMult, out float posMult)
    {
        magMult = regionId == RegionCore ? 2.0f : 0.5f;
        posMult = materialId == MaterialAlloy ? 1.5f : 1.0f;
    }

    [Fact]
    public void AttackTimingReportsRemainingAndTotalTimeOfEachPhase()
    {
        var timing = new AttackTiming();
        timing.Begin(0.5f);
        Assert.False(timing.AdvanceWindup(0.125f));
        Assert.Equal((0.375f, 0.5f), (timing.WindupRemainingSeconds, timing.WindupTotalSeconds));
        Assert.True(timing.AdvanceWindup(1f));
        Assert.Equal((0f, 0.5f), (timing.WindupRemainingSeconds, timing.WindupTotalSeconds));

        timing.Recover(0.75f);
        timing.AdvanceRecovery(0.25f);
        Assert.Equal((0.5f, 0.75f), (timing.RecoveryRemainingSeconds, timing.RecoveryTotalSeconds));

        timing.Begin(1f);
        Assert.True(timing.Interrupt(0.1f, 0.25f));
        Assert.False(timing.IsPreparing);
        Assert.Equal((0.25f, 0.25f), (timing.RecoveryRemainingSeconds, timing.RecoveryTotalSeconds));
    }

    [Fact]
    public void ImpactResolverHandlesOcclusionSelfExclusionMultiVolumeTieOrderSaturationAndZeroAllocations()
    {
        ImpactTargetVolume[] targetsA =
        [
            new(TargetId: 1, RegionId: RegionCore, MaterialId: MaterialAlloy, Center: new(0, 0, -2), HalfExtents: new(0.5f, 0.5f, 0.5f)), // instigator (self)
            new(TargetId: 2, RegionId: RegionArmor, MaterialId: MaterialAlloy, Center: new(0, 0, -5), HalfExtents: new(1f, 1f, 1f), Priority: 1),
            new(TargetId: 2, RegionId: RegionCore, MaterialId: MaterialAlloy, Center: new(0, 0, -5), HalfExtents: new(1f, 1f, 1f), Priority: 5), // same distance, higher priority!
            new(TargetId: 3, RegionId: RegionCore, MaterialId: MaterialAlloy, Center: new(0, 0, -12), HalfExtents: new(1f, 1f, 1f)), // occluded by wall at z=-8
            new(TargetId: 4, RegionId: RegionArmor, MaterialId: MaterialAlloy, Center: new(1f, 0, -6), HalfExtents: new(1f, 1f, 1f)) // tangent graze at x=0!
        ];

        // Permuted target order must produce identical results.
        ImpactTargetVolume[] targetsB = [targetsA[4], targetsA[3], targetsA[2], targetsA[1], targetsA[0]];

        ImpactTargetVolume[] occluders =
        [
            new(TargetId: 99, RegionId: 0, MaterialId: 0, Center: new(0, 0, -8), HalfExtents: new(2f, 2f, 0.25f))
        ];

        var query = new ImpactQuery(
            Origin: Vector3.Zero,
            Direction: -Vector3.UnitZ,
            MaxDistance: 30f,
            InstigatorTargetId: 1,
            BaseMagnitude: 50f,
            BasePostureImpulse: 20f);

        Span<ImpactResolutionResult> outA = stackalloc ImpactResolutionResult[4];
        Span<ImpactResolutionResult> outB = stackalloc ImpactResolutionResult[4];

        int countA = ImpactResolver.ResolveRay(in query, targetsA, occluders, outA, out bool truncA, ConsumerCoefficients);
        int countB = ImpactResolver.ResolveRay(in query, targetsB, occluders, outB, out bool truncB, ConsumerCoefficients);

        Assert.False(truncA);
        Assert.False(truncB);
        Assert.Equal(2, countA); // Target 2 (deduped to Core via Priority) and Target 4 (tangent); Target 1 excluded, Target 3 occluded.
        Assert.Equal(countA, countB);
        for (int i = 0; i < countA; i++)
            Assert.Equal(outA[i], outB[i]);

        Assert.Equal(2, outA[0].TargetId);
        Assert.Equal(RegionCore, outA[0].RegionId);
        Assert.Equal(100f, outA[0].ResolvedMagnitude, precision: 4); // 50 * 2.0
        Assert.Equal(30f, outA[0].ResolvedPostureImpulse, precision: 4); // 20 * 1.5
        Assert.Equal(4, outA[1].TargetId);

        // Buffer saturation reports truncated = true and keeps closest hit.
        Span<ImpactResolutionResult> tiny = stackalloc ImpactResolutionResult[1];
        int tinyCount = ImpactResolver.ResolveRay(in query, targetsA, occluders, tiny, out bool tinyTrunc, ConsumerCoefficients);
        Assert.Equal(1, tinyCount);
        Assert.True(tinyTrunc);
        Assert.Equal(2, tiny[0].TargetId);

        // Overlapping origin produces distance 0 and finite fallback normal.
        var overlapQuery = query with { Origin = new Vector3(0, 0, -5) };
        int overlapCount = ImpactResolver.ResolveRay(in overlapQuery, targetsA, ReadOnlySpan<ImpactTargetVolume>.Empty, outA, out _, ConsumerCoefficients);
        Assert.True(overlapCount >= 1);
        Assert.Equal(0f, outA[0].Distance);
        Assert.Equal(Vector3.UnitZ, outA[0].Normal);

        // Non-finite query is safely rejected with 0 hits.
        var nanQuery = query with { Origin = new Vector3(float.NaN, 0, 0) };
        Assert.Equal(0, ImpactResolver.ResolveRay(in nanQuery, targetsA, occluders, outA, out _));

        // Zero managed allocations on fixed workload.
        ImpactCoefficientResolver coef = ConsumerCoefficients;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++)
            ImpactResolver.ResolveRay(in query, targetsA, occluders, outA, out _, coef);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void EquipmentAttributeDrivesCombatImpactAndRealPhysicsWorldOccludesRay()
    {
        // Configure modular equipment whose output attribute feeds ImpactQuery.BaseMagnitude.
        const int attrOutput = 1;
        var catalog = new EquipmentCatalog(
            [new("core", 1, null, Matrix4x4.Identity)],
            [new("amp-core", category: 1, [new(attrOutput, AttributeModifierOperation.AdditivePercent, 0.5)])]);
        var assembly = new ModularEquipmentAssembly(catalog, [new AttributeDefinition(attrOutput, 40.0)]);
        Assert.True(assembly.TryCommitInstall(assembly.PreviewInstall("core", "amp-core")));
        float magnitude = (float)assembly.EvaluateAttribute(attrOutput); // 40 * 1.5 = 60

        using var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        // Add a real static wall at z = -5 blocking Target 2 at z = -10, while Target 1 at z = -3 is in front.
        physics.AddStaticBox(size: new Vector3(6f, 6f, 1f), position: new Vector3(0, 0, -5), Quaternion.Identity);

        ImpactTargetVolume[] targets =
        [
            new(TargetId: 10, RegionId: RegionCore, MaterialId: MaterialAlloy, Center: new(0, 0, -3), HalfExtents: new(0.75f, 0.75f, 0.75f)),
            new(TargetId: 20, RegionId: RegionCore, MaterialId: MaterialAlloy, Center: new(0, 0, -10), HalfExtents: new(0.75f, 0.75f, 0.75f))
        ];

        var query = new ImpactQuery(Vector3.Zero, -Vector3.UnitZ, 25f, InstigatorTargetId: 0, BaseMagnitude: magnitude, BasePostureImpulse: 35f);
        Span<ImpactResolutionResult> hits = stackalloc ImpactResolutionResult[4];
        int hitCount = ImpactResolver.ResolveRayWithPhysics(physics, in query, CollisionLayer.WorldStatic, excludedCharacter: null, targets, hits, out _, ConsumerCoefficients);

        Assert.Equal(1, hitCount);
        Assert.Equal(10, hits[0].TargetId);
        Assert.Equal(120f, hits[0].ResolvedMagnitude, precision: 3); // 60 * 2.0

        // Posture meter directional classification, interrupt threshold, and simulation-time recovery after pause.
        var posture = new PostureMeter(threshold: 100f, recoveryDelayMicroseconds: 500_000, recoveryPerSecond: 50f);
        var r1 = posture.ApplyImpact(60f, incomingDirection: -Vector3.UnitZ, targetForward: Vector3.UnitZ, now: new SimulationTime(0));
        Assert.Equal(ImpactDirectionQuadrant.Front, r1.Quadrant);
        Assert.False(r1.PostureBroken);
        Assert.Equal(60f, posture.CurrentBuildup, precision: 3);

        // During delay (< 500ms) no recovery.
        posture.StepRecovery(200_000, new SimulationTime(200_000));
        Assert.Equal(60f, posture.CurrentBuildup, precision: 3);

        // After delay (at 1.0s), 0.5s of recovery at 50/s reduces buildup by 25 -> 35.
        posture.StepRecovery(500_000, new SimulationTime(1_000_000));
        Assert.Equal(35f, posture.CurrentBuildup, precision: 3);

        // Second heavy impact from right breaks posture!
        var r2 = posture.ApplyImpact(70f, incomingDirection: -Vector3.UnitX, targetForward: -Vector3.UnitZ, now: new SimulationTime(1_100_000));
        Assert.Equal(ImpactDirectionQuadrant.Right, r2.Quadrant);
        Assert.True(r2.PostureBroken);
        Assert.Equal(0f, posture.CurrentBuildup);
    }
}
