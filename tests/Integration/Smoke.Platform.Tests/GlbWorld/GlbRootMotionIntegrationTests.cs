using Smoke.Animation;
using Smoke.Assets.Authoring.World;
using Smoke.Assets.World;
using Smoke.Physics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>
/// Stage 3 consumer integration against PR #32's real <see cref="RootMotionExtractor.SampleRelativeAdvance"/>:
/// drives a character through the cooked GLB courtyard using a synthetic animation clip, applies extracted
/// displacement exactly once without stacking steering, keeps observed physics position authoritative,
/// verifies blocked-gate refusal without post-reopen jump, and preserves the animation-free path.
/// </summary>
public sealed class GlbRootMotionIntegrationTests
{
    private const float FixedDt = 1f / 60f;

    private static (Skeleton Skeleton, AnimationClip Clip) CreateForwardWalkClip()
    {
        var restPose = new[] { JointTransform.Identity };
        var invBind = new[] { Matrix4x4.Identity };
        var rootParents = new[] { Matrix4x4.Identity };
        var skeleton = new Skeleton(["Root"], [-1], restPose, invBind, rootParents);

        // 0.5 s cycle moving 2.0 m along -Z (4 m/s) with a small smooth yaw curve
        var times = new[] { 0f, 0.25f, 0.5f };
        var positions = new[]
        {
            new Vector4(0f, 0f, 0f, 0f),
            new Vector4(0f, 0f, -1.0f, 0f),
            new Vector4(0f, 0f, -2.0f, 0f)
        };
        var track = new AnimationTrack(0, AnimationPath.Translation, AnimationInterpolation.Linear, times, positions);
        var clip = new AnimationClip("SyntheticWalkCycle", 1, [track]);
        return (skeleton, clip);
    }

