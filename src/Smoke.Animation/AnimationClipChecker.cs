using System.Numerics;

namespace Smoke.Animation;

/// <summary>What <see cref="AnimationClipChecker"/> looks for.</summary>
public enum AnimationCheckKind : byte
{
    EmptyClip,
    InvalidPose,
    SkeletonMismatch,
    LoopSeamPosition,
    LoopSeamRotation,
    LoopSeamVelocity,
    AbruptAngularSpeed,
    AbruptAngularAcceleration,
    /// <summary>A joint that snaps away and back, or jumps to another angle, between neighbouring keys.</summary>
    Pop,
    /// <summary>A joint that jumps relative to its parent. Roots are measured in model space.</summary>
    AbruptTranslation,
    UnexpectedRootDisplacement,
    FootSlide
}

/// <summary>
/// Limits for <see cref="AnimationClipChecker"/>. The defaults pass 38 reviewed humanoid clips (idles, walks, runs,
/// sprints, hits, swings and reloads) and fail the drafts rejected beside them. The values quoted below are the largest
/// in the reviewed clips. Use tighter limits for calm clips, where a smaller jump is already visible.
/// </summary>
public readonly record struct AnimationCheckLimits
{
    /// <summary>Lowest rate at which clips are sampled, in Hz. Clips with regular keys are sampled on them.</summary>
    public float SampleRateHz { get; init; } = 60f;
    /// <summary>Largest distance between two points of a planted foot joint, in metres. A walk reaches 0.020, because the joint rolls over the sole.</summary>
    public float MaxFootSlideMeters { get; init; } = 0.025f;
    /// <summary>Height above the lowest point of a foot joint in the clip that still counts as planted, in metres.</summary>
    public float MaxSupportHeightMeters { get; init; } = 0.005f;
    /// <summary>Shortest contact treated as support, in seconds. A shorter one is a foot sweeping past the ground.</summary>
    public float MinSupportSeconds { get; init; } = 0.05f;
    /// <summary>Largest local turn speed, in degrees per second. A machete swing reaches 1,752.</summary>
    public float MaxAngularSpeedDegreesPerSecond { get; init; } = 2000f;
    /// <summary>Largest change of local turn speed, in degrees per second squared. A sprint reaches 57,895. The default is 1,000 deg/s within one 60 Hz frame.</summary>
    public float MaxAngularAccelerationDegreesPerSecondSquared { get; init; } = 60000f;
    /// <summary>Largest angle a joint may jump between neighbouring keys before turning back or stopping, in degrees. Reviewed walks and runs reach 3.2, idles 0.2 and a swing 7.0.</summary>
    public float MaxPopDegrees { get; init; } = 7.5f;
    /// <summary>Largest speed of a joint relative to its parent, in metres per second.</summary>
    public float MaxTranslationSpeedMetersPerSecond { get; init; } = 5f;
    /// <summary>Largest model-space gap between the two ends of a loop, in metres.</summary>
    public float MaxSeamPositionMeters { get; init; } = 0.015f;
    /// <summary>Largest local rotation gap between the two ends of a loop, in degrees.</summary>
    public float MaxSeamRotationDegrees { get; init; } = 2f;
    /// <summary>Change of model-space velocity at the seam that is always accepted, in metres per second.</summary>
    public float MaxSeamVelocityMetersPerSecond { get; init; } = 0.75f;
    /// <summary>Above <see cref="MaxSeamVelocityMetersPerSecond"/>, the change at the seam may reach this multiple of the joint's largest change elsewhere in the clip.</summary>
    public float SeamVelocityRatio { get; init; } = 1.5f;
    /// <summary>Largest horizontal distance between the first and last root position of a clip that should stay in place, in metres.</summary>
    public float MaxRootDriftMeters { get; init; } = 0.03f;
    /// <summary>Largest rest-pose offset from the reference skeleton, in metres.</summary>
    public float MaxRestOffsetMeters { get; init; } = 0.005f;
    /// <summary>Largest rest-pose rotation from the reference skeleton, in degrees.</summary>
    public float MaxRestRotationDegrees { get; init; } = 2f;
    /// <summary>Largest rest-pose scale difference from the reference skeleton.</summary>
    public float MaxRestScaleDelta { get; init; } = 0.01f;

    public AnimationCheckLimits() { }

    internal void Validate()
    {
        RequirePositive(SampleRateHz, nameof(SampleRateHz));
        RequireNonNegative(MaxFootSlideMeters, nameof(MaxFootSlideMeters));
        RequireNonNegative(MaxSupportHeightMeters, nameof(MaxSupportHeightMeters));
        RequireNonNegative(MinSupportSeconds, nameof(MinSupportSeconds));
        RequireNonNegative(MaxAngularSpeedDegreesPerSecond, nameof(MaxAngularSpeedDegreesPerSecond));
        RequireNonNegative(MaxAngularAccelerationDegreesPerSecondSquared, nameof(MaxAngularAccelerationDegreesPerSecondSquared));
        RequireNonNegative(MaxPopDegrees, nameof(MaxPopDegrees));
        RequireNonNegative(MaxTranslationSpeedMetersPerSecond, nameof(MaxTranslationSpeedMetersPerSecond));
        RequireNonNegative(MaxSeamPositionMeters, nameof(MaxSeamPositionMeters));
        RequireNonNegative(MaxSeamRotationDegrees, nameof(MaxSeamRotationDegrees));
        RequirePositive(MaxSeamVelocityMetersPerSecond, nameof(MaxSeamVelocityMetersPerSecond));
        RequireNonNegative(SeamVelocityRatio, nameof(SeamVelocityRatio));
        RequireNonNegative(MaxRootDriftMeters, nameof(MaxRootDriftMeters));
        RequireNonNegative(MaxRestOffsetMeters, nameof(MaxRestOffsetMeters));
        RequireNonNegative(MaxRestRotationDegrees, nameof(MaxRestRotationDegrees));
        RequireNonNegative(MaxRestScaleDelta, nameof(MaxRestScaleDelta));
    }

    private static void RequirePositive(float value, string name)
    {
        if (!float.IsFinite(value) || value <= 0f)
            throw new ArgumentOutOfRangeException(name, $"{name} must be finite and positive.");
    }

    private static void RequireNonNegative(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0f)
            throw new ArgumentOutOfRangeException(name, $"{name} must be finite and non-negative.");
    }
}

