using System.Numerics;

namespace Smoke.Animation;

/// <summary>Defect categories reported by <see cref="AnimationClipChecker"/>.</summary>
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
    AbruptLinearSpeed,
    UnexpectedRootDisplacement,
    FootSlide
}

/// <summary>
/// Configurable thresholds for <see cref="AnimationClipChecker"/>.
/// Defaults follow 60 Hz gameplay sampling and typical human biomechanics so visible defects fail while clean captures pass.
/// </summary>
public readonly record struct AnimationCheckLimits
{
    /// <summary>Sampling rate used to inspect clips between keyframes, in Hz.</summary>
    public float SampleRateHz { get; init; } = 60f;
    /// <summary>Maximum horizontal drift of a planted foot contact point during support, in metres (25 mm).</summary>
    public float MaxFootSlideMeters { get; init; } = 0.025f;
    /// <summary>Height above a clip's lowest sole sample considered grounded, in metres (10 mm).</summary>
    public float MaxSupportHeightMeters { get; init; } = 0.010f;
    /// <summary>Minimum continuous contact duration treated as a stance phase, in seconds (50 ms).</summary>
    public float MinSupportSeconds { get; init; } = 0.05f;
    /// <summary>Maximum local joint angular speed before flagging a snap/flip, in degrees per second.</summary>
    public float MaxAngularSpeedDegreesPerSecond { get; init; } = 1500f;
    /// <summary>Maximum local joint angular acceleration, in degrees per second squared (500 deg/s change in one 60 Hz step).</summary>
    public float MaxAngularAccelerationDegreesPerSecondSquared { get; init; } = 30000f;
    /// <summary>Maximum model-space joint linear speed, in metres per second.</summary>
    public float MaxLinearSpeedMetersPerSecond { get; init; } = 15f;
    /// <summary>Maximum model-space position gap between loop start and end, in metres (15 mm).</summary>
    public float MaxSeamPositionMeters { get; init; } = 0.015f;
    /// <summary>Maximum local joint rotation gap between loop start and end, in degrees.</summary>
    public float MaxSeamRotationDegrees { get; init; } = 2.0f;
    /// <summary>Minimum model-space velocity jump at the loop seam required to fail, in metres per second.</summary>
    public float MaxSeamVelocityMetersPerSecond { get; init; } = 0.75f;
    /// <summary>Allowed ratio of loop-seam velocity jump over a joint's largest interior velocity change.</summary>
    public float SeamVelocityRatio { get; init; } = 1.5f;
    /// <summary>Maximum unexpected net horizontal root displacement for in-place clips, in metres (30 mm).</summary>
    public float MaxRootDriftMeters { get; init; } = 0.03f;
    /// <summary>Maximum rest-pose translation difference against a reference skeleton, in metres (5 mm).</summary>
    public float MaxRestOffsetMeters { get; init; } = 0.005f;
    /// <summary>Maximum rest-pose rotation difference against a reference skeleton, in degrees.</summary>
    public float MaxRestRotationDegrees { get; init; } = 2.0f;
    /// <summary>Maximum rest-pose scale difference against a reference skeleton.</summary>
    public float MaxRestScaleDelta { get; init; } = 0.01f;
    /// <summary>Minimum distance limit from the root joint used to detect exploded poses, in metres.</summary>
    public float MaxJointExtentMeters { get; init; } = 10f;

    public AnimationCheckLimits() { }

    internal void Validate()
    {
        RequirePositive(SampleRateHz, nameof(SampleRateHz));
        RequireNonNegative(MaxFootSlideMeters, nameof(MaxFootSlideMeters));
        RequireNonNegative(MaxSupportHeightMeters, nameof(MaxSupportHeightMeters));
        RequireNonNegative(MinSupportSeconds, nameof(MinSupportSeconds));
        RequirePositive(MaxAngularSpeedDegreesPerSecond, nameof(MaxAngularSpeedDegreesPerSecond));
        RequirePositive(MaxAngularAccelerationDegreesPerSecondSquared, nameof(MaxAngularAccelerationDegreesPerSecondSquared));
        RequirePositive(MaxLinearSpeedMetersPerSecond, nameof(MaxLinearSpeedMetersPerSecond));
        RequireNonNegative(MaxSeamPositionMeters, nameof(MaxSeamPositionMeters));
        RequireNonNegative(MaxSeamRotationDegrees, nameof(MaxSeamRotationDegrees));
        RequireNonNegative(MaxSeamVelocityMetersPerSecond, nameof(MaxSeamVelocityMetersPerSecond));
        RequirePositive(SeamVelocityRatio, nameof(SeamVelocityRatio));
        RequireNonNegative(MaxRootDriftMeters, nameof(MaxRootDriftMeters));
        RequireNonNegative(MaxRestOffsetMeters, nameof(MaxRestOffsetMeters));
        RequireNonNegative(MaxRestRotationDegrees, nameof(MaxRestRotationDegrees));
        RequireNonNegative(MaxRestScaleDelta, nameof(MaxRestScaleDelta));
        RequirePositive(MaxJointExtentMeters, nameof(MaxJointExtentMeters));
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

/// <summary>Options controlling which checks <see cref="AnimationClipChecker"/> runs.</summary>
public sealed record AnimationCheckOptions
{
    public bool IsLooping { get; init; } = true;
    /// <summary>
    /// Expected world-space horizontal travel velocity of the character while playing an in-place clip, in m/s.
    /// When null, uses validated <see cref="ClipMotionMetadata.AverageVelocity"/> when available, otherwise zero.
    /// </summary>
    public Vector3? ExpectedVelocity { get; init; }
    /// <summary>Allows net horizontal root displacement and measures foot support directly in model space.</summary>
    public bool AllowRootMotion { get; init; }
    /// <summary>Compares bone lengths / rest-pose positions against the reference skeleton when true.</summary>
    public bool CheckRestPoseProportions { get; init; } = true;
    public AnimationCheckLimits Limits { get; init; } = new();
}

/// <summary>A single quality finding emitted by <see cref="AnimationClipChecker"/>.</summary>
public sealed record AnimationCheckIssue(
    string Clip,
    AnimationCheckKind Kind,
    string? Bone,
    float TimeSeconds,
    float Measured,
    float Limit,
    string Unit,
    string Message);

/// <summary>Check result for one clip.</summary>
public sealed record AnimationClipCheckResult(
    string ClipName,
    float DurationSeconds,
    bool Passed,
    AnimationCheckIssue[] Issues);

/// <summary>Aggregate result of checking a skeleton and one or more animation clips.</summary>
public sealed record AnimationCheckReport(
    bool Passed,
    AnimationCheckLimits Limits,
    AnimationCheckIssue[] SkeletonIssues,
    AnimationClipCheckResult[] Clips);

/// <summary>
/// Headless, graphics-free quality checker for <see cref="AnimationClip"/> and <see cref="Skeleton"/> data.
/// Detects foot sliding, abrupt motion, bad loop seams, unexpected root displacement and skeleton mismatches.
/// </summary>
public static class AnimationClipChecker
{
    /// <summary>Checks whether <paramref name="source"/> is compatible with <paramref name="reference"/>.</summary>
    public static AnimationCheckIssue[] CheckSkeletonCompatibility(
        Skeleton source,
        Skeleton reference,
        AnimationCheckOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(reference);
        options ??= new AnimationCheckOptions();
        options.Limits.Validate();
        return CompareSkeletons(source, reference, options.Limits, options.CheckRestPoseProportions);
    }

    /// <summary>Checks all supplied <paramref name="clips"/> on <paramref name="skeleton"/> and optionally against <paramref name="reference"/>.</summary>
    public static AnimationCheckReport Check(
        Skeleton skeleton,
        ReadOnlySpan<AnimationClip> clips,
        Skeleton? reference = null,
        AnimationCheckOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        options ??= new AnimationCheckOptions();
        var limits = options.Limits;
        limits.Validate();

        var skeletonIssues = reference is null
            ? []
            : CompareSkeletons(skeleton, reference, limits, options.CheckRestPoseProportions);

        var clipResults = new AnimationClipCheckResult[clips.Length];
        var passed = skeletonIssues.Length == 0;

        for (var i = 0; i < clips.Length; i++)
        {
            var clip = clips[i] ?? throw new ArgumentException($"Clip at index {i} is null.", nameof(clips));
            var result = CheckClip(skeleton, clip, options, limits);
            clipResults[i] = result;
            passed &= result.Passed;
        }

        return new AnimationCheckReport(passed, limits, skeletonIssues, clipResults);
    }

    private static AnimationCheckIssue[] CompareSkeletons(
        Skeleton source,
        Skeleton reference,
        in AnimationCheckLimits limits,
        bool checkProportions)
    {
        var issues = new List<AnimationCheckIssue>();

        for (var joint = 0; joint < source.JointCount; joint++)
        {
            var name = source.Names[joint];
            if (reference.IndexOf(name) < 0)
            {
                issues.Add(new(
                    string.Empty,
                    AnimationCheckKind.SkeletonMismatch,
                    name,
                    0f,
                    1f,
                    0f,
                    "joint",
                    $"Source skeleton contains unexpected joint '{name}' absent from reference."));
            }
        }

        var missingOrReparented = false;
        for (var joint = 0; joint < reference.JointCount; joint++)
        {
            var name = reference.Names[joint];
            var match = source.IndexOf(name);
            if (match < 0)
            {
                missingOrReparented = true;
                issues.Add(new(
                    string.Empty,
                    AnimationCheckKind.SkeletonMismatch,
                    name,
                    0f,
                    1f,
                    0f,
                    "joint",
                    $"Source skeleton is missing joint '{name}' required by reference."));
                continue;
            }

            var expectedParent = ParentName(reference, joint);
            var actualParent = ParentName(source, match);
            if (!string.Equals(expectedParent, actualParent, StringComparison.Ordinal))
            {
                missingOrReparented = true;
                issues.Add(new(
                    string.Empty,
                    AnimationCheckKind.SkeletonMismatch,
                    name,
                    0f,
                    1f,
                    0f,
                    "parent",
                    $"Joint '{name}' has parent '{actualParent ?? "<root>"}' instead of '{expectedParent ?? "<root>"}'."));
            }
        }

        if (missingOrReparented)
            return [.. issues];

        if (!TryGetRootAbove(source, out var sourceScale, out var sourceRotation) ||
            !TryGetRootAbove(reference, out var referenceScale, out var referenceRotation))
        {
            issues.Add(new(
                string.Empty,
                AnimationCheckKind.SkeletonMismatch,
                source.Names[source.EvaluationOrder[0]],
                0f,
                1f,
                0f,
                "transform",
                "Root parent transform could not be decomposed into valid translation, rotation and scale."));
            return [.. issues];
        }

        var heading = ComputeHeadingAlignment(source, sourceScale, sourceRotation, reference, referenceScale, referenceRotation, limits.MaxRestRotationDegrees);

        for (var joint = 0; joint < reference.JointCount; joint++)
        {
            var name = reference.Names[joint];
            var sourceJoint = source.IndexOf(name);
            var expected = RestInMeters(reference, joint, referenceScale, referenceRotation);
            var actual = RestInMeters(source, sourceJoint, sourceScale, sourceRotation);
            if (reference.Parents[joint] < 0)
            {
                actual = actual with
                {
                    Translation = Vector3.Transform(actual.Translation, heading),
                    Rotation = Quaternion.Normalize(heading * actual.Rotation)
                };
            }

            if (checkProportions)
            {
                var offset = Vector3.Distance(expected.Translation, actual.Translation);
                if (offset > limits.MaxRestOffsetMeters)
                {
                    issues.Add(new(
                        string.Empty,
                        AnimationCheckKind.SkeletonMismatch,
                        name,
                        0f,
                        offset,
                        limits.MaxRestOffsetMeters,
                        "m",
                        $"Joint '{name}' rest position differs by {offset:F4} m (limit {limits.MaxRestOffsetMeters:F4} m)."));
                }
            }

            var scaleDelta = Vector3.Distance(expected.Scale, actual.Scale);
            if (scaleDelta > limits.MaxRestScaleDelta)
            {
                issues.Add(new(
                    string.Empty,
                    AnimationCheckKind.SkeletonMismatch,
                    name,
                    0f,
                    scaleDelta,
                    limits.MaxRestScaleDelta,
                    "scale",
                    $"Joint '{name}' rest scale differs by {scaleDelta:F4} (limit {limits.MaxRestScaleDelta:F4})."));
            }

            var angleDegrees = AngleDegrees(expected.Rotation, actual.Rotation);
            if (angleDegrees > limits.MaxRestRotationDegrees)
            {
                issues.Add(new(
                    string.Empty,
                    AnimationCheckKind.SkeletonMismatch,
                    name,
                    0f,
                    angleDegrees,
                    limits.MaxRestRotationDegrees,
                    "deg",
                    $"Joint '{name}' rest rotation differs by {angleDegrees:F2} deg (limit {limits.MaxRestRotationDegrees:F2} deg)."));
            }
        }

        return [.. issues];
    }

    private static AnimationClipCheckResult CheckClip(
        Skeleton skeleton,
        AnimationClip clip,
        AnimationCheckOptions options,
        in AnimationCheckLimits limits)
    {
        var issues = new List<AnimationCheckIssue>();
        if (clip.JointCount != skeleton.JointCount)
        {
            issues.Add(new(
                clip.Name,
                AnimationCheckKind.SkeletonMismatch,
                null,
                0f,
                clip.JointCount,
                skeleton.JointCount,
                "joint",
                $"Clip '{clip.Name}' targets {clip.JointCount} joints, but skeleton has {skeleton.JointCount}."));
            return new(clip.Name, clip.Duration, false, [.. issues]);
        }

        if (clip.Duration <= 0f || clip.Tracks.IsEmpty)
        {
            issues.Add(new(
                clip.Name,
                AnimationCheckKind.EmptyClip,
                null,
                0f,
                clip.Duration,
                0f,
                "s",
                $"Clip '{clip.Name}' has no duration or animation tracks."));
            return new(clip.Name, clip.Duration, false, [.. issues]);
        }

        var jointCount = skeleton.JointCount;
        var rootJoint = skeleton.Humanoid[HumanoidBone.Hips];
        if (rootJoint < 0)
            rootJoint = skeleton.EvaluationOrder[0];

        var restModel = new Matrix4x4[jointCount];
        SkeletonPose.ComputeModelTransforms(skeleton, skeleton.RestPose, restModel);
        var extentLimit = MathF.Max(limits.MaxJointExtentMeters, ComputeHeight(restModel) * 2.5f);

        var frames = Math.Max(4, (int)MathF.Ceiling(clip.Duration * limits.SampleRateHz));
        var step = clip.Duration / frames;
        var localSamples = new JointTransform[(frames + 1) * jointCount];
        var modelPositions = new Vector3[(frames + 1) * jointCount];
        var localScratch = new JointTransform[jointCount];
        var modelScratch = new Matrix4x4[jointCount];

        for (var frame = 0; frame <= frames; frame++)
        {
            var time = frame == frames ? clip.Duration : frame * step;
            SkeletonPose.CopyRestPose(skeleton, localScratch);
            clip.Sample(time, localScratch);
            SkeletonPose.ComputeModelTransforms(skeleton, localScratch, modelScratch);

            localScratch.CopyTo(localSamples.AsSpan(frame * jointCount, jointCount));
            var rootPos = modelScratch[rootJoint].Translation;
            for (var joint = 0; joint < jointCount; joint++)
            {
                var pos = modelScratch[joint].Translation;
                modelPositions[frame * jointCount + joint] = pos;
                var distance = Vector3.Distance(pos, rootPos);
                if (!IsFinite(pos) || !float.IsFinite(modelScratch[joint].GetDeterminant()) || !(distance <= extentLimit))
                {
                    issues.Add(new(
                        clip.Name,
                        AnimationCheckKind.InvalidPose,
                        skeleton.Names[joint],
                        time,
                        float.IsFinite(distance) ? distance : float.MaxValue,
                        extentLimit,
                        "m",
                        $"Joint '{skeleton.Names[joint]}' has an invalid or exploded pose at {time:F3} s."));
                    return new(clip.Name, clip.Duration, false, [.. issues]);
                }
            }
        }

        // Net horizontal root displacement check.
        var startRoot = modelPositions[rootJoint];
        var endRoot = modelPositions[frames * jointCount + rootJoint];
        var rootDeltaXZ = new Vector3(endRoot.X - startRoot.X, 0f, endRoot.Z - startRoot.Z);
        var rootDrift = rootDeltaXZ.Length();
        if (!options.AllowRootMotion && rootDrift > limits.MaxRootDriftMeters)
        {
            issues.Add(new(
                clip.Name,
                AnimationCheckKind.UnexpectedRootDisplacement,
                skeleton.Names[rootJoint],
                clip.Duration,
                rootDrift,
                limits.MaxRootDriftMeters,
                "m",
                $"Root joint '{skeleton.Names[rootJoint]}' displaced {rootDrift:F3} m horizontally (limit {limits.MaxRootDriftMeters:F3} m)."));
        }

        // Loop seam position, rotation, and velocity continuity checks.
        if (options.IsLooping)
        {
            CheckLoopSeam(skeleton, clip, options.AllowRootMotion, rootJoint, frames, step, jointCount, localSamples, modelPositions, limits, issues);
        }

        // Abrupt angular speed, angular acceleration and linear speed checks.
        CheckMotionSmoothness(skeleton, clip, options.IsLooping, frames, step, jointCount, localSamples, modelPositions, limits, issues);

        // Foot sliding during support phases.
        var groundVelocity = options.ExpectedVelocity
            ?? (!options.AllowRootMotion && clip.Metadata is { IsValidated: true } meta ? meta.AverageVelocity : Vector3.Zero);
        if (options.AllowRootMotion)
            groundVelocity = Vector3.Zero;
        CheckFootSlide(skeleton, clip, options.IsLooping, frames, step, jointCount, restModel, modelPositions, groundVelocity, options.AllowRootMotion ? rootDeltaXZ : Vector3.Zero, limits, issues);

        return new(clip.Name, clip.Duration, issues.Count == 0, [.. issues]);
    }

    private static void CheckLoopSeam(
        Skeleton skeleton,
        AnimationClip clip,
        bool allowRootMotion,
        int rootJoint,
        int frames,
        float step,
        int jointCount,
        JointTransform[] localSamples,
        Vector3[] modelPositions,
        in AnimationCheckLimits limits,
        List<AnimationCheckIssue> issues)
    {
        var maxPosGap = 0f;
        var posJoint = -1;
        var maxRotGap = 0f;
        var rotJoint = -1;
        var maxVelJump = 0f;
        var velJoint = -1;

        var startRoot = modelPositions[rootJoint];
        var endRoot = modelPositions[frames * jointCount + rootJoint];
        var horizontalShift = allowRootMotion
            ? new Vector3(endRoot.X - startRoot.X, 0f, endRoot.Z - startRoot.Z)
            : Vector3.Zero;

        for (var joint = 0; joint < jointCount; joint++)
        {
            var startPos = modelPositions[joint];
            var endPos = modelPositions[frames * jointCount + joint] - horizontalShift;
            var posGap = Vector3.Distance(startPos, endPos);
            if (posGap > limits.MaxSeamPositionMeters && posGap > maxPosGap)
            {
                maxPosGap = posGap;
                posJoint = joint;
            }

            var rotGap = AngleDegrees(localSamples[joint].Rotation, localSamples[frames * jointCount + joint].Rotation);
            if (rotGap > limits.MaxSeamRotationDegrees && rotGap > maxRotGap)
            {
                maxRotGap = rotGap;
                rotJoint = joint;
            }

            var usualChange = 0f;
            for (var frame = 1; frame < frames; frame++)
            {
                var prevVel = (modelPositions[frame * jointCount + joint] - modelPositions[(frame - 1) * jointCount + joint]) / step;
                var nextVel = (modelPositions[(frame + 1) * jointCount + joint] - modelPositions[frame * jointCount + joint]) / step;
                usualChange = MathF.Max(usualChange, Vector3.Distance(prevVel, nextVel));
            }
            var firstVel = (modelPositions[jointCount + joint] - modelPositions[joint]) / step;
            var lastVel = (modelPositions[frames * jointCount + joint] - modelPositions[(frames - 1) * jointCount + joint]) / step;
            var seamJump = Vector3.Distance(firstVel, lastVel);
            var threshold = MathF.Max(limits.MaxSeamVelocityMetersPerSecond, usualChange * limits.SeamVelocityRatio);
            if (seamJump > threshold && seamJump > maxVelJump)
            {
                maxVelJump = seamJump;
                velJoint = joint;
            }
        }

        if (posJoint >= 0)
        {
            issues.Add(new(
                clip.Name,
                AnimationCheckKind.LoopSeamPosition,
                skeleton.Names[posJoint],
                clip.Duration,
                maxPosGap,
                limits.MaxSeamPositionMeters,
                "m",
                $"Loop seam position mismatch on '{skeleton.Names[posJoint]}': {maxPosGap:F4} m (limit {limits.MaxSeamPositionMeters:F4} m)."));
        }

        if (rotJoint >= 0)
        {
            issues.Add(new(
                clip.Name,
                AnimationCheckKind.LoopSeamRotation,
                skeleton.Names[rotJoint],
                clip.Duration,
                maxRotGap,
                limits.MaxSeamRotationDegrees,
                "deg",
                $"Loop seam rotation mismatch on '{skeleton.Names[rotJoint]}': {maxRotGap:F2} deg (limit {limits.MaxSeamRotationDegrees:F2} deg)."));
        }

        if (velJoint >= 0)
        {
            issues.Add(new(
                clip.Name,
                AnimationCheckKind.LoopSeamVelocity,
                skeleton.Names[velJoint],
                clip.Duration,
                maxVelJump,
                limits.MaxSeamVelocityMetersPerSecond,
                "m/s",
                $"Loop seam velocity jump on '{skeleton.Names[velJoint]}': {maxVelJump:F2} m/s (threshold {limits.MaxSeamVelocityMetersPerSecond:F2} m/s and {limits.SeamVelocityRatio:F2}x interior peak)."));
        }
    }

    private static void CheckMotionSmoothness(
        Skeleton skeleton,
        AnimationClip clip,
        bool isLooping,
        int frames,
        float step,
        int jointCount,
        JointTransform[] localSamples,
        Vector3[] modelPositions,
        in AnimationCheckLimits limits,
        List<AnimationCheckIssue> issues)
    {
        var maxAngSpeed = 0f;
        var maxAngSpeedJoint = -1;
        var maxAngSpeedTime = 0f;

        var maxAngAccel = 0f;
        var maxAngAccelJoint = -1;
        var maxAngAccelTime = 0f;

        var maxLinSpeed = 0f;
        var maxLinSpeedJoint = -1;
        var maxLinSpeedTime = 0f;

        var angularVelocities = new Vector3[frames];

        for (var joint = 0; joint < jointCount; joint++)
        {
            for (var frame = 0; frame < frames; frame++)
            {
                var q0 = localSamples[frame * jointCount + joint].Rotation;
                var q1 = localSamples[(frame + 1) * jointCount + joint].Rotation;
                var omega = RotationVectorDegrees(q0, q1) / step;
                angularVelocities[frame] = omega;
                var angSpeed = omega.Length();
                if (angSpeed > limits.MaxAngularSpeedDegreesPerSecond && angSpeed > maxAngSpeed)
                {
                    maxAngSpeed = angSpeed;
                    maxAngSpeedJoint = joint;
                    maxAngSpeedTime = (frame + 1) * step;
                }

                var linSpeed = Vector3.Distance(
                    modelPositions[frame * jointCount + joint],
                    modelPositions[(frame + 1) * jointCount + joint]) / step;
                if (linSpeed > limits.MaxLinearSpeedMetersPerSecond && linSpeed > maxLinSpeed)
                {
                    maxLinSpeed = linSpeed;
                    maxLinSpeedJoint = joint;
                    maxLinSpeedTime = (frame + 1) * step;
                }
            }

            var accelStart = isLooping ? 0 : 1;
            for (var i = accelStart; i < frames; i++)
            {
                var prev = angularVelocities[i == 0 ? frames - 1 : i - 1];
                var next = angularVelocities[i];
                var accel = Vector3.Distance(prev, next) / step;
                if (accel > limits.MaxAngularAccelerationDegreesPerSecondSquared && accel > maxAngAccel)
                {
                    maxAngAccel = accel;
                    maxAngAccelJoint = joint;
                    maxAngAccelTime = i * step;
                }
            }
        }

        if (maxAngSpeedJoint >= 0)
        {
            issues.Add(new(
                clip.Name,
                AnimationCheckKind.AbruptAngularSpeed,
                skeleton.Names[maxAngSpeedJoint],
                maxAngSpeedTime,
                maxAngSpeed,
                limits.MaxAngularSpeedDegreesPerSecond,
                "deg/s",
                $"Abrupt angular speed on '{skeleton.Names[maxAngSpeedJoint]}' at {maxAngSpeedTime:F3} s: {maxAngSpeed:F1} deg/s (limit {limits.MaxAngularSpeedDegreesPerSecond:F1} deg/s)."));
        }

        if (maxAngAccelJoint >= 0)
        {
            issues.Add(new(
                clip.Name,
                AnimationCheckKind.AbruptAngularAcceleration,
                skeleton.Names[maxAngAccelJoint],
                maxAngAccelTime,
                maxAngAccel,
                limits.MaxAngularAccelerationDegreesPerSecondSquared,
                "deg/s^2",
                $"Abrupt angular acceleration on '{skeleton.Names[maxAngAccelJoint]}' at {maxAngAccelTime:F3} s: {maxAngAccel:F1} deg/s^2 (limit {limits.MaxAngularAccelerationDegreesPerSecondSquared:F1} deg/s^2)."));
        }

        if (maxLinSpeedJoint >= 0)
        {
            issues.Add(new(
                clip.Name,
                AnimationCheckKind.AbruptLinearSpeed,
                skeleton.Names[maxLinSpeedJoint],
                maxLinSpeedTime,
                maxLinSpeed,
                limits.MaxLinearSpeedMetersPerSecond,
                "m/s",
                $"Abrupt linear speed on '{skeleton.Names[maxLinSpeedJoint]}' at {maxLinSpeedTime:F3} s: {maxLinSpeed:F2} m/s (limit {limits.MaxLinearSpeedMetersPerSecond:F2} m/s)."));
        }
    }

    private static void CheckFootSlide(
        Skeleton skeleton,
        AnimationClip clip,
        bool isLooping,
        int frames,
        float step,
        int jointCount,
        Matrix4x4[] restModel,
        Vector3[] modelPositions,
        Vector3 groundVelocity,
        Vector3 loopRootDeltaXZ,
        in AnimationCheckLimits limits,
        List<AnimationCheckIssue> issues)
    {
        var rig = skeleton.Humanoid;
        ReadOnlySpan<(int Foot, int Toe)> feet =
        [
            (rig[HumanoidBone.LeftFoot], rig[HumanoidBone.LeftToe]),
            (rig[HumanoidBone.RightFoot], rig[HumanoidBone.RightToe])
        ];

        var sampleCount = isLooping ? frames * 2 : frames + 1;
        var minSupportSamples = Math.Max(2, (int)MathF.Ceiling(limits.MinSupportSeconds / step) + 1);
        var travelXZ = new Vector3(groundVelocity.X, 0f, groundVelocity.Z);

        foreach (var (foot, toe) in feet)
        {
            if (foot < 0)
                continue;

            var footGround = float.PositiveInfinity;
            var toeGround = float.PositiveInfinity;
            for (var frame = 0; frame <= frames; frame++)
            {
                footGround = MathF.Min(footGround, modelPositions[frame * jointCount + foot].Y);
                if (toe >= 0)
                    toeGround = MathF.Min(toeGround, modelPositions[frame * jointCount + toe].Y);
            }

            // Skip feet that remain clearly airborne throughout the clip (e.g. jumps or swimming).
            if (footGround - restModel[foot].Translation.Y > MathF.Max(0.1f, limits.MaxSupportHeightMeters * 3f))
                continue;

            var worstSlide = 0f;
            var worstTime = 0f;
            ReadOnlySpan<(int Joint, float Ground)> points = toe >= 0 && toe != foot
                ? [(foot, footGround), (toe, toeGround)]
                : [(foot, footGround)];

            foreach (var (joint, groundY) in points)
            {
                var runStart = -1;
                for (var s = 0; s <= sampleCount; s++)
                {
                    var grounded = false;
                    if (s < sampleCount)
                    {
                        var frame = isLooping ? s % frames : s;
                        grounded = modelPositions[frame * jointCount + joint].Y - groundY <= limits.MaxSupportHeightMeters;
                    }

                    if (grounded && runStart < 0)
                    {
                        runStart = s;
                    }
                    else if (!grounded && runStart >= 0)
                    {
                        MeasureSupportRun(runStart, s, joint, frames, step, jointCount, isLooping, clip.Duration, modelPositions, travelXZ, loopRootDeltaXZ, minSupportSamples, ref worstSlide, ref worstTime);
                        runStart = -1;
                    }
                }
            }

            if (worstSlide > limits.MaxFootSlideMeters)
            {
                issues.Add(new(
                    clip.Name,
                    AnimationCheckKind.FootSlide,
                    skeleton.Names[foot],
                    worstTime,
                    worstSlide,
                    limits.MaxFootSlideMeters,
                    "m",
                    $"Foot '{skeleton.Names[foot]}' slides {worstSlide:F4} m during support at {worstTime:F3} s (limit {limits.MaxFootSlideMeters:F4} m)."));
            }
        }
    }

    private static void MeasureSupportRun(
        int start,
        int end,
        int joint,
        int frames,
        float step,
        int jointCount,
        bool isLooping,
        float duration,
        Vector3[] modelPositions,
        Vector3 travelXZ,
        Vector3 loopRootDeltaXZ,
        int minSupportSamples,
        ref float worstSlide,
        ref float worstTime)
    {
        if (end - start < minSupportSamples)
            return;

        var startFrame = isLooping ? start % frames : start;
        var startLap = isLooping ? start / frames : 0;
        var anchor = modelPositions[startFrame * jointCount + joint] + loopRootDeltaXZ * startLap + travelXZ * (start * step);
        anchor.Y = 0f;

        for (var s = start + 1; s < end; s++)
        {
            var frame = isLooping ? s % frames : s;
            var lap = isLooping ? s / frames : 0;
            var world = modelPositions[frame * jointCount + joint] + loopRootDeltaXZ * lap + travelXZ * (s * step);
            world.Y = 0f;
            var drift = Vector3.Distance(world, anchor);
            if (drift > worstSlide)
            {
                worstSlide = drift;
                worstTime = (s * step) % MathF.Max(duration, 1e-6f);
            }
        }
    }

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

    private static Quaternion ComputeHeadingAlignment(
        Skeleton source, float sourceScale, Quaternion sourceRotation,
        Skeleton reference, float referenceScale, Quaternion referenceRotation,
        float maxRestRotationDegrees)
    {
        var root = reference.EvaluationOrder[0];
        var sourceRoot = source.IndexOf(reference.Names[root]);
        var expected = RestInMeters(reference, root, referenceScale, referenceRotation);
        var actual = RestInMeters(source, sourceRoot, sourceScale, sourceRotation);
        var turn = Quaternion.Normalize(expected.Rotation * Quaternion.Inverse(actual.Rotation));
        var limitSin = MathF.Sin(float.DegreesToRadians(MathF.Max(maxRestRotationDegrees, 0.01f) * 0.5f));
        return new Vector2(turn.X, turn.Z).Length() < limitSin
            ? Quaternion.Normalize(new Quaternion(0f, turn.Y, 0f, turn.W))
            : Quaternion.Identity;
    }

    private static float ComputeHeight(Matrix4x4[] restModel)
    {
        var minY = float.PositiveInfinity;
        var maxY = float.NegativeInfinity;
        for (var i = 0; i < restModel.Length; i++)
        {
            var y = restModel[i].Translation.Y;
            minY = MathF.Min(minY, y);
            maxY = MathF.Max(maxY, y);
        }
        return float.IsFinite(maxY - minY) ? MathF.Max(0f, maxY - minY) : 0f;
    }

    private static float AngleDegrees(Quaternion a, Quaternion b)
    {
        var dot = MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b)));
        return float.RadiansToDegrees(2f * MathF.Acos(Math.Clamp(dot, 0f, 1f)));
    }

    private static Vector3 RotationVectorDegrees(Quaternion from, Quaternion to)
    {
        var delta = Quaternion.Normalize(Quaternion.Conjugate(from) * to);
        if (delta.W < 0f)
            delta = -delta;
        var xyz = new Vector3(delta.X, delta.Y, delta.Z);
        var sinHalf = xyz.Length();
        if (sinHalf < 1e-6f)
            return Vector3.Zero;
        var angle = 2f * MathF.Atan2(sinHalf, Math.Clamp(delta.W, -1f, 1f));
        return xyz * (float.RadiansToDegrees(angle) / sinHalf);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
