using Smoke.Animation;
using Smoke.Physics;
using System.Diagnostics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class RootMotionTraversalTests(ITestOutputHelper output)
{
    private const float PositionTolerance = 1e-4f;
    private const float AngleTolerance = 1e-4f;

    #region Independent Geometric Oracle & Synthetic Fixtures

    private static Skeleton CreateSingleRootSkeleton(JointTransform? restPose = null) =>
        new(
            ["Root"],
            [-1],
            [restPose ?? JointTransform.Identity],
            [Matrix4x4.Identity]);

    private static Skeleton CreateHierarchySkeleton(bool rootAtIndexOne = false)
    {
        if (!rootAtIndexOne)
        {
            return new Skeleton(
                ["Root", "Spine"],
                [-1, 0],
                [JointTransform.Identity, new JointTransform(new Vector3(0f, 1.2f, 0f), Quaternion.Identity, Vector3.One)],
                [Matrix4x4.Identity, Matrix4x4.Identity]);
        }

        return new Skeleton(
            ["Spine", "Root"],
            [1, -1],
            [new JointTransform(new Vector3(0f, 1.2f, 0f), Quaternion.Identity, Vector3.One), JointTransform.Identity],
            [Matrix4x4.Identity, Matrix4x4.Identity]);
    }

    private static Vector4 YawQuaternionVec4(float yawRadians, bool negate = false)
    {
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRadians);
        if (negate)
            q = -q;
        return new Vector4(q.X, q.Y, q.Z, q.W);
    }

    private static AnimationClip CreateStraightClip(
        string name = "Straight1s",
        int jointCount = 1,
        int rootJointIndex = 0,
        float duration = 1f,
        Vector3 totalDisplacement = default)
    {
        if (totalDisplacement == default)
            totalDisplacement = new Vector3(0f, 0f, 2f);

        var track = new AnimationTrack(
            rootJointIndex,
            AnimationPath.Translation,
            AnimationInterpolation.Linear,
            [0f, duration],
            [Vector4.Zero, new Vector4(totalDisplacement, 0f)]);
        return new AnimationClip(name, jointCount, [track]);
    }

    private static AnimationClip CreateQuarterTurnClip(
        string name = "QuarterTurn1s",
        int jointCount = 1,
        int rootJointIndex = 0,
        float duration = 1f,
        Vector3 initialOffset = default,
        float initialYaw = 0f,
        float verticalDelta = 0f,
        AnimationTrack[]? extraTracks = null)
    {
        var rot0 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, initialYaw);
        var localEnd = new Vector3(0f, verticalDelta, 1f);
        var endPos = initialOffset + Vector3.Transform(localEnd, rot0);

        var transTrack = new AnimationTrack(
            rootJointIndex,
            AnimationPath.Translation,
            AnimationInterpolation.Linear,
            [0f, duration],
            [new Vector4(initialOffset, 0f), new Vector4(endPos, 0f)]);

        var rotTrack = new AnimationTrack(
            rootJointIndex,
            AnimationPath.Rotation,
            AnimationInterpolation.Linear,
            [0f, duration],
            [YawQuaternionVec4(initialYaw), YawQuaternionVec4(initialYaw + MathF.PI * 0.5f)]);

        if (extraTracks is null || extraTracks.Length == 0)
            return new AnimationClip(name, jointCount, [transTrack, rotTrack]);

        var all = new AnimationTrack[2 + extraTracks.Length];
        all[0] = transTrack;
        all[1] = rotTrack;
        Array.Copy(extraTracks, 0, all, 2, extraTracks.Length);
        return new AnimationClip(name, jointCount, all);
    }

    /// <summary>
    /// Independent slow oracle: uses System.Numerics Quaternion.CreateFromAxisAngle + Vector3.Transform
    /// directly without calling RootMotionExtractor.Compose or SampleRelativeAdvance.
    /// </summary>
    private static (Vector3 Translation, float Yaw) OracleApplyDelta(
        Vector3 worldPos,
        float worldYaw,
        Vector3 localTranslation,
        float localYaw)
    {
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, worldYaw);
        var nextPos = worldPos + Vector3.Transform(localTranslation, q);
        var nextYaw = OracleWrapAngle(worldYaw + localYaw);
        return (nextPos, nextYaw);
    }

    private static (Vector3 Translation, float Yaw) OracleSampleRelativeLoop(
        Skeleton skeleton,
        AnimationClip clip,
        int rootJointIndex,
        float startTime,
        float deltaTime)
    {
        var duration = clip.Duration;
        var rest = skeleton.RestPose[rootJointIndex];
        var s = startTime % duration;
        var wraps = (int)Math.Floor(((double)s + deltaTime) / duration);
        var end = (float)(((double)s + deltaTime) - wraps * (double)duration);

        static (Vector3 T, float Y) Segment(AnimationClip c, int root, in JointTransform r, float t0, float t1)
        {
            var p0 = c.SampleSingleJoint(root, t0, in r);
            var p1 = c.SampleSingleJoint(root, t1, in r);
            var fwd0 = Vector3.Transform(Vector3.UnitZ, p0.Rotation);
            var fwd1 = Vector3.Transform(Vector3.UnitZ, p1.Rotation);
            var yaw0 = MathF.Atan2(fwd0.X, fwd0.Z);
            var yaw1 = MathF.Atan2(fwd1.X, fwd1.Z);
            var invQ0 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -yaw0);
            var localTrans = Vector3.Transform(p1.Translation - p0.Translation, invQ0);
            return (localTrans, OracleWrapAngle(yaw1 - yaw0));
        }

        if (wraps == 0)
            return Segment(clip, rootJointIndex, in rest, s, end);

        var pos = Vector3.Zero;
        var yaw = 0f;

        var tail = Segment(clip, rootJointIndex, in rest, s, duration);
        (pos, yaw) = OracleApplyDelta(pos, yaw, tail.T, tail.Y);

        var full = Segment(clip, rootJointIndex, in rest, 0f, duration);
        for (var c = 0; c < wraps - 1; c++)
            (pos, yaw) = OracleApplyDelta(pos, yaw, full.T, full.Y);

        var head = Segment(clip, rootJointIndex, in rest, 0f, end);
        (pos, yaw) = OracleApplyDelta(pos, yaw, head.T, head.Y);
        return (pos, yaw);
    }

    private static float OracleWrapAngle(float radians)
    {
        var wrapped = Math.IEEERemainder(radians, Math.Tau);
        if (wrapped <= -Math.PI)
            wrapped += Math.Tau;
        return (float)wrapped;
    }

    private static float AngularDistance(float a, float b) => MathF.Abs(OracleWrapAngle(a - b));

    private static void AssertPoseClose(
        Vector3 expectedPos,
        float expectedYaw,
        Vector3 actualPos,
        float actualYaw,
        float posTol = PositionTolerance,
        float angleTol = AngleTolerance,
        string? context = null)
    {
        var posErr = Vector3.Distance(expectedPos, actualPos);
        var angErr = AngularDistance(expectedYaw, actualYaw);
        var prefix = string.IsNullOrEmpty(context) ? string.Empty : $"{context} | ";
        Assert.True(
            posErr <= posTol,
            $"{prefix}Position mismatch: expected={expectedPos}, actual={actualPos}, err={posErr:E3} > tol={posTol:E3}");
        Assert.True(
            angErr <= angleTol,
            $"{prefix}Yaw mismatch: expected={expectedYaw:F6}, actual={actualYaw:F6}, err={angErr:E3} > tol={angleTol:E3}");
    }

    #endregion

    #region 1. Legacy SampleDelta Characterization & Geometric Convention

    [Fact]
    public void LegacySampleDeltaAmbiguityAndAuthoredSpaceVsRelativeAdvanceAreDistinct()
    {
        var skeleton = CreateSingleRootSkeleton();
        var straight = CreateStraightClip();

        // Legacy SampleDelta cannot distinguish 0 cycles from 1 full cycle when previousTime == currentTime.
        var legacySameTimestamp = RootMotionExtractor.SampleDelta(skeleton, straight, 0, 0.25f, 0.25f, loop: true, [], []);
        Assert.Equal(Vector3.Zero, legacySameTimestamp.TranslationDelta);
        Assert.Equal(0f, legacySameTimestamp.YawDeltaRadians);

        // SampleRelativeAdvance explicitly distinguishes a 1-second full-cycle advance from 0.25s.
        var fullCycle = RootMotionExtractor.SampleRelativeAdvance(skeleton, straight, 0, 0.25f, 1f, loop: true, out var endTime);
        AssertPoseClose(new Vector3(0f, 0f, 2f), 0f, fullCycle.TranslationDelta, fullCycle.YawDeltaRadians);
        Assert.Equal(0.25f, endTime, 5);

        // On a curved clip wrapping once (0.75s -> 0.25s), legacy SampleDelta sums authored vectors without rotating head by tail yaw.
        var curved = CreateQuarterTurnClip();
        var legacyWrap = RootMotionExtractor.SampleDelta(skeleton, curved, 0, 0.75f, 0.25f, loop: true, [], []);
        var relativeWrap = RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, 0.75f, 0.5f, loop: true, out var wrapEnd);
        Assert.Equal(0.25f, wrapEnd, 5);

        // Authored-space sum stays purely along +Z (0, 0, 0.5), whereas relative-frame motion rotates both tail and head.
        Assert.True(MathF.Abs(legacyWrap.TranslationDelta.X) < 1e-6f);
        Assert.True(MathF.Abs(legacyWrap.TranslationDelta.Z - 0.5f) < 1e-5f);
        Assert.True(Vector3.Distance(legacyWrap.TranslationDelta, relativeWrap.TranslationDelta) > 0.1f);
    }

    [Fact]
    public void GeometricConventionMatchesSystemNumericsBasisVectors()
    {
        var halfPi = MathF.PI * 0.5f;
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, halfPi);

        // Confirm right-handed +Y rotation sign on UnitZ and UnitX.
        Assert.True(Vector3.Distance(Vector3.UnitX, Vector3.Transform(Vector3.UnitZ, q)) < 1e-6f);
        Assert.True(Vector3.Distance(-Vector3.UnitZ, Vector3.Transform(Vector3.UnitX, q)) < 1e-6f);

        // Compose(A, B): A moves +1 Z and turns +90 deg; B moves +1 Z locally -> world +1 X; B moves +1 X locally -> world -1 Z.
        var a = new RootMotionDelta(Vector3.UnitZ, halfPi);
        var bForward = new RootMotionDelta(Vector3.UnitZ, 0f);
        var composedForward = RootMotionExtractor.Compose(a, bForward);
        var oracleForward = OracleApplyDelta(a.TranslationDelta, a.YawDeltaRadians, bForward.TranslationDelta, bForward.YawDeltaRadians);
        AssertPoseClose(oracleForward.Translation, oracleForward.Yaw, composedForward.TranslationDelta, composedForward.YawDeltaRadians);
        AssertPoseClose(new Vector3(1f, 0f, 1f), halfPi, composedForward.TranslationDelta, composedForward.YawDeltaRadians);

        var bRight = new RootMotionDelta(Vector3.UnitX, 0f);
        var composedRight = RootMotionExtractor.Compose(a, bRight);
        var oracleRight = OracleApplyDelta(a.TranslationDelta, a.YawDeltaRadians, bRight.TranslationDelta, bRight.YawDeltaRadians);
        AssertPoseClose(oracleRight.Translation, oracleRight.Yaw, composedRight.TranslationDelta, composedRight.YawDeltaRadians);
        AssertPoseClose(Vector3.Zero, halfPi, composedRight.TranslationDelta, composedRight.YawDeltaRadians);
    }

    #endregion

    #region 5. Verifiable Mathematical Cases (A-E)

    [Fact]
    public void CaseA_StraightLineLoopNonLoopAndSingleWrap()
    {
        var skeleton = CreateSingleRootSkeleton();
        var clip = CreateStraightClip(totalDisplacement: new Vector3(0f, 0f, 2f));

        var loop25 = RootMotionExtractor.SampleRelativeAdvance(skeleton, clip, 0, 0f, 2.5f, loop: true, out var endLoop25);
        AssertPoseClose(new Vector3(0f, 0f, 5f), 0f, loop25.TranslationDelta, loop25.YawDeltaRadians);
        Assert.Equal(0.5f, endLoop25, 5);

        var nonLoop25 = RootMotionExtractor.SampleRelativeAdvance(skeleton, clip, 0, 0f, 2.5f, loop: false, out var endNonLoop25);
        AssertPoseClose(new Vector3(0f, 0f, 2f), 0f, nonLoop25.TranslationDelta, nonLoop25.YawDeltaRadians);
        Assert.Equal(1f, endNonLoop25, 5);

        var wrapNew = RootMotionExtractor.SampleRelativeAdvance(skeleton, clip, 0, 0.75f, 0.5f, loop: true, out var endWrap);
        var wrapLegacy = RootMotionExtractor.SampleDelta(skeleton, clip, 0, 0.75f, 0.25f, loop: true, [], []);
        AssertPoseClose(new Vector3(0f, 0f, 1f), 0f, wrapNew.TranslationDelta, wrapNew.YawDeltaRadians);
        AssertPoseClose(wrapLegacy.TranslationDelta, wrapLegacy.YawDeltaRadians, wrapNew.TranslationDelta, wrapNew.YawDeltaRadians);
        Assert.Equal(0.25f, endWrap, 5);
    }

    [Fact]
    public void CaseB_QuarterTurnCurveComposesCorrectlyAcrossCycles()
    {
        var skeleton = CreateSingleRootSkeleton();
        var clip = CreateQuarterTurnClip();
        var halfPi = MathF.PI * 0.5f;

        var cases = new (float Delta, Vector3 ExpectedPos, float ExpectedYaw, float ExpectedEndTime)[]
        {
            (1.0f, new Vector3(0f, 0f, 1f), halfPi, 0f),
            (2.0f, new Vector3(1f, 0f, 1f), MathF.PI, 0f),
            (2.5f, new Vector3(1f, 0f, 0.5f), -0.75f * MathF.PI, 0.5f),
            (4.0f, Vector3.Zero, 0f, 0f),
        };

        foreach (var (delta, expectedPos, expectedYaw, expectedEndTime) in cases)
        {
            var actual = RootMotionExtractor.SampleRelativeAdvance(skeleton, clip, 0, 0f, delta, loop: true, out var endTime);
            var oracle = OracleSampleRelativeLoop(skeleton, clip, 0, 0f, delta);

            output.WriteLine(
                $"Curve delta={delta:F1}s | expected=({expectedPos.X:F4}, {expectedPos.Y:F4}, {expectedPos.Z:F4}) yaw={expectedYaw:F4} " +
                $"| actual=({actual.TranslationDelta.X:F4}, {actual.TranslationDelta.Y:F4}, {actual.TranslationDelta.Z:F4}) yaw={actual.YawDeltaRadians:F4} end={endTime:F4}");

            AssertPoseClose(expectedPos, expectedYaw, actual.TranslationDelta, actual.YawDeltaRadians, context: $"delta={delta}");
            AssertPoseClose(oracle.Translation, oracle.Yaw, actual.TranslationDelta, actual.YawDeltaRadians, context: $"oracle delta={delta}");
            Assert.Equal(expectedEndTime, endTime, 5);
        }
    }

    [Fact]
    public void CaseC_OffsetOriginGlobalRotationNonZeroRootIndexAndAnimatedChildAreInvariant()
    {
        var baseSkeleton = CreateSingleRootSkeleton();
        var baseClip = CreateQuarterTurnClip("Base");

        var offsetClip = CreateQuarterTurnClip("Offset", initialOffset: new Vector3(5f, 2f, -3f));
        var rotatedClip = CreateQuarterTurnClip(
            "GlobalRotated",
            initialOffset: new Vector3(-4f, 1.5f, 7f),
            initialYaw: 2.1f);

        // Root at index 1 with an animated child at index 0.
        var hierarchySkeleton = CreateHierarchySkeleton(rootAtIndexOne: true);
        var childTrans = new AnimationTrack(
            0,
            AnimationPath.Translation,
            AnimationInterpolation.Linear,
            [0f, 1f],
            [new Vector4(0f, 1.2f, 0f, 0f), new Vector4(10f, 5f, -8f, 0f)]);
        var childRot = new AnimationTrack(
            0,
            AnimationPath.Rotation,
            AnimationInterpolation.Linear,
            [0f, 1f],
            [YawQuaternionVec4(0f), YawQuaternionVec4(1.7f)]);
        var hierarchyClip = CreateQuarterTurnClip(
            "HierarchyRoot1",
            jointCount: 2,
            rootJointIndex: 1,
            initialOffset: new Vector3(3f, -1f, 2f),
            initialYaw: -1.1f,
            extraTracks: [childTrans, childRot]);

        foreach (var (start, delta) in new[] { (0f, 0.5f), (0f, 1f), (0.25f, 2.5f), (0f, 4f) })
        {
            var expected = RootMotionExtractor.SampleRelativeAdvance(baseSkeleton, baseClip, 0, start, delta, loop: true, out var expectedEnd);
            var actualOffset = RootMotionExtractor.SampleRelativeAdvance(baseSkeleton, offsetClip, 0, start, delta, loop: true, out var offsetEnd);
            var actualRotated = RootMotionExtractor.SampleRelativeAdvance(baseSkeleton, rotatedClip, 0, start, delta, loop: true, out var rotatedEnd);
            var actualHierarchy = RootMotionExtractor.SampleRelativeAdvance(hierarchySkeleton, hierarchyClip, 1, start, delta, loop: true, out var hierEnd);

            AssertPoseClose(expected.TranslationDelta, expected.YawDeltaRadians, actualOffset.TranslationDelta, actualOffset.YawDeltaRadians, context: $"offset start={start} delta={delta}");
            AssertPoseClose(expected.TranslationDelta, expected.YawDeltaRadians, actualRotated.TranslationDelta, actualRotated.YawDeltaRadians, context: $"rotated start={start} delta={delta}");
            AssertPoseClose(expected.TranslationDelta, expected.YawDeltaRadians, actualHierarchy.TranslationDelta, actualHierarchy.YawDeltaRadians, context: $"hierarchy start={start} delta={delta}");
            Assert.Equal(expectedEnd, offsetEnd, 5);
            Assert.Equal(expectedEnd, rotatedEnd, 5);
            Assert.Equal(expectedEnd, hierEnd, 5);
        }
    }

    [Fact]
    public void CaseD_VerticalMotionIsUnaffectedByYawAndStripHorizontalPreservesHeightAndOtherJoints()
    {
        var skeleton = CreateHierarchySkeleton(rootAtIndexOne: false);
        var ascending = CreateQuarterTurnClip("Ascend", jointCount: 2, rootJointIndex: 0, verticalDelta: 0.75f);
        var descending = CreateQuarterTurnClip("Descend", jointCount: 2, rootJointIndex: 0, verticalDelta: -0.5f);

        var asc4 = RootMotionExtractor.SampleRelativeAdvance(skeleton, ascending, 0, 0f, 4f, loop: true, out _);
        AssertPoseClose(new Vector3(0f, 3f, 0f), 0f, asc4.TranslationDelta, asc4.YawDeltaRadians);

        var desc25 = RootMotionExtractor.SampleRelativeAdvance(skeleton, descending, 0, 0f, 2.5f, loop: true, out _);
        AssertPoseClose(new Vector3(1f, -1.25f, 0.5f), -0.75f * MathF.PI, desc25.TranslationDelta, desc25.YawDeltaRadians);

        var pose = skeleton.RestPose.ToArray();
        ascending.Sample(0.5f, pose);
        var originalSpine = pose[1];
        var originalRootY = pose[0].Translation.Y;
        var originalRootRot = pose[0].Rotation;

        RootMotionExtractor.StripHorizontalRootTranslation(pose, 0);
        Assert.Equal(0f, pose[0].Translation.X);
        Assert.Equal(originalRootY, pose[0].Translation.Y);
        Assert.Equal(0f, pose[0].Translation.Z);
        Assert.Equal(originalRootRot, pose[0].Rotation);
        Assert.Equal(originalSpine, pose[1]);
    }

    [Fact]
    public void CaseE_BoundaryConditionsDegenerateYawAndValidation()
    {
        var skeleton = CreateSingleRootSkeleton();

        // Zero-duration / empty clip.
        var emptyClip = new AnimationClip("Empty", 1, ReadOnlySpan<AnimationTrack>.Empty);
        var emptyDelta = RootMotionExtractor.SampleRelativeAdvance(skeleton, emptyClip, 0, 0.5f, 2f, loop: true, out var emptyEnd);
        Assert.Equal(default, emptyDelta);
        Assert.Equal(0f, emptyEnd);

        // Rotation-only track (rest translation used).
        var rotOnlyClip = new AnimationClip(
            "RotOnly",
            1,
            [new AnimationTrack(0, AnimationPath.Rotation, AnimationInterpolation.Linear, [0f, 1f], [YawQuaternionVec4(0f), YawQuaternionVec4(MathF.PI * 0.5f)])]);
        var rotOnly = RootMotionExtractor.SampleRelativeAdvance(skeleton, rotOnlyClip, 0, 0f, 2f, loop: true, out var rotOnlyEnd);
        AssertPoseClose(Vector3.Zero, MathF.PI, rotOnly.TranslationDelta, rotOnly.YawDeltaRadians);
        Assert.Equal(0f, rotOnlyEnd);

        // Translation-only track with rotated rest pose (rest yaw rotates authored translation into local frame).
        var rotatedRestSkeleton = CreateSingleRootSkeleton(new JointTransform(
            new Vector3(10f, 0f, 0f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f),
            Vector3.One));
        var transOnly = CreateStraightClip("TransOnly", totalDisplacement: new Vector3(2f, 0f, 0f)); // +2 X is forward when rest yaw is +pi/2.
        var transOnlyDelta = RootMotionExtractor.SampleRelativeAdvance(rotatedRestSkeleton, transOnly, 0, 0f, 1f, loop: true, out _);
        AssertPoseClose(new Vector3(0f, 0f, 2f), 0f, transOnlyDelta.TranslationDelta, transOnlyDelta.YawDeltaRadians);

        // No root track (only child track on 2-joint skeleton).
        var hierarchy = CreateHierarchySkeleton(rootAtIndexOne: false);
        var childOnlyClip = new AnimationClip(
            "ChildOnly",
            2,
            [new AnimationTrack(1, AnimationPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [Vector4.Zero, new Vector4(0f, 0f, 5f, 0f)])]);
        var noRootDelta = RootMotionExtractor.SampleRelativeAdvance(hierarchy, childOnlyClip, 0, 0f, 2.5f, loop: true, out var noRootEnd);
        Assert.Equal(default, noRootDelta);
        Assert.Equal(0.5f, noRootEnd, 5);

        // Exact start=duration, delta=0, seam values just before/after 1.0, and non-zero start exact 1-cycle wrap.
        var curve = CreateQuarterTurnClip();
        var atDurationZero = RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 0, 1f, 0f, loop: true, out var atDurEnd);
        Assert.Equal(default, atDurationZero);
        Assert.Equal(0f, atDurEnd);

        var nonLoopAtEnd = RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 0, 1f, 0.5f, loop: false, out var nonLoopEnd);
        Assert.Equal(default, nonLoopAtEnd);
        Assert.Equal(1f, nonLoopEnd);

        var justBeforeSeam = MathF.BitDecrement(1f);
        var acrossSeam = RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 0, justBeforeSeam, 0.25f, loop: true, out var acrossSeamEnd);
        var oracleSeam = OracleSampleRelativeLoop(skeleton, curve, 0, justBeforeSeam, 0.25f);
        AssertPoseClose(oracleSeam.Translation, oracleSeam.Yaw, acrossSeam.TranslationDelta, acrossSeam.YawDeltaRadians);
        Assert.InRange(acrossSeamEnd, 0.2499f, 0.2501f);

        var exactOneCycleNonZeroStart = RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 0, 0.75f, 1f, loop: true, out var oneCycleEnd);
        var twoHalvesA = RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 0, 0.75f, 0.5f, loop: true, out var midEnd);
        var twoHalvesB = RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 0, midEnd, 0.5f, loop: true, out var finalEnd);
        var composedHalves = RootMotionExtractor.Compose(twoHalvesA, twoHalvesB);
        AssertPoseClose(composedHalves.TranslationDelta, composedHalves.YawDeltaRadians, exactOneCycleNonZeroStart.TranslationDelta, exactOneCycleNonZeroStart.YawDeltaRadians);
        Assert.Equal(0.75f, oneCycleEnd, 5);
        Assert.Equal(0.75f, finalEnd, 5);

        // Quaternion sign equivalence (q vs -q) and ±pi cut stability.
        var piPos = new AnimationClip(
            "PiPos",
            1,
            [new AnimationTrack(0, AnimationPath.Rotation, AnimationInterpolation.Linear, [0f, 1f], [YawQuaternionVec4(MathF.PI - 0.1f), YawQuaternionVec4(-MathF.PI + 0.1f, negate: true)])]);
        var piNeg = new AnimationClip(
            "PiNeg",
            1,
            [new AnimationTrack(0, AnimationPath.Rotation, AnimationInterpolation.Linear, [0f, 1f], [YawQuaternionVec4(MathF.PI - 0.1f, negate: true), YawQuaternionVec4(-MathF.PI + 0.1f)])]);
        var dPos = RootMotionExtractor.SampleRelativeAdvance(skeleton, piPos, 0, 0f, 1f, loop: true, out _);
        var dNeg = RootMotionExtractor.SampleRelativeAdvance(skeleton, piNeg, 0, 0f, 1f, loop: true, out _);
        AssertPoseClose(Vector3.Zero, 0.2f, dPos.TranslationDelta, dPos.YawDeltaRadians);
        AssertPoseClose(dPos.TranslationDelta, dPos.YawDeltaRadians, dNeg.TranslationDelta, dNeg.YawDeltaRadians);

        // Degenerate forward vector (+Z pitched 90 degrees straight up): yaw falls back to +X projection cleanly.
        var pitchUp = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI * 0.5f);
        var pitchedStart = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.3f) * pitchUp;
        var pitchedEnd = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.1f) * pitchUp;
        var pitchedClip = new AnimationClip(
            "PitchedUp",
            1,
            [new AnimationTrack(
                0,
                AnimationPath.Rotation,
                AnimationInterpolation.Linear,
                [0f, 1f],
                [new Vector4(pitchedStart.X, pitchedStart.Y, pitchedStart.Z, pitchedStart.W),
                 new Vector4(pitchedEnd.X, pitchedEnd.Y, pitchedEnd.Z, pitchedEnd.W)])]);
        var pitchedDelta = RootMotionExtractor.SampleRelativeAdvance(skeleton, pitchedClip, 0, 0f, 1f, loop: true, out _);
        Assert.True(float.IsFinite(pitchedDelta.YawDeltaRadians));
        Assert.True(AngularDistance(0.8f, pitchedDelta.YawDeltaRadians) < 1e-3f);

        // Small non-zero yaw and cancelling turns (no unstable division near zero).
        var tinyYawClip = new AnimationClip(
            "TinyYaw",
            1,
            [
                new AnimationTrack(0, AnimationPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [Vector4.Zero, new Vector4(0f, 0f, 1f, 0f)]),
                new AnimationTrack(0, AnimationPath.Rotation, AnimationInterpolation.Linear, [0f, 1f], [YawQuaternionVec4(0f), YawQuaternionVec4(1e-5f)]),
            ]);
        var tinyDelta = RootMotionExtractor.SampleRelativeAdvance(skeleton, tinyYawClip, 0, 0f, 10f, loop: true, out _);
        Assert.True(float.IsFinite(tinyDelta.TranslationDelta.Length()));
        Assert.InRange(tinyDelta.TranslationDelta.Z, 9.999f, 10.001f);

        // Validation errors.
        Assert.Throws<ArgumentNullException>(() => RootMotionExtractor.SampleRelativeAdvance(null!, curve, 0, 0f, 1f, true, out _));
        Assert.Throws<ArgumentNullException>(() => RootMotionExtractor.SampleRelativeAdvance(skeleton, null!, 0, 0f, 1f, true, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, -1, 0f, 1f, true, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 1, 0f, 1f, true, out _));
        Assert.Throws<ArgumentException>(() => RootMotionExtractor.SampleRelativeAdvance(hierarchy, childOnlyClip, 1, 0f, 1f, true, out _)); // non-root joint
        Assert.Throws<ArgumentException>(() => RootMotionExtractor.SampleRelativeAdvance(hierarchy, curve, 0, 0f, 1f, true, out _)); // mismatched jointCount
        Assert.Throws<ArgumentOutOfRangeException>(() => RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 0, -0.1f, 1f, true, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 0, 0f, -0.1f, true, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 0, float.NaN, 1f, true, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 0, 0f, float.PositiveInfinity, true, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => RootMotionExtractor.SampleRelativeAdvance(skeleton, curve, 0, 0f, (RootMotionExtractor.MaxLoopCycles + 100f), true, out _));
    }

    [Fact]
    public void OneMillionStraightCyclesCompletesExactlyWithoutIterationPerCycle()
    {
        var skeleton = CreateSingleRootSkeleton();
        var straight = CreateStraightClip(totalDisplacement: new Vector3(0f, 0f, 2f));

        var result = RootMotionExtractor.SampleRelativeAdvance(skeleton, straight, 0, 0f, 1_000_000f, loop: true, out var endTime);
        Assert.Equal(new Vector3(0f, 0f, 2_000_000f), result.TranslationDelta);
        Assert.Equal(0f, result.YawDeltaRadians);
        Assert.Equal(0f, endTime);
    }

    #endregion

    #region 6. Cadence Independence & PR #28 Event Integration

    [Fact]
    public void CadenceIndependenceHoldsForExactBinaryFractionsStandardFpsAndIrregularPartitions()
    {
        var skeleton = CreateSingleRootSkeleton();
        var straight = CreateStraightClip("StraightCadence", totalDisplacement: new Vector3(0f, 0.25f, 2f));
        var curved = CreateQuarterTurnClip("CurvedCadence", verticalDelta: 0.5f);

        // 1. Exact binary fractions across 0, 1, and multiple seams, with non-zero start phase and rotated world origin.
        foreach (var initialWorldYaw in new[] { 0f, MathF.PI * 0.5f })
        {
            foreach (var (start, totalDelta, step) in new[]
            {
                (0.25f, 0.5f, 0.125f),
                (0.75f, 1.0f, 0.125f),
                (0.375f, 2.75f, 0.0625f),
            })
            {
                var single = RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, start, totalDelta, loop: true, out var singleEnd);
                var singleWorld = OracleApplyDelta(Vector3.Zero, initialWorldYaw, single.TranslationDelta, single.YawDeltaRadians);

                var stepPos = Vector3.Zero;
                var stepYaw = initialWorldYaw;
                var phase = start;
                var steps = (int)Math.Round(totalDelta / step);
                for (var i = 0; i < steps; i++)
                {
                    var d = RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, phase, step, loop: true, out phase);
                    (stepPos, stepYaw) = OracleApplyDelta(stepPos, stepYaw, d.TranslationDelta, d.YawDeltaRadians);
                }

                var oracle = OracleSampleRelativeLoop(skeleton, curved, 0, start, totalDelta);
                var oracleWorld = OracleApplyDelta(Vector3.Zero, initialWorldYaw, oracle.Translation, oracle.Yaw);

                var ctx = $"binary worldYaw={initialWorldYaw:F2} start={start} delta={totalDelta} step={step}";
                AssertPoseClose(singleWorld.Translation, singleWorld.Yaw, stepPos, stepYaw, 2e-4f, 2e-4f, ctx);
                AssertPoseClose(oracleWorld.Translation, oracleWorld.Yaw, singleWorld.Translation, singleWorld.Yaw, 2e-4f, 2e-4f, ctx);
                Assert.Equal(singleEnd, phase, 4);
            }
        }

        // 2. Representative 30, 60, and 120 Hz cadences over common simulated duration (2.5 s) from non-zero phase.
        const float startFps = 0.25f;
        const float durationFps = 2.5f;
        var refSingle = RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, startFps, durationFps, loop: true, out _);
        var refWorld = OracleApplyDelta(Vector3.Zero, MathF.PI * 0.5f, refSingle.TranslationDelta, refSingle.YawDeltaRadians);

        foreach (var fps in new[] { 30, 60, 120 })
        {
            var dt = 1f / fps;
            var totalSteps = (int)Math.Round(durationFps * fps);
            var pos = Vector3.Zero;
            var yaw = MathF.PI * 0.5f;
            var phase = startFps;
            for (var i = 0; i < totalSteps; i++)
            {
                var d = RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, phase, dt, loop: true, out phase);
                (pos, yaw) = OracleApplyDelta(pos, yaw, d.TranslationDelta, d.YawDeltaRadians);
            }

            // Margin accounts for float32 1/fps rounding accumulated across up to 300 steps (~1e-3 m / rad).
            AssertPoseClose(refWorld.Translation, refWorld.Yaw, pos, yaw, 2e-3f, 2e-3f, $"fps={fps} start={startFps} delta={durationFps}");
        }

        // 3. Irregular partitions with fixed seed and exact tick total on both straight and curved+height clips.
        const int seed = 1337;
        const int ticksPerSecond = 64; // exact binary fraction (1/64 s)
        const int totalTicks = 224;    // 3.5 seconds
        var rng = new Random(seed);
        var partition = new List<int>();
        var remaining = totalTicks;
        while (remaining > 0)
        {
            var chunk = Math.Min(remaining, rng.Next(1, 33));
            partition.Add(chunk);
            remaining -= chunk;
        }

        foreach (var clip in new[] { straight, curved })
        {
            const float startPhase = 0.1875f; // 12/64 s
            var totalSeconds = (float)totalTicks / ticksPerSecond;
            var single = RootMotionExtractor.SampleRelativeAdvance(skeleton, clip, 0, startPhase, totalSeconds, loop: true, out var singleEnd);
            var singleWorld = OracleApplyDelta(Vector3.Zero, 0.7f, single.TranslationDelta, single.YawDeltaRadians);

            var pos = Vector3.Zero;
            var yaw = 0.7f;
            var phase = startPhase;
            foreach (var chunk in partition)
            {
                var dt = (float)chunk / ticksPerSecond;
                var d = RootMotionExtractor.SampleRelativeAdvance(skeleton, clip, 0, phase, dt, loop: true, out phase);
                (pos, yaw) = OracleApplyDelta(pos, yaw, d.TranslationDelta, d.YawDeltaRadians);
            }

            var ctx = $"irregular seed={seed} clip={clip.Name} start={startPhase} total={totalSeconds}";
            AssertPoseClose(singleWorld.Translation, singleWorld.Yaw, pos, yaw, 5e-4f, 5e-4f, ctx);
            Assert.Equal(singleEnd, phase, 4);
        }
    }

    [Fact]
    public void MultiCycleRootMotionStaysSynchronizedWithPoseInjectionEvents()
    {
        var skeleton = CreateSingleRootSkeleton();
        var clip = CreateQuarterTurnClip("EventCurve1s");
        var events = new AnimationEventTrack(
        [
            new AnimationEvent(0.25f, "FootL"),
            new AnimationEvent(0.75f, "FootR"),
        ]);
        var spec = new PoseActionSpec(
            Name: "TurnLoop",
            Clip: clip,
            Site: PoseInjectionSite.FullBodyAction,
            Loops: true,
            Events: events);

        var singleHub = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(singleHub.TryInject(in spec));
        var pose = skeleton.RestPose.ToArray();
        var singleEvents = new PoseActionEvent[8];
        var singleEventCount = singleHub.StepAndApply(skeleton, 2.5f, Vector3.Zero, 0f, pose, singleEvents, out _, out _);
        var singleRoot = RootMotionExtractor.SampleRelativeAdvance(skeleton, clip, 0, 0f, 2.5f, loop: true, out var singleEndTime);

        var steppedHub = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(steppedHub.TryInject(in spec));
        var steppedEvents = new List<PoseActionEvent>();
        var stepBuf = new PoseActionEvent[8];
        var worldPos = Vector3.Zero;
        var worldYaw = 0f;
        var phase = 0f;
        for (var i = 0; i < 10; i++)
        {
            var count = steppedHub.StepAndApply(skeleton, 0.25f, worldPos, worldYaw, pose, stepBuf, out _, out _);
            for (var j = 0; j < count; j++)
                steppedEvents.Add(stepBuf[j]);

            var d = RootMotionExtractor.SampleRelativeAdvance(skeleton, clip, 0, phase, 0.25f, loop: true, out phase);
            (worldPos, worldYaw) = OracleApplyDelta(worldPos, worldYaw, d.TranslationDelta, d.YawDeltaRadians);
        }

        Assert.Equal(5, singleEventCount);
        Assert.Equal(singleEvents[..singleEventCount].ToArray(), steppedEvents);
        Assert.Equal(singleHub.ActiveActionPhase(PoseInjectionSite.FullBodyAction), singleEndTime, 5);
        Assert.Equal(steppedHub.ActiveActionPhase(PoseInjectionSite.FullBodyAction), phase, 5);
        AssertPoseClose(singleRoot.TranslationDelta, singleRoot.YawDeltaRadians, worldPos, worldYaw, 2e-4f, 2e-4f);
    }

    #endregion

    #region 7. Real Physics Demonstration (CharacterController + PhysicsWorld)

    private readonly record struct PhysicsStepTrace(
        int StepIndex,
        float PhaseAfter,
        Vector3 RequestedDelta,
        bool Accepted,
        Vector3 ObservedPosition);

    [Fact]
    public void PhysicsCapsuleFreeAdvanceBlockRecoveryAndCurvedWorldYaw()
    {
        var skeleton = CreateSingleRootSkeleton();
        var strideClip = CreateStraightClip("Walk1s", totalDisplacement: new Vector3(0f, 0f, 2f));
        var pose = skeleton.RestPose.ToArray();

        // Scenarios 1, 2, 3: Free advance -> wall block -> remove wall & recover without replaying blocked distance.
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        var wallId = world.AddStaticBox(new Vector3(4f, 3f, 0.2f), new Vector3(0f, 1.5f, 2.2f));
        using var body = new CharacterController(world, new CharacterControllerSettings(), Vector3.Zero);

        var trace = new List<PhysicsStepTrace>();
        var phase = 0f;
        var worldYaw = 0f;
        const float dt = 0.25f; // +0.5 m along +Z per step

        // Steps 0..2: Free advance (0 -> 0.5 -> 1.0 -> 1.5 m; capsule radius 0.35 m stays clear of wall face at z=2.1).
        for (var step = 0; step < 3; step++)
        {
            var delta = RootMotionExtractor.SampleRelativeAdvance(skeleton, strideClip, 0, phase, dt, loop: true, out phase);
            var worldDelta = Vector3.Transform(delta.TranslationDelta, Quaternion.CreateFromAxisAngle(Vector3.UnitY, worldYaw));
            var accepted = body.TryMoveAlong(body.State.Position + worldDelta, dt);

            // Pose root horizontal translation stripped so visual skeleton does not double-apply physics motion.
            strideClip.Sample(phase, pose);
            RootMotionExtractor.StripHorizontalRootTranslation(pose, 0);
            Assert.Equal(0f, pose[0].Translation.X);
            Assert.Equal(0f, pose[0].Translation.Z);

            trace.Add(new PhysicsStepTrace(step, phase, worldDelta, accepted, body.State.Position));
            Assert.True(accepted, $"Free step {step} should be accepted.");
        }
        AssertPoseClose(new Vector3(0f, 0f, 1.5f), 0f, body.State.Position, worldYaw);

        // Steps 3..4: Blocked by wall at z=2.2 (face z=2.1). Consumer policy: clock keeps advancing, refused delta is discarded.
        for (var step = 3; step < 5; step++)
        {
            var posBefore = body.State.Position;
            var delta = RootMotionExtractor.SampleRelativeAdvance(skeleton, strideClip, 0, phase, dt, loop: true, out phase);
            var worldDelta = Vector3.Transform(delta.TranslationDelta, Quaternion.CreateFromAxisAngle(Vector3.UnitY, worldYaw));
            var accepted = body.TryMoveAlong(posBefore + worldDelta, dt);
            trace.Add(new PhysicsStepTrace(step, phase, worldDelta, accepted, body.State.Position));

            Assert.False(accepted, $"Blocked step {step} must be refused by wall.");
            Assert.Equal(posBefore, body.State.Position); // Extractor never mutated physics body; wall kept capsule on allowed side.
            Assert.True(body.State.Position.Z < 2.1f);
        }

        // Remove wall and continue: next step applies only its own +0.5 m delta (no sudden +1.5 m catch-up jump).
        world.RemoveStatic(wallId);
        for (var step = 5; step < 7; step++)
        {
            var posBefore = body.State.Position;
            var delta = RootMotionExtractor.SampleRelativeAdvance(skeleton, strideClip, 0, phase, dt, loop: true, out phase);
            var worldDelta = Vector3.Transform(delta.TranslationDelta, Quaternion.CreateFromAxisAngle(Vector3.UnitY, worldYaw));
            var accepted = body.TryMoveAlong(posBefore + worldDelta, dt);
            trace.Add(new PhysicsStepTrace(step, phase, worldDelta, accepted, body.State.Position));

            Assert.True(accepted, $"Recovery step {step} should succeed after wall removal.");
            AssertPoseClose(posBefore + new Vector3(0f, 0f, 0.5f), 0f, body.State.Position, worldYaw);
        }
        // Final position is 1.5 + 0.5 + 0.5 = 2.5 m (the 2 blocked steps = 1.0 m were discarded, not replayed).
        AssertPoseClose(new Vector3(0f, 0f, 2.5f), 0f, body.State.Position, worldYaw);

        foreach (var entry in trace)
        {
            output.WriteLine(
                $"Physics step={entry.StepIndex} phase={entry.PhaseAfter:F2} req=({entry.RequestedDelta.X:F2},{entry.RequestedDelta.Y:F2},{entry.RequestedDelta.Z:F2}) " +
                $"accepted={entry.Accepted} pos=({entry.ObservedPosition.X:F2},{entry.ObservedPosition.Y:F2},{entry.ObservedPosition.Z:F2})");
        }

        // Scenario 4: Curved clip with non-zero initial world yaw (+90 deg -> facing +X) in open space using substeps.
        var curveClip = CreateQuarterTurnClip("TurnWalk1s");
        using var openWorld = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        using var curvedBody = new CharacterController(openWorld, new CharacterControllerSettings(), Vector3.Zero);
        var curvedYaw = MathF.PI * 0.5f;
        var curvedPhase = 0f;
        const float subDt = 0.125f; // 8 substeps per 1-second cycle

        for (var i = 0; i < 8; i++) // 1 full cycle: local (+0, 0, +1) rotated by initial world yaw +pi/2 => (+1, 0, 0)
        {
            var d = RootMotionExtractor.SampleRelativeAdvance(skeleton, curveClip, 0, curvedPhase, subDt, loop: true, out curvedPhase);
            var worldMove = Vector3.Transform(d.TranslationDelta, Quaternion.CreateFromAxisAngle(Vector3.UnitY, curvedYaw));
            Assert.True(curvedBody.TryMoveAlong(curvedBody.State.Position + worldMove, subDt));
            curvedYaw = OracleWrapAngle(curvedYaw + d.YawDeltaRadians);
        }

        // Facing +X initially, moving +1 local Z turns +90 deg to face -Z (yaw = pi) and ends at (+1, 0, 0).
        AssertPoseClose(new Vector3(1f, 0f, 0f), MathF.PI, curvedBody.State.Position, curvedYaw, 2e-3f, 2e-3f);
    }

    #endregion

    #region 8. Allocation Budget & Throughput Measurement

    [Fact]
    public void ExtractionAllocatesZeroManagedBytesAcrossSingleAndMillionCycleAdvances()
    {
        var skeleton = CreateSingleRootSkeleton();
        var straight = CreateStraightClip("BenchStraight", totalDisplacement: new Vector3(0f, 0f, 2f));
        var curved = CreateQuarterTurnClip("BenchCurve");
        const int warmupIterations = 20_000;
        const int measuredIterations = 100_000;

        Measure("Legacy SampleDelta straight (0 -> 0.5)", () =>
        {
            var sink = 0f;
            for (var i = 0; i < measuredIterations; i++)
            {
                var d = RootMotionExtractor.SampleDelta(skeleton, straight, 0, 0f, 0.5f, loop: false, [], []);
                sink += d.TranslationDelta.Z + d.YawDeltaRadians;
            }
            return sink;
        }, () =>
        {
            var sink = 0f;
            for (var i = 0; i < warmupIterations; i++)
                sink += RootMotionExtractor.SampleDelta(skeleton, straight, 0, 0f, 0.5f, loop: false, [], []).TranslationDelta.Z;
            return sink;
        });

        Measure("SampleRelativeAdvance straight (0 -> 0.5)", () =>
        {
            var sink = 0f;
            for (var i = 0; i < measuredIterations; i++)
            {
                var d = RootMotionExtractor.SampleRelativeAdvance(skeleton, straight, 0, 0f, 0.5f, loop: false, out var end);
                sink += d.TranslationDelta.Z + d.YawDeltaRadians + end;
            }
            return sink;
        }, () =>
        {
            var sink = 0f;
            for (var i = 0; i < warmupIterations; i++)
                sink += RootMotionExtractor.SampleRelativeAdvance(skeleton, straight, 0, 0f, 0.5f, loop: false, out _).TranslationDelta.Z;
            return sink;
        });

        Measure("SampleRelativeAdvance curve simple (0 -> 0.5)", () =>
        {
            var sink = 0f;
            for (var i = 0; i < measuredIterations; i++)
            {
                var d = RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, 0f, 0.5f, loop: true, out var end);
                sink += d.TranslationDelta.Z + d.YawDeltaRadians + end;
            }
            return sink;
        }, () =>
        {
            var sink = 0f;
            for (var i = 0; i < warmupIterations; i++)
                sink += RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, 0f, 0.5f, loop: true, out _).TranslationDelta.Z;
            return sink;
        });

        Measure("SampleRelativeAdvance 1 cycle", () =>
        {
            var sink = 0f;
            for (var i = 0; i < measuredIterations; i++)
            {
                var d = RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, 0.25f, 1f, loop: true, out var end);
                sink += d.TranslationDelta.X + d.TranslationDelta.Z + d.YawDeltaRadians + end;
            }
            return sink;
        }, () =>
        {
            var sink = 0f;
            for (var i = 0; i < warmupIterations; i++)
                sink += RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, 0.25f, 1f, loop: true, out _).TranslationDelta.Z;
            return sink;
        });

        Measure("SampleRelativeAdvance 4 cycles", () =>
        {
            var sink = 0f;
            for (var i = 0; i < measuredIterations; i++)
            {
                var d = RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, 0.25f, 4f, loop: true, out var end);
                sink += d.TranslationDelta.X + d.TranslationDelta.Z + d.YawDeltaRadians + end;
            }
            return sink;
        }, () =>
        {
            var sink = 0f;
            for (var i = 0; i < warmupIterations; i++)
                sink += RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, 0.25f, 4f, loop: true, out _).TranslationDelta.Z;
            return sink;
        });

        Measure("SampleRelativeAdvance 1,000,000 cycles", () =>
        {
            var sink = 0f;
            for (var i = 0; i < measuredIterations; i++)
            {
                var d = RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, 0.25f, 1_000_000f, loop: true, out var end);
                sink += d.TranslationDelta.X + d.TranslationDelta.Z + d.YawDeltaRadians + end;
            }
            return sink;
        }, () =>
        {
            var sink = 0f;
            for (var i = 0; i < warmupIterations; i++)
                sink += RootMotionExtractor.SampleRelativeAdvance(skeleton, curved, 0, 0.25f, 1_000_000f, loop: true, out _).TranslationDelta.Z;
            return sink;
        });

        void Measure(string label, Func<float> run, Func<float> warmup)
        {
            var warmSink = warmup();
            var start = Stopwatch.GetTimestamp();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var sink = run();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            var elapsed = Stopwatch.GetElapsedTime(start);

            Assert.True(float.IsFinite(warmSink) && float.IsFinite(sink));
            output.WriteLine($"{label}: {allocated} B allocated, {elapsed.TotalMilliseconds:F3} ms for {measuredIterations:N0} calls ({elapsed.TotalNanoseconds / measuredIterations:F1} ns/call)");
            Assert.Equal(0, allocated);
        }
    }

    #endregion
}