/// <summary>What is known about the clips being checked.</summary>
public sealed record AnimationCheckOptions
{
    public bool IsLooping { get; init; } = true;
    /// <summary>
    /// Velocity of the character in model space while an in-place clip plays, in m/s. When null, uses validated
    /// <see cref="ClipMotionMetadata.AverageVelocity"/>, or zero without it.
    /// </summary>
    public Vector3? ExpectedVelocity { get; init; }
    /// <summary>The clip itself moves the root. Accepts the displacement and measures the feet without an expected velocity.</summary>
    public bool AllowRootMotion { get; init; }
    /// <summary>Set to false for a body with other bone lengths than the reference.</summary>
    public bool CheckRestPoseProportions { get; init; } = true;
    public AnimationCheckLimits Limits { get; init; } = new();
}

/// <summary>The worst value one check found, with the joint and time where it happened.</summary>
public sealed record AnimationCheckMeasurement(
    AnimationCheckKind Kind,
    string? Joint,
    float TimeSeconds,
    float Measured,
    float Limit,
    string Unit)
{
    public bool Passed => Measured <= Limit;
}

/// <param name="Measurements">One entry for each check that ran. A check that could not run has none, such as
/// <see cref="AnimationCheckKind.FootSlide"/> on a rig without known feet or in a clip where no foot is planted.</param>
/// <param name="GroundVelocity">Character velocity that would keep the planted feet still, in m/s. Null when no foot is planted.
/// Compare it with the speed at which the game plays the clip.</param>
public sealed record AnimationClipCheckResult(
    string Clip,
    float DurationSeconds,
    AnimationCheckMeasurement[] Measurements,
    Vector3? GroundVelocity)
{
    public bool Passed => Array.TrueForAll(Measurements, static m => m.Passed);
}

/// <summary>Finds defects in clips without playing them: sliding feet, abrupt motion, bad loop seams, unexpected root displacement and mismatched skeletons.</summary>
public static class AnimationClipChecker
{
    private const float AirborneHeightMeters = 0.1f;
    private const float MaxJointExtentMeters = 10f;
    private const float ShortestSpacing = 1f / 120f;
    private const float LongestSpacing = 1f / 24f;

