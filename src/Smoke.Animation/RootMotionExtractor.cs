using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Extracted root translation and yaw delta over one animation advance.
/// </summary>
/// <remarks>
/// Represents a 3D translation and a planar yaw rotation in radians around <see cref="Vector3.UnitY"/>,
/// not an arbitrary 6-DOF rigid transform: scale is ignored and pitch/roll are projected onto horizontal yaw.
/// </remarks>
public readonly record struct RootMotionDelta(Vector3 TranslationDelta, float YawDeltaRadians);

/// <summary>
/// Allocation-free root motion extractor for locomotion, vaulting, and melee lunge clips.
/// Provides both legacy authored-space interval sampling (<see cref="SampleDelta"/>) and
/// relative multi-cycle advance extraction (<see cref="SampleRelativeAdvance"/>).
/// </summary>
public static class RootMotionExtractor
{
    /// <summary>
    /// Maximum number of full loop cycles supported by <see cref="SampleRelativeAdvance"/> in a single call.
    /// Chosen to preserve single-precision phase remainder accuracy within IEEE 754 double intermediate arithmetic.
    /// </summary>
    public const long MaxLoopCycles = 1L << 30;

    private const float DegenerateHorizontalProjectionSquared = 1e-10f;

    /// <summary>
    /// Samples root joint translation and yaw deltas between two clip-local timestamps in the clip's authored space.
    /// Preserved for existing callers that query single-step local intervals.
    /// </summary>
    /// <remarks>
    /// Because two identical local timestamps carry no cycle count, <paramref name="currentTime"/> equal to
    /// <paramref name="previousTime"/> returns zero motion. For multi-cycle advances or curved clips that require
    /// relative-frame composition, use <see cref="SampleRelativeAdvance"/>.
    /// </remarks>
    public static RootMotionDelta SampleDelta(
        Skeleton skeleton,
        AnimationClip clip,
        int rootJointIndex,
        float previousTime,
        float currentTime,
        bool loop,
        Span<JointTransform> scratchPrev,
        Span<JointTransform> scratchCurr)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(clip);
        if ((uint)rootJointIndex >= (uint)skeleton.JointCount)
            throw new ArgumentOutOfRangeException(nameof(rootJointIndex));

        var duration = clip.Duration;
        if (duration <= 1e-6f)
            return default;

        var restRoot = skeleton.RestPose[rootJointIndex];
        if (!loop || currentTime >= previousTime)
        {
            var prev = clip.SampleSingleJoint(rootJointIndex, previousTime, in restRoot);
            var curr = clip.SampleSingleJoint(rootJointIndex, currentTime, in restRoot);
            return ComputeAuthoredDelta(in prev, in curr);
        }

        // Wrapped across loop boundary: (previousTime -> duration) + (0 -> currentTime).
        var tailPrev = clip.SampleSingleJoint(rootJointIndex, previousTime, in restRoot);
        var tailCurr = clip.SampleSingleJoint(rootJointIndex, duration, in restRoot);
        var tail = ComputeAuthoredDelta(in tailPrev, in tailCurr);

        var headPrev = clip.SampleSingleJoint(rootJointIndex, 0f, in restRoot);
        var headCurr = clip.SampleSingleJoint(rootJointIndex, currentTime, in restRoot);
        var head = ComputeAuthoredDelta(in headPrev, in headCurr);

