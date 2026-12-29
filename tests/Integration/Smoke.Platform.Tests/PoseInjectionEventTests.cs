using Smoke.Animation;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class PoseInjectionEventTests
{
    private static Skeleton CreateMinimalSkeleton() =>
        new(
            ["Root"],
            [-1],
            [JointTransform.Identity],
            [Matrix4x4.Identity]);

    private static AnimationClip CreateClip(string name, float duration)
    {
        if (duration <= 0f)
            return new AnimationClip(name, 1, ReadOnlySpan<AnimationTrack>.Empty);

        var track = new AnimationTrack(
            0,
            AnimationPath.Translation,
            AnimationInterpolation.Linear,
            [0f, duration],
            [Vector4.Zero, new Vector4(0f, 1f, 0f, 0f)]);
        return new AnimationClip(name, 1, [track]);
    }

    private static JointTransform[] CreatePose(Skeleton skeleton) => skeleton.RestPose.ToArray();

    private static List<PoseActionEvent> RunFixedSteps(
        Skeleton skeleton,
        in PoseActionSpec spec,
        float initialElapsed,
        int stepCount,
        float stepDelta,
        out float finalPhase)
    {
        var hub = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hub.TryInject(in spec, initialElapsedSeconds: initialElapsed));
        var pose = CreatePose(skeleton);
        var stepBuf = new PoseActionEvent[64];
        var result = new List<PoseActionEvent>();
        for (var i = 0; i < stepCount; i++)
        {
            var n = hub.StepAndApply(skeleton, stepDelta, Vector3.Zero, 0f, pose, stepBuf, out _, out _);
            for (var j = 0; j < n; j++)
                result.Add(stepBuf[j]);
        }

        finalPhase = hub.ActiveActionPhase(spec.Site);
        return result;
    }

    [Fact]
    public void LoopingActionAcrossMultipleCyclesEmitsAllMarkersInOrderAndMatchesSmallerSteps()
    {
        var skeleton = CreateMinimalSkeleton();
        var clip = CreateClip("Loop1s", 1f);
        var track = new AnimationEventTrack(
        [
            new AnimationEvent(0.25f, "A"),
            new AnimationEvent(0.75f, "B"),
        ]);
        var spec = new PoseActionSpec(
            Name: "LoopAction",
            Clip: clip,
            Site: PoseInjectionSite.FullBodyAction,
            Loops: true,
            Events: track);

        var singleHub = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(singleHub.TryInject(in spec));
        var singlePose = CreatePose(skeleton);
        var singleBuffer = new PoseActionEvent[8];
        var singleCount = singleHub.StepAndApply(
            skeleton, 2.5f, Vector3.Zero, 0f, singlePose, singleBuffer, out _, out _);

        var smallAccumulated = RunFixedSteps(skeleton, in spec, 0f, 10, 0.25f, out var smallPhase);

        PoseActionEvent[] expected =
        [
            new(PoseInjectionSite.FullBodyAction, "LoopAction", "A", 0.25f),
            new(PoseInjectionSite.FullBodyAction, "LoopAction", "B", 0.75f),
            new(PoseInjectionSite.FullBodyAction, "LoopAction", "A", 0.25f),
            new(PoseInjectionSite.FullBodyAction, "LoopAction", "B", 0.75f),
            new(PoseInjectionSite.FullBodyAction, "LoopAction", "A", 0.25f),
        ];

        Assert.Equal(expected, smallAccumulated);
        Assert.Equal(expected.Length, singleCount);
        Assert.Equal(expected, singleBuffer[..singleCount]);
        Assert.Equal(0.5f, singleHub.ActiveActionPhase(PoseInjectionSite.FullBodyAction));
        Assert.Equal(0.5f, smallPhase);

        var followUpSingle = singleHub.StepAndApply(
            skeleton, 0.25f, Vector3.Zero, 0f, singlePose, singleBuffer, out _, out _);
        Assert.Equal(1, followUpSingle);
        Assert.Equal(new PoseActionEvent(PoseInjectionSite.FullBodyAction, "LoopAction", "B", 0.75f), singleBuffer[0]);
        Assert.Equal(0.75f, singleHub.ActiveActionPhase(PoseInjectionSite.FullBodyAction));
    }

    [Fact]
    public void NonLoopingActionWithMoreThan16EventsEmitsAllOrExactPrefixWithoutCorruptingTail()
    {
        var skeleton = CreateMinimalSkeleton();
        var clip = CreateClip("Dense1s", 1f);
        var authored = new AnimationEvent[24];
        var expectedAll = new PoseActionEvent[24];
        for (var i = 1; i <= 24; i++)
        {
            var t = i / 32f;
            var name = $"E{i:D2}";
            authored[i - 1] = new AnimationEvent(t, name);
            expectedAll[i - 1] = new PoseActionEvent(PoseInjectionSite.UpperBodyAction, "DenseAction", name, t);
        }

        var track = new AnimationEventTrack(authored);
        var spec = new PoseActionSpec(
            Name: "DenseAction",
            Clip: clip,
            Site: PoseInjectionSite.UpperBodyAction,
            Loops: false,
            Events: track);

        var sentinel = new PoseActionEvent(PoseInjectionSite.Additive, "SentinelAction", "SentinelEvent", 99f);

        // Destination capacity 32 -> all 24 events in order, tail untouched
        var hub32 = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hub32.TryInject(in spec));
        var pose32 = CreatePose(skeleton);
        var buf32 = new PoseActionEvent[32];
        Array.Fill(buf32, sentinel);
        var count32 = hub32.StepAndApply(skeleton, 0.875f, Vector3.Zero, 0f, pose32, buf32, out _, out _);
        Assert.Equal(24, count32);
        Assert.Equal(expectedAll, buf32[..count32]);
        for (var i = count32; i < buf32.Length; i++)
            Assert.Equal(sentinel, buf32[i]);

        // Destination capacity 19 inside a slice surrounded by sentinels -> first 19 events, sentinels intact
        var hub19 = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hub19.TryInject(in spec));
        var pose19 = CreatePose(skeleton);
        var backed = new PoseActionEvent[23];
        Array.Fill(backed, sentinel);
        var slice19 = backed.AsSpan(2, 19);
        var count19 = hub19.StepAndApply(skeleton, 0.875f, Vector3.Zero, 0f, pose19, slice19, out _, out _);
        Assert.Equal(19, count19);
        Assert.Equal(expectedAll[..19], slice19.ToArray());
        Assert.Equal(sentinel, backed[0]);
        Assert.Equal(sentinel, backed[1]);
        Assert.Equal(sentinel, backed[21]);
        Assert.Equal(sentinel, backed[22]);

        // Subsequent step without crossing markers produces no delayed events
        var afterBuf = new PoseActionEvent[8];
        Array.Fill(afterBuf, sentinel);
        var countAfter = hub19.StepAndApply(skeleton, 0.0625f, Vector3.Zero, 0f, pose19, afterBuf, out _, out _);
        Assert.Equal(0, countAfter);
        for (var i = 0; i < afterBuf.Length; i++)
            Assert.Equal(sentinel, afterBuf[i]);
    }

    [Fact]
    public void LoopingBoundaryMarkersAtZeroAndDurationAreDistinctAndNotRepeatedOnZeroDelta()
    {
        var skeleton = CreateMinimalSkeleton();
        var clip = CreateClip("Boundary1s", 1f);
        var track = new AnimationEventTrack(
        [
            new AnimationEvent(0f, "Z"),
            new AnimationEvent(1f, "F"),
        ]);
        var spec = new PoseActionSpec(
            Name: "BoundaryLoop",
            Clip: clip,
            Site: PoseInjectionSite.FullBodyAction,
            Loops: true,
            Events: track);

        var hub = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hub.TryInject(in spec));
        var pose = CreatePose(skeleton);
        var buffer = new PoseActionEvent[8];

        // Delta 0 after injection at 0 emits nothing
        Assert.Equal(0, hub.StepAndApply(skeleton, 0f, Vector3.Zero, 0f, pose, buffer, out _, out _));

        // Delta 2 from 0 emits F, Z, F, Z
        var count = hub.StepAndApply(skeleton, 2f, Vector3.Zero, 0f, pose, buffer, out _, out _);
        PoseActionEvent[] expected =
        [
            new(PoseInjectionSite.FullBodyAction, "BoundaryLoop", "F", 1f),
            new(PoseInjectionSite.FullBodyAction, "BoundaryLoop", "Z", 0f),
            new(PoseInjectionSite.FullBodyAction, "BoundaryLoop", "F", 1f),
            new(PoseInjectionSite.FullBodyAction, "BoundaryLoop", "Z", 0f),
        ];
        Assert.Equal(expected, buffer[..count]);
        Assert.Equal(0f, hub.ActiveActionPhase(PoseInjectionSite.FullBodyAction));

        // Compare against 4 steps of 0.5s
        var small = RunFixedSteps(skeleton, in spec, 0f, 4, 0.5f, out var smallPhase);
        Assert.Equal(expected, small);
        Assert.Equal(0f, smallPhase);

        // Subsequent zero delta does not repeat Z
        Assert.Equal(0, hub.StepAndApply(skeleton, 0f, Vector3.Zero, 0f, pose, buffer, out _, out _));

        // Advancing 0.5s from 0 does not emit Z again
        Assert.Equal(0, hub.StepAndApply(skeleton, 0.5f, Vector3.Zero, 0f, pose, buffer, out _, out _));
        Assert.Equal(0.5f, hub.ActiveActionPhase(PoseInjectionSite.FullBodyAction));
    }

    [Theory]
    [InlineData(0.5f, 0.75f, 3, 0.25f, 0.25f)] // one wrap starting from non-zero phase
    [InlineData(0.25f, 1.0f, 4, 0.25f, 0.25f)] // one exact cycle returning to same phase
    [InlineData(0.25f, 3.0f, 12, 0.25f, 0.25f)] // multiple exact cycles returning to same phase
    [InlineData(0.75f, 2.5f, 10, 0.25f, 0.25f)] // multiple wraps from non-zero phase with final fraction
    public void LoopingSingleStepMatchesSmallerStepsAcrossStartPhasesAndWrapCounts(
        float initialElapsed,
        float singleDelta,
        int smallSteps,
        float smallDelta,
        float expectedFinalPhase)
    {
        var skeleton = CreateMinimalSkeleton();
        var clip = CreateClip("LoopPhases", 1f);
        var track = new AnimationEventTrack(
        [
            new AnimationEvent(0f, "Z"),
            new AnimationEvent(0.25f, "A"),
            new AnimationEvent(0.5f, "M"),
            new AnimationEvent(0.75f, "B"),
            new AnimationEvent(1f, "F"),
        ]);
        var spec = new PoseActionSpec("Cycle", clip, PoseInjectionSite.BaseLocomotion, Loops: true, Events: track);

        var singleHub = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(singleHub.TryInject(in spec, initialElapsedSeconds: initialElapsed));
        var pose = CreatePose(skeleton);
        var buffer = new PoseActionEvent[64];
        var count = singleHub.StepAndApply(skeleton, singleDelta, Vector3.Zero, 0f, pose, buffer, out _, out _);

        var expected = RunFixedSteps(skeleton, in spec, initialElapsed, smallSteps, smallDelta, out var smallPhase);
        Assert.Equal(expected, buffer[..count]);
        Assert.Equal(expectedFinalPhase, singleHub.ActiveActionPhase(PoseInjectionSite.BaseLocomotion));
        Assert.Equal(expectedFinalPhase, smallPhase);
    }

    [Fact]
    public void SimultaneousMarkersAndOutOfRangeMarkersFollowTrackOrderAcrossCycles()
    {
        var skeleton = CreateMinimalSkeleton();
        var clip = CreateClip("Simul1s", 1f);
        var track = new AnimationEventTrack(
        [
            new AnimationEvent(0.5f, "Dup"),
            new AnimationEvent(0.5f, "Dup"),
            new AnimationEvent(0.5f, "Other"),
            new AnimationEvent(1.25f, "AfterDuration"),
        ]);
        var spec = new PoseActionSpec("Simul", clip, PoseInjectionSite.FullBodyAction, Loops: true, Events: track);

        // Expected order for one cycle is the exact order exposed by AnimationEventTrack.Events within [0, duration]
        var expectedInCycle = new List<PoseActionEvent>();
        foreach (var ev in track.Events)
        {
            if (ev.Time <= 1f)
                expectedInCycle.Add(new PoseActionEvent(PoseInjectionSite.FullBodyAction, "Simul", ev.Name, ev.Time));
        }

        Assert.Equal(3, expectedInCycle.Count);

        var hub = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hub.TryInject(in spec));
        var pose = CreatePose(skeleton);
        var buffer = new PoseActionEvent[16];
        var count = hub.StepAndApply(skeleton, 2.5f, Vector3.Zero, 0f, pose, buffer, out _, out _);

        var expected = new List<PoseActionEvent>();
        expected.AddRange(expectedInCycle);
        expected.AddRange(expectedInCycle);
        expected.AddRange(expectedInCycle);

        Assert.Equal(expected, buffer[..count]);
    }

    [Fact]
    public void SharedEventTrackDoesNotInterfereAcrossIndependentHubs()
    {
        var skeleton = CreateMinimalSkeleton();
        var clip = CreateClip("Shared1s", 1f);
        var sharedTrack = new AnimationEventTrack(
        [
            new AnimationEvent(0.25f, "A"),
            new AnimationEvent(0.75f, "B"),
        ]);
        var spec = new PoseActionSpec("Shared", clip, PoseInjectionSite.FullBodyAction, Loops: true, Events: sharedTrack);

        var hub1 = new PoseInjectionHub(skeleton.JointCount);
        var hub2 = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hub1.TryInject(in spec, initialElapsedSeconds: 0f));
        Assert.True(hub2.TryInject(in spec, initialElapsedSeconds: 0.5f));

        var pose1 = CreatePose(skeleton);
        var pose2 = CreatePose(skeleton);
        var buf1 = new PoseActionEvent[8];
        var buf2 = new PoseActionEvent[8];

        var n1 = hub1.StepAndApply(skeleton, 0.5f, Vector3.Zero, 0f, pose1, buf1, out _, out _);
        var n2 = hub2.StepAndApply(skeleton, 0.5f, Vector3.Zero, 0f, pose2, buf2, out _, out _);

        Assert.Equal(1, n1);
        Assert.Equal("A", buf1[0].EventName);
        Assert.Equal(1, n2);
        Assert.Equal("B", buf2[0].EventName);
    }

    [Fact]
    public void MissingEmptyTrackDegenerateClipAndInvalidDeltasAreHandledSafely()
    {
        var skeleton = CreateMinimalSkeleton();
        var pose = CreatePose(skeleton);
        var buffer = new PoseActionEvent[8];

        // Missing track
        var hub = new PoseInjectionHub(skeleton.JointCount);
        var normalClip = CreateClip("Normal", 1f);
        Assert.True(hub.TryInject(new PoseActionSpec("NoTrack", normalClip, PoseInjectionSite.FullBodyAction, Loops: true, Events: null)));
        Assert.Equal(0, hub.StepAndApply(skeleton, 2.5f, Vector3.Zero, 0f, pose, buffer, out _, out _));
        Assert.Equal(0.5f, hub.ActiveActionPhase(PoseInjectionSite.FullBodyAction));

        // Empty track
        hub.Reset();
        var emptyTrack = new AnimationEventTrack(ReadOnlySpan<AnimationEvent>.Empty);
        Assert.True(hub.TryInject(new PoseActionSpec("EmptyTrack", normalClip, PoseInjectionSite.FullBodyAction, Loops: true, Events: emptyTrack)));
        Assert.Equal(0, hub.StepAndApply(skeleton, 2.5f, Vector3.Zero, 0f, pose, buffer, out _, out _));
        Assert.Equal(0.5f, hub.ActiveActionPhase(PoseInjectionSite.FullBodyAction));

        // Zero-duration clip
        hub.Reset();
        var zeroClip = CreateClip("Zero", 0f);
        var track = new AnimationEventTrack([new AnimationEvent(0f, "Z")]);
        Assert.True(hub.TryInject(new PoseActionSpec("ZeroClip", zeroClip, PoseInjectionSite.FullBodyAction, Loops: true, Events: track)));
        Assert.Equal(0, hub.StepAndApply(skeleton, 1f, Vector3.Zero, 0f, pose, buffer, out _, out _));
        Assert.False(hub.IsSiteActive(PoseInjectionSite.FullBodyAction));

        // Sub-threshold duration clip (<= 1e-4f)
        hub.Reset();
        var tinyClip = CreateClip("Tiny", 1e-5f);
        Assert.True(hub.TryInject(new PoseActionSpec("TinyClip", tinyClip, PoseInjectionSite.FullBodyAction, Loops: true, Events: track)));
        Assert.Equal(0, hub.StepAndApply(skeleton, 1f, Vector3.Zero, 0f, pose, buffer, out _, out _));
        Assert.False(hub.IsSiteActive(PoseInjectionSite.FullBodyAction));

        // Invalid delta validation
        Assert.Throws<ArgumentOutOfRangeException>(() => hub.StepAndApply(skeleton, -0.1f, Vector3.Zero, 0f, pose, buffer, out _, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => hub.StepAndApply(skeleton, float.NaN, Vector3.Zero, 0f, pose, buffer, out _, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => hub.StepAndApply(skeleton, float.PositiveInfinity, Vector3.Zero, 0f, pose, buffer, out _, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => hub.StepAndApply(skeleton, float.NegativeInfinity, Vector3.Zero, 0f, pose, buffer, out _, out _));

        // AnimationEvent rejects negative/non-finite times
        Assert.Throws<ArgumentOutOfRangeException>(() => new AnimationEvent(-0.01f, "Neg"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AnimationEvent(float.NaN, "NaN"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AnimationEvent(float.PositiveInfinity, "Inf"));
    }

    [Fact]
    public void MultipleActiveSitesRespectSiteOrderAndAdvanceSecondSiteWhenBufferIsShortOrFull()
    {
        var skeleton = CreateMinimalSkeleton();
        var clip = CreateClip("TwoSites1s", 1f);

        var site1Authored = new AnimationEvent[20];
        for (var i = 1; i <= 20; i++)
            site1Authored[i - 1] = new AnimationEvent(i / 32f, $"S1_{i:D2}");
        var site1Track = new AnimationEventTrack(site1Authored);
        var site2Track = new AnimationEventTrack(
        [
            new AnimationEvent(0.125f, "S2_01"),
            new AnimationEvent(0.375f, "S2_02"),
            new AnimationEvent(0.625f, "S2_03"),
        ]);

        var spec1 = new PoseActionSpec("Action1", clip, PoseInjectionSite.FullBodyAction, Loops: false, Events: site1Track);
        var spec2 = new PoseActionSpec("Action2", clip, PoseInjectionSite.UpperBodyAction, Loops: false, Events: site2Track);

        // Sufficient capacity (32): all 20 from FullBodyAction followed by all 3 from UpperBodyAction
        var hubFull = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hubFull.TryInject(in spec2)); // inject in reverse order to prove site enum order governs output
        Assert.True(hubFull.TryInject(in spec1));
        var poseFull = CreatePose(skeleton);
        var bufFull = new PoseActionEvent[32];
        var countFull = hubFull.StepAndApply(skeleton, 0.75f, Vector3.Zero, 0f, poseFull, bufFull, out _, out _);
        Assert.Equal(23, countFull);
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(PoseInjectionSite.FullBodyAction, bufFull[i].Site);
            Assert.Equal($"S1_{i + 1:D2}", bufFull[i].EventName);
        }
        Assert.Equal(PoseInjectionSite.UpperBodyAction, bufFull[20].Site);
        Assert.Equal("S2_01", bufFull[20].EventName);
        Assert.Equal("S2_02", bufFull[21].EventName);
        Assert.Equal("S2_03", bufFull[22].EventName);

        // Partial capacity (21): 20 from FullBodyAction + 1 from UpperBodyAction; both advance to 0.75
        var hubPartial = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hubPartial.TryInject(in spec1));
        Assert.True(hubPartial.TryInject(in spec2));
        var posePartial = CreatePose(skeleton);
        var bufPartial = new PoseActionEvent[21];
        var countPartial = hubPartial.StepAndApply(skeleton, 0.75f, Vector3.Zero, 0f, posePartial, bufPartial, out _, out _);
        Assert.Equal(21, countPartial);
        Assert.Equal("S1_20", bufPartial[19].EventName);
        Assert.Equal("S2_01", bufPartial[20].EventName);
        Assert.Equal(0.75f, hubPartial.ActiveActionPhase(PoseInjectionSite.FullBodyAction));
        Assert.Equal(0.75f, hubPartial.ActiveActionPhase(PoseInjectionSite.UpperBodyAction));

        // Capacity exhausted by site 1 (capacity 18): site 2 still advances to 0.75
        var hubExhausted = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hubExhausted.TryInject(in spec1));
        Assert.True(hubExhausted.TryInject(in spec2));
        var poseExhausted = CreatePose(skeleton);
        var bufExhausted = new PoseActionEvent[18];
        var countExhausted = hubExhausted.StepAndApply(skeleton, 0.75f, Vector3.Zero, 0f, poseExhausted, bufExhausted, out _, out _);
        Assert.Equal(18, countExhausted);
        Assert.Equal("S1_18", bufExhausted[17].EventName);
        Assert.Equal(0.75f, hubExhausted.ActiveActionPhase(PoseInjectionSite.FullBodyAction));
        Assert.Equal(0.75f, hubExhausted.ActiveActionPhase(PoseInjectionSite.UpperBodyAction));

        // Empty destination buffer: both sites still advance
        var hubEmpty = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hubEmpty.TryInject(in spec1));
        Assert.True(hubEmpty.TryInject(in spec2));
        var poseEmpty = CreatePose(skeleton);
        var countEmpty = hubEmpty.StepAndApply(skeleton, 0.75f, Vector3.Zero, 0f, poseEmpty, Span<PoseActionEvent>.Empty, out _, out _);
        Assert.Equal(0, countEmpty);
        Assert.Equal(0.75f, hubEmpty.ActiveActionPhase(PoseInjectionSite.FullBodyAction));
        Assert.Equal(0.75f, hubEmpty.ActiveActionPhase(PoseInjectionSite.UpperBodyAction));
    }

    [Fact]
    public void NonLoopingLifecycleHandlesBlendOutNoBlendOutInterruptionCancelAndReset()
    {
        var skeleton = CreateMinimalSkeleton();
        var clip = CreateClip("OneShot1s", 1f);
        var track = new AnimationEventTrack(
        [
            new AnimationEvent(0.5f, "Mid"),
            new AnimationEvent(1f, "End"),
        ]);
        var pose = CreatePose(skeleton);
        var buffer = new PoseActionEvent[8];

        // 1. With blend-out, overshooting duration emits End once, next step emits nothing during exit
        var hub = new PoseInjectionHub(skeleton.JointCount);
        var withFade = new PoseActionSpec("FadeOut", clip, PoseInjectionSite.FullBodyAction, BlendOutSeconds: 0.25f, Loops: false, Events: track);
        Assert.True(hub.TryInject(in withFade));
        var n1 = hub.StepAndApply(skeleton, 1.5f, Vector3.Zero, 0f, pose, buffer, out _, out _);
        Assert.Equal(2, n1);
        Assert.Equal("Mid", buffer[0].EventName);
        Assert.Equal("End", buffer[1].EventName);
        Assert.True(hub.IsSiteActive(PoseInjectionSite.FullBodyAction));

        Assert.Equal(0, hub.StepAndApply(skeleton, 0.125f, Vector3.Zero, 0f, pose, buffer, out _, out _));
        Assert.True(hub.IsSiteActive(PoseInjectionSite.FullBodyAction));
        Assert.Equal(0, hub.StepAndApply(skeleton, 0.25f, Vector3.Zero, 0f, pose, buffer, out _, out _));
        Assert.False(hub.IsSiteActive(PoseInjectionSite.FullBodyAction));

        // 2. Without blend-out, overshooting duration emits End once and immediately clears slot
        var noFade = new PoseActionSpec("NoFade", clip, PoseInjectionSite.FullBodyAction, BlendOutSeconds: 0f, Loops: false, Events: track);
        Assert.True(hub.TryInject(in noFade));
        var n2 = hub.StepAndApply(skeleton, 2f, Vector3.Zero, 0f, pose, buffer, out _, out _);
        Assert.Equal(2, n2);
        Assert.Equal("Mid", buffer[0].EventName);
        Assert.Equal("End", buffer[1].EventName);
        Assert.False(hub.IsSiteActive(PoseInjectionSite.FullBodyAction));
        Assert.Equal(0, hub.StepAndApply(skeleton, 0.5f, Vector3.Zero, 0f, pose, buffer, out _, out _));

        // 3. Replacement / interruption stops old events and starts new action cleanly
        var replacementTrack = new AnimationEventTrack([new AnimationEvent(0.25f, "NewEvt")]);
        var replacement = new PoseActionSpec("Replace", clip, PoseInjectionSite.FullBodyAction, Priority: 1, Loops: false, Events: replacementTrack);
        Assert.True(hub.TryInject(in withFade));
        Assert.Equal(0, hub.StepAndApply(skeleton, 0.25f, Vector3.Zero, 0f, pose, buffer, out _, out _));
        Assert.True(hub.TryInject(in replacement));
        var n3 = hub.StepAndApply(skeleton, 0.5f, Vector3.Zero, 0f, pose, buffer, out _, out _);
        Assert.Equal(1, n3);
        Assert.Equal("Replace", buffer[0].ActionName);
        Assert.Equal("NewEvt", buffer[0].EventName);

        // 4. Cancel with fade prevents further event emission
        hub.Reset();
        Assert.True(hub.TryInject(in withFade));
        Assert.Equal(0, hub.StepAndApply(skeleton, 0.25f, Vector3.Zero, 0f, pose, buffer, out _, out _));
        hub.Cancel(PoseInjectionSite.FullBodyAction, blendOutSeconds: 0.25f);
        Assert.Equal(0, hub.StepAndApply(skeleton, 0.125f, Vector3.Zero, 0f, pose, buffer, out _, out _));

        // 5. Reset clears active slot and emits nothing afterwards
        Assert.True(hub.TryInject(in withFade));
        hub.Reset();
        Assert.False(hub.IsSiteActive(PoseInjectionSite.FullBodyAction));
        Assert.Equal(0, hub.StepAndApply(skeleton, 1f, Vector3.Zero, 0f, pose, buffer, out _, out _));
    }

    [Fact]
    public void HugeFiniteDeltaDoesNotHangOrOverflowAndRespectsCapacity()
    {
        var skeleton = CreateMinimalSkeleton();
        var clip = CreateClip("Huge1s", 1f);
        var pose = CreatePose(skeleton);

        // Case 1: Huge delta with markers and small destination buffer
        var track = new AnimationEventTrack(
        [
            new AnimationEvent(0.25f, "A"),
            new AnimationEvent(0.75f, "B"),
        ]);
        var spec = new PoseActionSpec("HugeLoop", clip, PoseInjectionSite.FullBodyAction, Loops: true, Events: track);
        var hub = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hub.TryInject(in spec));

        var smallBuf = new PoseActionEvent[5];
        var count = hub.StepAndApply(skeleton, 1e12f, Vector3.Zero, 0f, pose, smallBuf, out _, out _);
        Assert.Equal(5, count);
        Assert.Equal("A", smallBuf[0].EventName);
        Assert.Equal("B", smallBuf[1].EventName);
        Assert.Equal("A", smallBuf[2].EventName);
        Assert.Equal("B", smallBuf[3].EventName);
        Assert.Equal("A", smallBuf[4].EventName);
        var phase = hub.ActiveActionPhase(PoseInjectionSite.FullBodyAction);
        Assert.True(float.IsFinite(phase) && phase is >= 0f and <= 1f);

        // Case 2: Near float.MaxValue delta starting from non-zero phase (would overflow float prev + delta)
        var hubOverflow = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hubOverflow.TryInject(in spec, initialElapsedSeconds: 0.5f));
        var overflowCount = hubOverflow.StepAndApply(skeleton, float.MaxValue, Vector3.Zero, 0f, pose, smallBuf, out _, out _);
        Assert.Equal(5, overflowCount);
        Assert.Equal("B", smallBuf[0].EventName);
        Assert.Equal("A", smallBuf[1].EventName);
        var overflowPhase = hubOverflow.ActiveActionPhase(PoseInjectionSite.FullBodyAction);
        Assert.True(float.IsFinite(overflowPhase) && overflowPhase is >= 0f and <= 1f);

        // Case 3: Huge delta with track containing no eligible markers (only > duration)
        var ineligibleTrack = new AnimationEventTrack([new AnimationEvent(2f, "OutOfRange")]);
        var ineligibleSpec = new PoseActionSpec("NoEligible", clip, PoseInjectionSite.FullBodyAction, Loops: true, Events: ineligibleTrack);
        var hubIneligible = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hubIneligible.TryInject(in ineligibleSpec));
        Assert.Equal(0, hubIneligible.StepAndApply(skeleton, 1e20f, Vector3.Zero, 0f, pose, smallBuf, out _, out _));

        // Case 4: Huge delta with empty destination buffer
        var hubEmpty = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hubEmpty.TryInject(in spec));
        Assert.Equal(0, hubEmpty.StepAndApply(skeleton, 1e20f, Vector3.Zero, 0f, pose, Span<PoseActionEvent>.Empty, out _, out _));
        var emptyPhase = hubEmpty.ActiveActionPhase(PoseInjectionSite.FullBodyAction);
        Assert.True(float.IsFinite(emptyPhase) && emptyPhase is >= 0f and <= 1f);
    }

    [Fact]
    public void DifferentialDeterministicOracleMatchesFullSequenceAndPrefixes()
    {
        const int seed = 20260405;
        const int ticksPerCycle = 32;
        var rng = new Random(seed);
        var skeleton = CreateMinimalSkeleton();
        var clip = CreateClip("Diff1s", 1f);
        var pose = CreatePose(skeleton);

        for (var testCase = 0; testCase < 60; testCase++)
        {
            var markerCount = rng.Next(0, 28);
            var authored = new AnimationEvent[markerCount];
            for (var m = 0; m < markerCount; m++)
            {
                // Include ticks 0..32 (valid) and occasionally 33..36 (beyond duration)
                var tick = rng.Next(0, 37);
                authored[m] = new AnimationEvent(tick / (float)ticksPerCycle, $"M{m}_{tick}");
            }

            var track = new AnimationEventTrack(authored);
            var spec = new PoseActionSpec("Diff", clip, PoseInjectionSite.FullBodyAction, Loops: true, Events: track);

            var startTick = rng.Next(0, ticksPerCycle); // [0, 31]
            var deltaTicks = rng.Next(0, ticksPerCycle * 6 + 1); // 0 to 6 full cycles

            // Independent oracle using track.Events order without calling CollectTriggered/EmitTriggered
            var expected = BuildOracleEvents(track.Events, startTick, deltaTicks, ticksPerCycle);
            var expectedEndTick = (startTick + deltaTicks) % ticksPerCycle;
            var expectedPhase = expectedEndTick / (float)ticksPerCycle;

            // Full capacity check
            var fullCap = Math.Max(1, expected.Count + 4);
            var hubFull = new PoseInjectionHub(skeleton.JointCount);
            Assert.True(hubFull.TryInject(in spec, initialElapsedSeconds: startTick / (float)ticksPerCycle));
            var fullBuf = new PoseActionEvent[fullCap];
            var written = hubFull.StepAndApply(
                skeleton, deltaTicks / (float)ticksPerCycle, Vector3.Zero, 0f, pose, fullBuf, out _, out _);

            Assert.True(
                written == expected.Count && fullBuf.AsSpan(0, written).SequenceEqual(expected.ToArray()),
                $"Seed={seed} Case={testCase} StartTick={startTick} DeltaTicks={deltaTicks} Markers={markerCount}: " +
                $"expected {expected.Count} events, got {written}.");
            Assert.True(
                hubFull.ActiveActionPhase(PoseInjectionSite.FullBodyAction) == expectedPhase,
                $"Seed={seed} Case={testCase} StartTick={startTick} DeltaTicks={deltaTicks}: " +
                $"expected phase {expectedPhase}, got {hubFull.ActiveActionPhase(PoseInjectionSite.FullBodyAction)}.");

            // Prefix checks for several capacities
            int[] capacities = [0, 1, 3, 17, Math.Max(0, expected.Count - 1)];
            foreach (var cap in capacities)
            {
                var hubCap = new PoseInjectionHub(skeleton.JointCount);
                Assert.True(hubCap.TryInject(in spec, initialElapsedSeconds: startTick / (float)ticksPerCycle));
                var capBuf = cap == 0 ? [] : new PoseActionEvent[cap];
                var capWritten = hubCap.StepAndApply(
                    skeleton, deltaTicks / (float)ticksPerCycle, Vector3.Zero, 0f, pose, capBuf, out _, out _);
                var expectedCount = Math.Min(cap, expected.Count);

                Assert.True(
                    capWritten == expectedCount && capBuf.AsSpan(0, capWritten).SequenceEqual(expected.GetRange(0, expectedCount).ToArray()),
                    $"Seed={seed} Case={testCase} Cap={cap} StartTick={startTick} DeltaTicks={deltaTicks}: prefix mismatch.");
                Assert.True(
                    hubCap.ActiveActionPhase(PoseInjectionSite.FullBodyAction) == expectedPhase,
                    $"Seed={seed} Case={testCase} Cap={cap}: phase mismatch.");
            }
        }
    }

    private static List<PoseActionEvent> BuildOracleEvents(
        ReadOnlySpan<AnimationEvent> sortedTrackEvents,
        int startTick,
        int deltaTicks,
        int ticksPerCycle)
    {
        var result = new List<PoseActionEvent>();
        if (deltaTicks == 0)
            return result;

        // Build per-tick lookup from sortedTrackEvents (preserving track.Events order for ties)
        var byTick = new List<AnimationEvent>[ticksPerCycle + 1];
        for (var i = 0; i < sortedTrackEvents.Length; i++)
        {
            var ev = sortedTrackEvents[i];
            var tick = (int)MathF.Round(ev.Time * ticksPerCycle);
            if (tick >= 0 && tick <= ticksPerCycle)
                (byTick[tick] ??= []).Add(ev);
        }

        // Advance one tick at a time: crossing from t-1 to t emits markers at t;
        // reaching ticksPerCycle wraps to 0 and immediately emits markers at 0 of the next cycle.
        var curTick = startTick;
        for (var step = 0; step < deltaTicks; step++)
        {
            curTick++;
            if (byTick[curTick] is { } atTick)
            {
                foreach (var ev in atTick)
                    result.Add(new PoseActionEvent(PoseInjectionSite.FullBodyAction, "Diff", ev.Name, ev.Time));
            }

            if (curTick == ticksPerCycle)
            {
                curTick = 0;
                if (byTick[0] is { } atZero)
                {
                    foreach (var ev in atZero)
                        result.Add(new PoseActionEvent(PoseInjectionSite.FullBodyAction, "Diff", ev.Name, ev.Time));
                }
            }
        }

        return result;
    }

    [Fact]
    public void CollectTriggeredPublicContractPreservesSingleWrapAndValidation()
    {
        var track = new AnimationEventTrack(
        [
            new AnimationEvent(0f, "Z"),
            new AnimationEvent(0.5f, "M1"),
            new AnimationEvent(0.5f, "M2"),
            new AnimationEvent(1f, "F"),
        ]);

        var indices = new int[8];
        Assert.Equal(2, track.CollectTriggered(0f, 0.5f, 1f, wrapped: false, indices));
        Assert.Equal([1, 2], indices[..2]);

        Assert.Equal(0, track.CollectTriggered(0.5f, 0.5f, 1f, wrapped: false, indices));

        var wrappedCount = track.CollectTriggered(0.5f, 0.5f, 1f, wrapped: true, indices);
        Assert.Equal(4, wrappedCount);
        Assert.Equal([3, 0, 1, 2], indices[..4]);

        // Truncation
        var shortIndices = new int[2];
        Assert.Equal(2, track.CollectTriggered(0.5f, 0.5f, 1f, wrapped: true, shortIndices));
        Assert.Equal([3, 0], shortIndices);

        // Validation
        Assert.Throws<ArgumentOutOfRangeException>(() => track.CollectTriggered(0f, 0.5f, 0f, false, indices));
        Assert.Throws<ArgumentOutOfRangeException>(() => track.CollectTriggered(float.NaN, 0.5f, 1f, false, indices));
    }

    [Fact]
    public void StepAndApplyAllocatesZeroBytesAfterWarmupWithAndWithoutEvents()
    {
        var skeleton = CreateMinimalSkeleton();
        var clip = CreateClip("Alloc1s", 1f);
        var authored = new AnimationEvent[20];
        for (var i = 1; i <= 20; i++)
            authored[i - 1] = new AnimationEvent(i / 32f, $"E{i:D2}");
        var track = new AnimationEventTrack(authored);

        var withEventsSpec = new PoseActionSpec("WithEvents", clip, PoseInjectionSite.FullBodyAction, Loops: true, Events: track);
        var withoutEventsSpec = new PoseActionSpec("NoEvents", clip, PoseInjectionSite.FullBodyAction, Loops: true, Events: null);

        var hubWithEvents = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hubWithEvents.TryInject(in withEventsSpec));
        var hubWithoutEvents = new PoseInjectionHub(skeleton.JointCount);
        Assert.True(hubWithoutEvents.TryInject(in withoutEventsSpec));

        var pose = CreatePose(skeleton);
        var buffer = new PoseActionEvent[64];

        // Warm up both paths
        for (var i = 0; i < 64; i++)
        {
            hubWithEvents.StepAndApply(skeleton, 2.5f, Vector3.Zero, 0f, pose, buffer, out _, out _);
            hubWithoutEvents.StepAndApply(skeleton, 2.5f, Vector3.Zero, 0f, pose, buffer, out _, out _);
        }

        // Measure path with multi-cycle >16 events (no assertions inside measured window)
        var emittedTotal = 0;
        var beforeWith = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
            emittedTotal += hubWithEvents.StepAndApply(skeleton, 2.5f, Vector3.Zero, 0f, pose, buffer, out _, out _);
        var allocatedWith = GC.GetAllocatedBytesForCurrentThread() - beforeWith;

        // Measure path without event track (no assertions inside measured window)
        var noEventTotal = 0;
        var beforeWithout = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
            noEventTotal += hubWithoutEvents.StepAndApply(skeleton, 2.5f, Vector3.Zero, 0f, pose, buffer, out _, out _);
        var allocatedWithout = GC.GetAllocatedBytesForCurrentThread() - beforeWithout;

        Assert.True(emittedTotal > 0);
        Assert.Equal(0L, allocatedWith);
        Assert.Equal(0, noEventTotal);
        Assert.Equal(0L, allocatedWithout);
    }
}