    /// <summary>Returns every difference that prevents clips of <paramref name="source"/> from playing on <paramref name="reference"/>. Empty when they match. Joints named <c>Socket_*</c> do not count.</summary>
    public static AnimationCheckMeasurement[] CompareSkeletons(Skeleton source, Skeleton reference, AnimationCheckOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(reference);
        options ??= new();
        options.Limits.Validate();
        var limits = options.Limits;
        var issues = new List<AnimationCheckMeasurement>();

        foreach (var name in source.Names)
        {
            if (!IsSocket(name) && reference.IndexOf(name) < 0)
                issues.Add(Mismatch(name, 1f, 0f, "extra joint"));
        }
        for (var joint = 0; joint < reference.JointCount; joint++)
        {
            var name = reference.Names[joint];
            if (IsSocket(name))
                continue;
            var match = source.IndexOf(name);
            if (match < 0)
                issues.Add(Mismatch(name, 1f, 0f, "missing joint"));
            else if (ParentName(source, match) != ParentName(reference, joint))
                issues.Add(Mismatch(name, 1f, 0f, "other parent"));
        }
        // Lengths and angles only mean something between joints that exist on both sides under the same parent.
        if (issues.Count > 0)
            return [.. issues];

        if (!TryGetRootAbove(source, out var sourceScale, out var sourceRotation) ||
            !TryGetRootAbove(reference, out var referenceScale, out var referenceRotation))
            return [Mismatch(source.Names[source.EvaluationOrder[0]], 1f, 0f, "invalid transform above the root")];

        // Exporters differ in the unit and front they write above the root, so compare in metres and with the same front.
        var heading = ComputeHeading(source, sourceScale, sourceRotation, reference, referenceScale, referenceRotation, limits.MaxRestRotationDegrees);
        for (var joint = 0; joint < reference.JointCount; joint++)
        {
            var name = reference.Names[joint];
            if (IsSocket(name))
                continue;
            var expected = RestInMeters(reference, joint, referenceScale, referenceRotation);
            var actual = RestInMeters(source, source.IndexOf(name), sourceScale, sourceRotation);
            if (reference.Parents[joint] < 0)
            {
                actual = actual with
                {
                    Translation = Vector3.Transform(actual.Translation, heading),
                    Rotation = Quaternion.Normalize(heading * actual.Rotation)
                };
            }
            if (options.CheckRestPoseProportions)
                AddExceeded(Mismatch(name, Vector3.Distance(expected.Translation, actual.Translation), limits.MaxRestOffsetMeters, "m"));
            AddExceeded(Mismatch(name, Vector3.Distance(expected.Scale, actual.Scale), limits.MaxRestScaleDelta, "scale"));
            AddExceeded(Mismatch(name, AngleDegrees(expected.Rotation, actual.Rotation), limits.MaxRestRotationDegrees, "deg"));
        }
        return [.. issues];

        void AddExceeded(AnimationCheckMeasurement measurement)
        {
            if (!measurement.Passed)
                issues.Add(measurement);
        }
    }