        return new RootMotionDelta(
            tail.TranslationDelta + head.TranslationDelta,
            WrapAngle(tail.YawDeltaRadians + head.YawDeltaRadians));
    }

    /// <summary>
    /// Extracts the relative root motion produced by advancing <paramref name="clip"/> from <paramref name="startTime"/>
    /// by <paramref name="deltaTime"/> seconds, composing rotations and translations across zero, one, or many loop seams.
    /// </summary>
    /// <param name="skeleton">Skeleton owning the root joint and its rest pose fallback for unanimated channels.</param>
    /// <param name="clip">Animation clip compatible with <paramref name="skeleton"/>.</param>
    /// <param name="rootJointIndex">Index of a root joint in <paramref name="skeleton"/> (<c>Parents[rootJointIndex] &lt; 0</c>).</param>
    /// <param name="startTime">
    /// Starting clip-local time in seconds (finite, non-negative). When <paramref name="loop"/> is <see langword="true"/>,
    /// values at or beyond <see cref="AnimationClip.Duration"/> wrap modulo duration (so <c>Duration</c> normalizes to <c>0</c>).
    /// When <paramref name="loop"/> is <see langword="false"/>, values are clamped to <c>[0, Duration]</c>.
    /// </param>
    /// <param name="deltaTime">
    /// Positive or zero advance duration in seconds (finite, non-negative). Zero returns identity motion.
    /// When <paramref name="loop"/> is <see langword="true"/>, the implied cycle count must not exceed <see cref="MaxLoopCycles"/>.
    /// When <paramref name="loop"/> is <see langword="false"/>, time past <see cref="AnimationClip.Duration"/> saturates at the clip end without generating extra motion.
    /// </param>
    /// <param name="loop">Whether the clip repeats across its <see cref="AnimationClip.Duration"/> seam.</param>
    /// <param name="endTime">
    /// Resulting clip-local time in seconds after the advance: in <c>[0, Duration)</c> when <paramref name="loop"/> is
    /// <see langword="true"/> (exact seam wraps to <c>0</c>), clamped to <c>[0, Duration]</c> when <paramref name="loop"/> is
    /// <see langword="false"/>, or <c>0</c> when <see cref="AnimationClip.Duration"/> is zero.
    /// </param>
    /// <returns>
    /// A <see cref="RootMotionDelta"/> whose <see cref="RootMotionDelta.TranslationDelta"/> is expressed in the root's
    /// starting horizontal frame at <paramref name="startTime"/> (with <see cref="Vector3.UnitY"/> vertical and
    /// <see cref="Vector3.UnitZ"/> forward at yaw 0) and whose <see cref="RootMotionDelta.YawDeltaRadians"/> is the
    /// equivalent net yaw change in radians wrapped to <c>(-pi, pi]</c>, positive counter-clockwise around
    /// <see cref="Vector3.UnitY"/> (right-handed, matching <see cref="Quaternion.CreateFromAxisAngle"/>).
    /// </returns>
    /// <remarks>
    /// <para>
    /// Relative extraction subtracts the initial root offset and rotates horizontal displacement by the inverse of the
    /// starting yaw, so a non-zero initial offset or a rigid global yaw rotation of the authored clip does not inject
    /// phantom drift across loop cycles. Vertical (<c>Y</c>) motion is additive and unaffected by yaw.
    /// </para>
    /// <para>
    /// Full loop cycles are composed in <c>O(log cycles)</c> via exponentiation by squaring in double precision rather
    /// than iterating per cycle or scaling translation linearly. Track lookup scans <see cref="AnimationClip.Tracks"/>
    /// once per call (<c>O(tracks + log cycles)</c>) with zero managed allocations and without evaluating non-root joints.
    /// </para>
    /// <para>
    /// Limitations: <see cref="RootMotionDelta"/> represents 3D translation plus planar yaw, not a full 6-DOF rigid
    /// transform. Scale tracks are ignored, and multi-turn yaw is normalized modulo <c>2*pi</c> (authored turns cannot
    /// be recovered from endpoint quaternions alone). When pitch/roll aligns the transformed <c>+Z</c> axis nearly
    /// vertically (<c>x^2 + z^2 &lt;= 1e-10</c>), yaw falls back to projecting transformed <c>+X</c> onto the XZ plane.
    /// Zero-duration clips return identity motion with <paramref name="endTime"/> set to <c>0</c>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="skeleton"/> or <paramref name="clip"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="clip"/> joint count does not match <paramref name="skeleton"/>, or <paramref name="rootJointIndex"/>
    /// is not a root joint (<c>Parents[rootJointIndex] &gt;= 0</c>).
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="rootJointIndex"/> is out of range, <paramref name="startTime"/> or <paramref name="deltaTime"/>
    /// is negative or non-finite, the looping advance exceeds <see cref="MaxLoopCycles"/>, or the composed translation
    /// overflows single-precision finite range.
    /// </exception>
    public static RootMotionDelta SampleRelativeAdvance(
        Skeleton skeleton,
        AnimationClip clip,
        int rootJointIndex,
        float startTime,
        float deltaTime,
        bool loop,
        out float endTime)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(clip);
        if (clip.JointCount != skeleton.JointCount)
            throw new ArgumentException(
                $"Clip '{clip.Name}' targets {clip.JointCount} joints, but skeleton has {skeleton.JointCount} joints.",
                nameof(clip));
        if ((uint)rootJointIndex >= (uint)skeleton.JointCount)
            throw new ArgumentOutOfRangeException(nameof(rootJointIndex));
        if (skeleton.Parents[rootJointIndex] >= 0)
            throw new ArgumentException(
                $"Joint {rootJointIndex} is not a root joint (parent index is {skeleton.Parents[rootJointIndex]}).",
                nameof(rootJointIndex));
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(startTime);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaTime);

        var duration = clip.Duration;
        if (duration <= 0f)
        {
            endTime = 0f;
            return default;
        }

        double durationD = duration;
        if (!loop)
        {
            var clampedStart = MathF.Min(startTime, duration);
            var endD = Math.Min((double)clampedStart + deltaTime, durationD);
            endTime = (float)endD;
            if (deltaTime == 0f || clampedStart >= duration || endTime <= clampedStart)
                return default;

            FindRootTracks(clip, rootJointIndex, out var transTrack, out var rotTrack);
            if (transTrack is null && rotTrack is null)
                return default;

            var restRoot = skeleton.RestPose[rootJointIndex];
            var segment = ComputeRelativeSegment(transTrack, rotTrack, in restRoot, clampedStart, endTime);
            return ToRootMotionDelta(segment);
        }

        var s0 = NormalizeLoopStart(startTime, durationD);
        if (deltaTime == 0f)
        {
            endTime = ToLoopEndTimeFloat(s0, duration);
            return default;
        }

        double deltaD = deltaTime;
        var rawCycles = deltaD / durationD;
        if (!double.IsFinite(rawCycles) || rawCycles > MaxLoopCycles)
        {
            throw new ArgumentOutOfRangeException(
                nameof(deltaTime),
                deltaTime,
                $"Looping advance exceeds the supported maximum of {MaxLoopCycles} cycles.");
        }

        var wholeDeltaCycles = (long)Math.Floor(rawCycles);
        var remDelta = Math.FusedMultiplyAdd(-wholeDeltaCycles, durationD, deltaD);
        if (remDelta < 0.0)
            remDelta = 0.0;
        else if (remDelta >= durationD)
        {
            remDelta -= durationD;
            wholeDeltaCycles++;
            if (wholeDeltaCycles > MaxLoopCycles)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(deltaTime),
                    deltaTime,
                    $"Looping advance exceeds the supported maximum of {MaxLoopCycles} cycles.");
            }
        }

        var endDLoop = s0 + remDelta;
        long wraps;
        if (endDLoop >= durationD)
        {
            endDLoop -= durationD;
            wraps = wholeDeltaCycles + 1;
        }
        else
        {
            wraps = wholeDeltaCycles;
        }

        var startF = (float)s0;
        var endF = (float)endDLoop;
        if (endF >= duration)
        {
            endF = 0f;
            wraps++;
        }

        if (wraps > MaxLoopCycles)
        {
            throw new ArgumentOutOfRangeException(
                nameof(deltaTime),
                deltaTime,
                $"Looping advance exceeds the supported maximum of {MaxLoopCycles} cycles.");
        }

        endTime = endF;

        FindRootTracks(clip, rootJointIndex, out var translationTrack, out var rotationTrack);
        if (translationTrack is null && rotationTrack is null)
            return default;

        var rest = skeleton.RestPose[rootJointIndex];

        if (wraps == 0)
        {
            var segment = ComputeRelativeSegment(translationTrack, rotationTrack, in rest, startF, endF);
            return ToRootMotionDelta(segment);
        }

        var poseDuration = SampleRootPose(translationTrack, rotationTrack, in rest, duration);

        var accumulated = PlanarTransform64.Identity;
        long fullCycles;

        if (startF == 0f)
        {
            fullCycles = wraps;
        }
        else
        {
            var poseStart = SampleRootPose(translationTrack, rotationTrack, in rest, startF);
            accumulated = ComputeRelativeTransform(in poseStart, in poseDuration);
            fullCycles = wraps - 1;
        }

        if (fullCycles > 0 || endF > 0f)
        {
            var poseZero = SampleRootPose(translationTrack, rotationTrack, in rest, 0f);
            if (fullCycles > 0)
            {
                var cycleTransform = ComputeRelativeTransform(in poseZero, in poseDuration);
                var repeatedCycles = Power(cycleTransform, fullCycles);
                accumulated = Compose64(accumulated, repeatedCycles);
            }

            if (endF > 0f)
            {
                var poseEnd = SampleRootPose(translationTrack, rotationTrack, in rest, endF);
                var headTransform = ComputeRelativeTransform(in poseZero, in poseEnd);
                accumulated = Compose64(accumulated, headTransform);
            }
        }

        return ToRootMotionDelta(accumulated);
    }

    /// <summary>
    /// Composes two relative root motion deltas in temporal order: applies <paramref name="first"/>,
    /// then rotates <paramref name="second"/>'s translation by <paramref name="first"/>'s yaw around
    /// <see cref="Vector3.UnitY"/>, adds the translations, and wraps the combined yaw to <c>(-pi, pi]</c>.
    /// </summary>
    public static RootMotionDelta Compose(RootMotionDelta first, RootMotionDelta second)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(first.TranslationDelta);
        ArgumentOutOfRangeException.ThrowIfNotFinite(first.YawDeltaRadians);
        ArgumentOutOfRangeException.ThrowIfNotFinite(second.TranslationDelta);
        ArgumentOutOfRangeException.ThrowIfNotFinite(second.YawDeltaRadians);

        var a = new PlanarTransform64(
            first.TranslationDelta.X,
            first.TranslationDelta.Y,
            first.TranslationDelta.Z,
            first.YawDeltaRadians);
        var b = new PlanarTransform64(
            second.TranslationDelta.X,
            second.TranslationDelta.Y,
            second.TranslationDelta.Z,
            second.YawDeltaRadians);
        return ToRootMotionDelta(Compose64(a, b));
    }

    /// <summary>Zeroes the horizontal XZ translation on the root joint after root motion has been applied to character physics.</summary>
    public static void StripHorizontalRootTranslation(Span<JointTransform> localPose, int rootJointIndex)
    {
        if ((uint)rootJointIndex >= (uint)localPose.Length)
            return;
        var root = localPose[rootJointIndex];
        localPose[rootJointIndex] = root with { Translation = new Vector3(0f, root.Translation.Y, 0f) };
    }

    private static void FindRootTracks(
        AnimationClip clip,
        int rootJointIndex,
        out AnimationTrack? translationTrack,
        out AnimationTrack? rotationTrack)
    {
        translationTrack = null;
        rotationTrack = null;
        var tracks = clip.Tracks;
        for (var i = 0; i < tracks.Length; i++)
        {
            var track = tracks[i];
            if (track.Joint != rootJointIndex)
                continue;
            if (track.Path == AnimationPath.Translation)
                translationTrack = track;
            else if (track.Path == AnimationPath.Rotation)
                rotationTrack = track;
        }
    }

    private static RootPoseSample SampleRootPose(
        AnimationTrack? translationTrack,
        AnimationTrack? rotationTrack,
        in JointTransform restRoot,
        float time)
    {
        Vector3 translation;
        if (translationTrack is not null)
        {
            var v = translationTrack.Sample(time);
            translation = new Vector3(v.X, v.Y, v.Z);
        }
        else
        {
            translation = restRoot.Translation;
        }

        Quaternion rotation;
        if (rotationTrack is not null)
        {
            var v = rotationTrack.Sample(time);
            rotation = new Quaternion(v.X, v.Y, v.Z, v.W);
        }
        else
        {
            rotation = restRoot.Rotation;
        }

        return new RootPoseSample(translation, ExtractYaw(rotation));
    }

    private static PlanarTransform64 ComputeRelativeSegment(
        AnimationTrack? translationTrack,
        AnimationTrack? rotationTrack,
        in JointTransform restRoot,
        float startTime,
        float endTime)
    {
        var startPose = SampleRootPose(translationTrack, rotationTrack, in restRoot, startTime);
        var endPose = SampleRootPose(translationTrack, rotationTrack, in restRoot, endTime);
        return ComputeRelativeTransform(in startPose, in endPose);
    }

    private static PlanarTransform64 ComputeRelativeTransform(in RootPoseSample start, in RootPoseSample end)
    {
        var dx = (double)end.Translation.X - start.Translation.X;
        var dy = (double)end.Translation.Y - start.Translation.Y;
        var dz = (double)end.Translation.Z - start.Translation.Z;

        // Rotate authored displacement by -start.Yaw so TranslationDelta is in the start pose's local horizontal frame.
        // Forward rotation by +yaw maps (x, z) -> (x*cos + z*sin, -x*sin + z*cos).
        // Inverse rotation by -yaw maps (x, z) -> (x*cos - z*sin, x*sin + z*cos).
        var (sinStart, cosStart) = Math.SinCos(start.YawRadians);
        var localX = dx * cosStart - dz * sinStart;
        var localZ = dx * sinStart + dz * cosStart;
        var yawDelta = WrapAngle64(end.YawRadians - start.YawRadians);
        return new PlanarTransform64(localX, dy, localZ, yawDelta);
    }

    private static PlanarTransform64 Compose64(in PlanarTransform64 a, in PlanarTransform64 b)
    {
        var (sinA, cosA) = Math.SinCos(a.Yaw);
        var x = a.X + (b.X * cosA + b.Z * sinA);
        var y = a.Y + b.Y;
        var z = a.Z + (-b.X * sinA + b.Z * cosA);
        var yaw = WrapAngle64(a.Yaw + b.Yaw);
        return new PlanarTransform64(x, y, z, yaw);
    }

    private static PlanarTransform64 Power(PlanarTransform64 baseTransform, long exponent)
    {
        var result = PlanarTransform64.Identity;
        var current = baseTransform;
        var n = exponent;
        while (n > 0)
        {
            if ((n & 1L) != 0)
                result = Compose64(result, current);
            n >>= 1;
            if (n > 0)
                current = Compose64(current, current);
        }
        return result;
    }

    private static RootMotionDelta ToRootMotionDelta(in PlanarTransform64 transform)
    {
        var x = (float)transform.X;
        var y = (float)transform.Y;
        var z = (float)transform.Z;
        var yaw = (float)WrapAngle64(transform.Yaw);
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(yaw))
            throw new ArgumentOutOfRangeException(
                nameof(transform),
                "The accumulated root motion translation or yaw overflowed finite single-precision range.");
        return new RootMotionDelta(new Vector3(x, y, z), yaw);
    }

    private static double NormalizeLoopStart(float startTime, double durationD)
    {
        if (startTime == 0f)
            return 0.0;
        double startD = startTime;
        if (startD < durationD)
            return startD;
        if (startD == durationD)
            return 0.0;
        var wrapped = startD % durationD;
        return wrapped >= durationD || wrapped < 0.0 ? 0.0 : wrapped;
    }

    private static float ToLoopEndTimeFloat(double timeD, float duration)
    {
        var timeF = (float)timeD;
        return timeF >= duration || timeF < 0f ? 0f : timeF;
    }

    private static RootMotionDelta ComputeAuthoredDelta(in JointTransform prev, in JointTransform curr)
    {
        var transDelta = curr.Translation - prev.Translation;
        var yawPrev = ExtractYaw(prev.Rotation);
        var yawCurr = ExtractYaw(curr.Rotation);
        return new RootMotionDelta(transDelta, WrapAngle(yawCurr - yawPrev));
    }

    private static double ExtractYaw(Quaternion q)
    {
        var forward = Vector3.Transform(Vector3.UnitZ, q);
        var horizLenSq = forward.X * forward.X + forward.Z * forward.Z;
        if (horizLenSq > DegenerateHorizontalProjectionSquared)
            return Math.Atan2(forward.X, forward.Z);

        // Degenerate fallback when +Z points nearly vertically: +X maps to (cos(yaw), 0, -sin(yaw)).
        var right = Vector3.Transform(Vector3.UnitX, q);
        var rightLenSq = right.X * right.X + right.Z * right.Z;
        if (rightLenSq > DegenerateHorizontalProjectionSquared)
            return Math.Atan2(-right.Z, right.X);

        return 0.0;
    }

    private static double WrapAngle64(double radians)
    {
        var wrapped = Math.IEEERemainder(radians, Math.Tau);
        if (wrapped <= -Math.PI)
            wrapped += Math.Tau;
        return wrapped;
    }

    private static float WrapAngle(double radians) => (float)WrapAngle64(radians);

    private readonly record struct RootPoseSample(Vector3 Translation, double YawRadians);

    private readonly record struct PlanarTransform64(double X, double Y, double Z, double Yaw)
    {
        public static PlanarTransform64 Identity => default;
    }
}