    [Fact]
    public async Task CookedGlbCourtyard_RootMotionFreeVsBlockedRefusal_NoTunnelingNoJumpAndNoRigPathPreserved()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"smoke-stage3-rm-{Guid.NewGuid():N}");
        var srcDir = Path.Combine(root, "src");
        var cookedDir = Path.Combine(root, "cooked");
        try
        {
            var paths = GlbReferenceWorldFactory.WriteReferenceWorld(srcDir);
            var cook = await GlbWorldPipeline.CookWorldAsync(paths.IndexGlbPath, cookedDir, cancellationToken: token);
            Assert.True(cook.Published);

            var index = CookedWorldIndex.Load(cook.IndexPath!);
            var courtyardEntry = index.FindRegion(GlbReferenceWorldFactory.RegionCourtyard)!;
            var courtyard = CookedWorldRegion.Load(index.ResolveSafePath(cookedDir, courtyardEntry.PayloadRelativePath));
            var spawn = courtyard.FindBySemanticId(GlbReferenceWorldFactory.IdSpawn)!.WorldPosition;
            var gate = courtyard.FindBySemanticId(GlbReferenceWorldFactory.IdGate)!;

            var (skeleton, clip) = CreateForwardWalkClip();

            // 1. Free passage driven exclusively by RootMotionExtractor.SampleRelativeAdvance across multiple cycles
            var freePos = RunRootMotionSegment(courtyard, spawn, gate, skeleton, clip, closeGate: false, reopenAtStep: -1, out var freeMaxSingleStep);
            Assert.True(freePos.Z < spawn.Z - 6.0f, $"Expected free root-motion advance > 6m, got {spawn.Z - freePos.Z:F2}m.");
            Assert.True(freeMaxSingleStep < 0.15f);

            // 2. Blocked passage: gate closed on physics, then reopened at step 90.
            // Policy: clip phase advances normally during collision refusal without accumulating displacement debt.
            var blockedPos = RunRootMotionSegment(courtyard, spawn, gate, skeleton, clip, closeGate: true, reopenAtStep: 90, out var postReopenMaxStep);
            // Before reopen, body cannot tunnel through gate at Z=3.0; after reopen, single-step advance has NO accumulated jump!
            Assert.True(postReopenMaxStep < 0.15f, $"Refused root motion must not jump on reopen (observed max step {postReopenMaxStep:F3}m).");
            Assert.True(blockedPos.Z > freePos.Z + 1.0f, "Blocked run must lag behind free run because refused displacement is discarded, not banked.");
            Assert.True(blockedPos.Z < 2.5f, $"After gate reopens at Z=3.0, character resumes advancing through doorway (Z={blockedPos.Z:F2}).");

            // 3. Animation-free control path: region loads and simulates CharacterController without creating any Skeleton/Clip
            using var noRigPhysics = BuildCourtyardPhysics(courtyard, out _);
            var noRigChar = new CharacterController(noRigPhysics, new CharacterControllerSettings
            {
                Radius = 0.4f,
                Height = 1.8f,
                MaxStepHeight = 0.35f,
                MaxSlopeDegrees = 45f
            }, spawn);
            for (var s = 0; s < 30; s++)
            {
                noRigChar.Step(new CharacterInput(new Vector2(0f, -4f), false), FixedDt);
                noRigPhysics.Step(FixedDt);
            }
            Assert.True(noRigChar.State.Position.Z < spawn.Z - 1.5f);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static Vector3 RunRootMotionSegment(
        CookedWorldRegion courtyard,
        Vector3 spawn,
        CookedRegionEntity gate,
        Skeleton skeleton,
        AnimationClip clip,
        bool closeGate,
        int reopenAtStep,
        out float maxStepAfterReopen)
    {
        using var physics = BuildCourtyardPhysics(courtyard, out _);
        PhysicsStaticId gateBody = default;
        if (closeGate)
        {
            // Place a temporary blocking door across the direct corridor right in front of spawn
            var gateSize = (Vector3)gate.WorldBoundsMax - (Vector3)gate.WorldBoundsMin;
            var gateCenter = new Vector3(0f, 1.5f, 3.0f);
            gateBody = physics.AddStaticBox(gateSize, gateCenter);
        }

        var character = new CharacterController(physics, new CharacterControllerSettings
        {
            Radius = 0.4f,
            Height = 1.8f,
            MaxStepHeight = 0.35f,
            MaxSlopeDegrees = 45f
        }, spawn);

        var clipTime = 0f;
        var yaw = 0f;
        maxStepAfterReopen = 0f;

        for (var step = 0; step < 150; step++)
        {
            if (closeGate && step == reopenAtStep && gateBody.IsValid)
            {
                physics.RemoveStatic(gateBody);
                gateBody = default;
            }

            var before = character.State.Position;
            var delta = RootMotionExtractor.SampleRelativeAdvance(
                skeleton, clip, rootJointIndex: 0, startTime: clipTime, deltaTime: FixedDt, loop: true, out clipTime);

            // Apply extracted root motion exactly once rotated by current yaw; zero extra steering added.
            var worldDelta = Vector3.Transform(delta.TranslationDelta, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
            yaw += delta.YawDeltaRadians;

            var desiredVelocity = new Vector2(worldDelta.X / FixedDt, worldDelta.Z / FixedDt);
            character.Step(new CharacterInput(desiredVelocity, false), FixedDt);
            physics.Step(FixedDt);

            var after = character.State.Position;
            var actualStepDist = Vector3.Distance(before, after);

            if (closeGate && step < reopenAtStep)
            {
                // Must never tunnel past the closed door at z = 3.0 + half-thickness 0.4 = 3.4
                Assert.True(after.Z >= 3.3f, $"Character tunneled through closed gate at step {step}: Z={after.Z:F3}");
            }
            if (!closeGate || step >= reopenAtStep)
            {
                if (actualStepDist > maxStepAfterReopen)
                    maxStepAfterReopen = actualStepDist;
            }
        }

        return character.State.Position;
    }

    private static PhysicsWorld BuildCourtyardPhysics(CookedWorldRegion courtyard, out int staticCount)
    {
        var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        staticCount = 0;
        foreach (var e in courtyard.Entities)
        {
            if (!e.HasCollision)
                continue;
            var size = (Vector3)e.WorldBoundsMax - (Vector3)e.WorldBoundsMin;
            var center = ((Vector3)e.WorldBoundsMin + (Vector3)e.WorldBoundsMax) * 0.5f;
            physics.AddStaticBox(Vector3.Max(size, new Vector3(0.05f)), center);
            staticCount++;
        }
        return physics;
    }
}