    /// <summary>Checks how <paramref name="clip"/> moves <paramref name="skeleton"/>.</summary>
    public static AnimationClipCheckResult Check(Skeleton skeleton, AnimationClip clip, AnimationCheckOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(clip);
        options ??= new();
        var limits = options.Limits;
        limits.Validate();

        if (clip.JointCount != skeleton.JointCount)
            return Broken(new(AnimationCheckKind.SkeletonMismatch, null, 0f, MathF.Abs(clip.JointCount - skeleton.JointCount), 0f, "joint count"));
        if (clip.Duration <= 0f || clip.Tracks.IsEmpty)
            return Broken(new(AnimationCheckKind.EmptyClip, null, 0f, 1f, 0f, "clip"));

        var samples = new Samples(skeleton, clip, limits.SampleRateHz);
        if (samples.Broken is { } broken)
            return Broken(broken);

        var measurements = new List<AnimationCheckMeasurement>();
        var root = skeleton.Humanoid[HumanoidBone.Hips] is >= 0 and var hips ? hips : skeleton.EvaluationOrder[0];
        var travel = samples.Position(samples.Frames, root) - samples.Position(0, root);
        travel.Y = 0f;
        if (!options.AllowRootMotion)
        {
            measurements.Add(new(AnimationCheckKind.UnexpectedRootDisplacement, skeleton.Names[root], clip.Duration,
                travel.Length(), limits.MaxRootDriftMeters, "m"));
            travel = Vector3.Zero;
        }
        if (options.IsLooping)
            CheckSeam(samples, travel, limits, measurements);
        CheckMotion(samples, options.IsLooping, limits, measurements);

        var velocity = options.AllowRootMotion ? Vector3.Zero
            : options.ExpectedVelocity ?? (clip.Metadata is { IsValidated: true } metadata ? metadata.AverageVelocity : Vector3.Zero);
        velocity.Y = 0f;
        var ground = CheckFeet(samples, options.IsLooping, velocity, travel, limits, measurements);
        return new(clip.Name, clip.Duration, [.. measurements], ground);

        AnimationClipCheckResult Broken(AnimationCheckMeasurement measurement) => new(clip.Name, clip.Duration, [measurement], null);
    }

    private static void CheckSeam(Samples samples, Vector3 travel, in AnimationCheckLimits limits, List<AnimationCheckMeasurement> measurements)
    {
        var position = new Peak(AnimationCheckKind.LoopSeamPosition, "m");
        var rotation = new Peak(AnimationCheckKind.LoopSeamRotation, "deg");
        var velocity = new Peak(AnimationCheckKind.LoopSeamVelocity, "m/s");
        var last = samples.Frames;
        for (var joint = 0; joint < samples.Joints; joint++)
        {
            position.Add(joint, samples.Duration, Vector3.Distance(samples.Position(0, joint), samples.Position(last, joint) - travel), limits.MaxSeamPositionMeters);
            rotation.Add(joint, samples.Duration, AngleDegrees(samples.Local(0, joint).Rotation, samples.Local(last, joint).Rotation), limits.MaxSeamRotationDegrees);

            // A foot changes speed a lot at every step, so each joint is compared with itself in the rest of the clip.
            var usual = 0f;
            for (var frame = 1; frame < last; frame++)
                usual = MathF.Max(usual, Vector3.Distance(samples.Velocity(frame, joint), samples.Velocity(frame - 1, joint)));
            velocity.Add(joint, samples.Duration, Vector3.Distance(samples.Velocity(0, joint), samples.Velocity(last - 1, joint)),
                MathF.Max(limits.MaxSeamVelocityMetersPerSecond, usual * limits.SeamVelocityRatio));
        }
        measurements.Add(position.ToMeasurement(samples.Skeleton));
        measurements.Add(rotation.ToMeasurement(samples.Skeleton));
        measurements.Add(velocity.ToMeasurement(samples.Skeleton));
    }

    private static void CheckMotion(Samples samples, bool isLooping, in AnimationCheckLimits limits, List<AnimationCheckMeasurement> measurements)
    {
        var speed = new Peak(AnimationCheckKind.AbruptAngularSpeed, "deg/s");
        var acceleration = new Peak(AnimationCheckKind.AbruptAngularAcceleration, "deg/s^2");
        var translation = new Peak(AnimationCheckKind.AbruptTranslation, "m/s");
        var pop = new Peak(AnimationCheckKind.Pop, "deg");
        var keyStep = Math.Max(1, (int)MathF.Round(samples.KeySpacing / samples.Step));
        TryGetRootAbove(samples.Skeleton, out var scale, out _);
        scale = MathF.Abs(scale);

        for (var joint = 0; joint < samples.Joints; joint++)
        {
            var isRoot = samples.Skeleton.Parents[joint] < 0;
            var previous = isLooping ? Turn(samples.Frames - 1, joint) : Turn(0, joint);
            // A pop changes the turn speed one way at a key and back at the next. Natural movement takes longer to reverse.
            for (var key = 0; key < samples.Frames; key += keyStep)
            {
                var change = Change(key, joint);
                var next = Change(key + keyStep, joint);
                if (Vector3.Dot(change, next) < 0f)
                    pop.Add(joint, key * samples.Step, MathF.Min(change.Length(), next.Length()) * samples.KeySpacing, limits.MaxPopDegrees);
            }
            for (var frame = 0; frame < samples.Frames; frame++)
            {
                var turn = Turn(frame, joint);
                var end = (frame + 1) * samples.Step;
                speed.Add(joint, end, turn.Length(), limits.MaxAngularSpeedDegreesPerSecond);
                acceleration.Add(joint, frame * samples.Step, Vector3.Distance(turn, previous) / samples.KeySpacing, limits.MaxAngularAccelerationDegreesPerSecondSquared);
                previous = turn;
                var moved = isRoot
                    ? samples.Velocity(frame, joint).Length()
                    : Vector3.Distance(samples.Local(frame, joint).Translation, samples.Local(frame + 1, joint).Translation) * scale / samples.Step;
                translation.Add(joint, end, moved, limits.MaxTranslationSpeedMetersPerSecond);
            }
        }
        measurements.Add(speed.ToMeasurement(samples.Skeleton));
        measurements.Add(acceleration.ToMeasurement(samples.Skeleton));
        measurements.Add(translation.ToMeasurement(samples.Skeleton));
        measurements.Add(pop.ToMeasurement(samples.Skeleton));

        // Change of turn speed at a key.
        Vector3 Change(int frame, int joint)
        {
            if (isLooping)
                return Turn(frame % samples.Frames, joint) - Turn((frame + samples.Frames - 1) % samples.Frames, joint);
            return frame <= 0 || frame >= samples.Frames ? Vector3.Zero : Turn(frame, joint) - Turn(frame - 1, joint);
        }

        Vector3 Turn(int frame, int joint) =>
            RotationVectorDegrees(samples.Local(frame, joint).Rotation, samples.Local(frame + 1, joint).Rotation) / samples.Step;
    }

    private static float ShortestKeySpacing(AnimationClip clip)
    {
        var shortest = float.PositiveInfinity;
        foreach (var track in clip.Tracks)
        {
            if (track.Path != AnimationPath.Rotation)
                continue;
            var times = track.Times;
            for (var key = 1; key < times.Length; key++)
                shortest = MathF.Min(shortest, times[key] - times[key - 1]);
        }
        return shortest;
    }

    /// <summary>Measures how far each planted foot moves over the ground, and returns the velocity that would keep them still.</summary>
    private static Vector3? CheckFeet(Samples samples, bool isLooping, Vector3 velocity, Vector3 travel, in AnimationCheckLimits limits, List<AnimationCheckMeasurement> measurements)
    {
        var skeleton = samples.Skeleton;
        var rig = skeleton.Humanoid;
        var rest = new Matrix4x4[skeleton.JointCount];
        SkeletonPose.ComputeModelTransforms(skeleton, skeleton.RestPose, rest);
        // Two laps, so that a support which crosses the seam is measured whole.
        var count = isLooping ? samples.Frames * 2 : samples.Frames + 1;
        var shortest = Math.Max(2, (int)MathF.Ceiling(limits.MinSupportSeconds / samples.Step) + 1);
        var slide = new Peak(AnimationCheckKind.FootSlide, "m");
        var speedsX = new List<float>();
        var speedsZ = new List<float>();
        foreach (var bone in (ReadOnlySpan<HumanoidBone>)[HumanoidBone.LeftFoot, HumanoidBone.LeftToe, HumanoidBone.RightFoot, HumanoidBone.RightToe])
        {
            var joint = rig[bone];
            if (joint < 0)
                continue;
            // Packs place the sole a little above or below the ground, so heights are relative to the joint's own lowest point.
            var ground = float.PositiveInfinity;
            for (var frame = 0; frame <= samples.Frames; frame++)
                ground = MathF.Min(ground, samples.Position(frame, joint).Y);
            if (ground - rest[joint].Translation.Y > AirborneHeightMeters)
                continue;

            var start = -1;
            for (var sample = 0; sample <= count; sample++)
            {
                if (sample < count && At(sample, joint).Y - ground <= limits.MaxSupportHeightMeters)
                {
                    if (start < 0)
                        start = sample;
                    continue;
                }
                if (start >= 0 && sample - start >= shortest)
                    MeasureSupport(joint, start, sample, limits);
                start = -1;
            }
        }
        if (speedsX.Count == 0)
            return null;
        measurements.Add(slide.ToMeasurement(skeleton));
        return new(-Median(speedsX), 0f, -Median(speedsZ));

        // Position in a model that stays in place for in-place clips and accumulates the laps of root motion.
        Vector3 At(int sample, int joint)
        {
            var lap = isLooping ? sample / samples.Frames : 0;
            return samples.Position(sample - lap * samples.Frames, joint) + travel * lap;
        }

        void MeasureSupport(int joint, int start, int end, in AnimationCheckLimits limits)
        {
            var points = new Vector2[end - start];
            for (var i = 0; i < points.Length; i++)
            {
                var position = At(start + i, joint);
                if (i > 0)
                {
                    var step = (position - At(start + i - 1, joint)) / samples.Step;
                    speedsX.Add(step.X);
                    speedsZ.Add(step.Z);
                }
                position += velocity * ((start + i) * samples.Step);
                points[i] = new(position.X, position.Z);
                for (var other = 0; other < i; other++)
                    slide.Add(joint, (start + i) * samples.Step % samples.Duration, Vector2.Distance(points[i], points[other]), limits.MaxFootSlideMeters);
            }
        }
    }

    private static float Median(List<float> values)
    {
        values.Sort();
        return values[values.Count / 2];
    }

    private static AnimationCheckMeasurement Mismatch(string joint, float measured, float limit, string unit) =>
        new(AnimationCheckKind.SkeletonMismatch, joint, 0f, measured, limit, unit);

    private static bool IsSocket(string name) => name.StartsWith("Socket_", StringComparison.Ordinal);

    private static string? ParentName(Skeleton skeleton, int joint) =>
        skeleton.Parents[joint] is >= 0 and var parent ? skeleton.Names[parent] : null;

    private static bool TryGetRootAbove(Skeleton skeleton, out float scale, out Quaternion rotation)
    {
        var root = skeleton.EvaluationOrder[0];
        if (!Matrix4x4.Decompose(skeleton.GetRootParentTransform(root), out var s, out var r, out _) ||
            !float.IsFinite(s.X) || MathF.Abs(s.X) < 1e-6f || !float.IsFinite(r.LengthSquared()) || r.LengthSquared() < 1e-12f)
        {
            scale = 1f;
            rotation = Quaternion.Identity;
            return false;
        }
        scale = s.X;
        rotation = Quaternion.Normalize(r);
        return true;
    }

    private static JointTransform RestInMeters(Skeleton skeleton, int joint, float scale, Quaternion rotation)
    {
        var rest = skeleton.RestPose[joint];
        return skeleton.Parents[joint] < 0
            ? rest with
            {
                Translation = Vector3.Transform(rest.Translation, skeleton.GetRootParentTransform(joint)),
                Rotation = Quaternion.Normalize(rotation * rest.Rotation)
            }
            : rest with { Translation = rest.Translation * scale };
    }

    /// <summary>The turn around the vertical axis that gives the source the front of the reference. Identity when they differ in any other way.</summary>
    private static Quaternion ComputeHeading(
        Skeleton source, float sourceScale, Quaternion sourceRotation,
        Skeleton reference, float referenceScale, Quaternion referenceRotation,
        float maxDegrees)
    {
        var root = reference.EvaluationOrder[0];
        var expected = RestInMeters(reference, root, referenceScale, referenceRotation);
        var actual = RestInMeters(source, source.IndexOf(reference.Names[root]), sourceScale, sourceRotation);
        var turn = Quaternion.Normalize(expected.Rotation * Quaternion.Inverse(actual.Rotation));
        return new Vector2(turn.X, turn.Z).Length() < MathF.Sin(float.DegreesToRadians(MathF.Max(maxDegrees, 0.01f) * 0.5f))
            ? Quaternion.Normalize(new Quaternion(0f, turn.Y, 0f, turn.W))
            : Quaternion.Identity;
    }

    private static float AngleDegrees(Quaternion from, Quaternion to) => RotationVectorDegrees(from, to).Length();

    private static Vector3 RotationVectorDegrees(Quaternion from, Quaternion to)
    {
        var delta = Quaternion.Normalize(Quaternion.Conjugate(Quaternion.Normalize(from)) * to);
        if (delta.W < 0f)
            delta = -delta;
        var xyz = new Vector3(delta.X, delta.Y, delta.Z);
        var sinHalf = xyz.Length();
        if (sinHalf < 1e-6f)
            return Vector3.Zero;
        return xyz * (float.RadiansToDegrees(2f * MathF.Atan2(sinHalf, delta.W)) / sinHalf);
    }

    /// <summary>Keeps the value closest to its limit, or furthest above it.</summary>
    private sealed class Peak(AnimationCheckKind kind, string unit)
    {
        private float _share = -1f;
        private int _joint;
        private float _time;
        private float _measured;
        private float _limit;

        public void Add(int joint, float time, float measured, float limit)
        {
            var share = limit > 0f ? measured / limit : measured;
            if (share <= _share)
                return;
            (_share, _joint, _time, _measured, _limit) = (share, joint, time, measured, limit);
        }

        public AnimationCheckMeasurement ToMeasurement(Skeleton skeleton) =>
            new(kind, skeleton.Names[_joint], _time, _measured, _limit, unit);
    }

    private sealed class Samples
    {
        private readonly JointTransform[] _local;
        private readonly Vector3[] _positions;

        public Samples(Skeleton skeleton, AnimationClip clip, float rate)
        {
            Skeleton = skeleton;
            Clip = clip;
            // A landing foot or a snap falls on a key, and samples beside that key would blur it.
            var spacing = Math.Clamp(ShortestKeySpacing(clip), ShortestSpacing, LongestSpacing);
            var samplesPerKey = MathF.Max(1f, MathF.Ceiling(spacing * rate - 0.01f));
            Frames = Math.Max(4, (int)MathF.Round(MathF.Ceiling(clip.Duration / spacing - 0.01f) * samplesPerKey));
            Step = clip.Duration / Frames;
            KeySpacing = MathF.Max(Step, spacing);
            _local = new JointTransform[(Frames + 1) * Joints];
            _positions = new Vector3[_local.Length];
            var root = skeleton.EvaluationOrder[0];
            var model = new Matrix4x4[Joints];
            for (var frame = 0; frame <= Frames; frame++)
            {
                var time = frame == Frames ? clip.Duration : frame * Step;
                var local = _local.AsSpan(frame * Joints, Joints);
                SkeletonPose.CopyRestPose(skeleton, local);
                clip.Sample(time, local);
                SkeletonPose.ComputeModelTransforms(skeleton, local, model);
                for (var joint = 0; joint < Joints; joint++)
                {
                    _positions[frame * Joints + joint] = model[joint].Translation;
                    var distance = Vector3.Distance(model[joint].Translation, model[root].Translation);
                    if (Broken is null && (!(distance <= MaxJointExtentMeters) || !float.IsFinite(model[joint].GetDeterminant())))
                    {
                        // Reports must stay valid JSON, which has no infinity.
                        Broken = new(AnimationCheckKind.InvalidPose, skeleton.Names[joint], time,
                            float.IsFinite(distance) && distance > MaxJointExtentMeters ? distance : float.MaxValue, MaxJointExtentMeters, "m");
                    }
                }
            }
        }

        public Skeleton Skeleton { get; }
        public AnimationClip Clip { get; }
        public int Joints => Skeleton.JointCount;
        public int Frames { get; }
        public float Step { get; }
        /// <summary>
        /// Between keys the speed is constant and all of its change falls on the key. Dividing by this time instead of
        /// the step makes the same movement measure the same at 30 and at 60 keys per second.
        /// </summary>
        public float KeySpacing { get; }
        public float Duration => Clip.Duration;
        /// <summary>The first pose that cannot be measured.</summary>
        public AnimationCheckMeasurement? Broken { get; }
        public Vector3 Position(int frame, int joint) => _positions[frame * Joints + joint];
        public JointTransform Local(int frame, int joint) => _local[frame * Joints + joint];
        public Vector3 Velocity(int frame, int joint) => (Position(frame + 1, joint) - Position(frame, joint)) / Step;
    }
}
