using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>High-level posture gate for motion matching candidates and queries.</summary>
public enum MotionPostureTag : byte
{
    Standing = 0,
    Crouched = 1,
    Aiming = 2
}

/// <summary>Metadata for one indexed frame in <see cref="MotionMatchingDatabase"/>.</summary>
public readonly record struct MotionMatchingCandidate(
    int ClipIndex,
    float TimeSeconds,
    MotionPostureTag Posture,
    bool LeftFootPlanted,
    bool RightFootPlanted,
    bool IsValid);

/// <summary>Group weights and transition penalties for <see cref="MotionMatchingSearcher"/>.</summary>
public readonly record struct MotionMatchingWeights(
    float Trajectory = 1.0f,
    float Feet = 1.0f,
    float Pelvis = 0.75f,
    float Context = 0.5f,
    float SwitchPenalty = 0.15f,
    float ContactPenalty = 0.25f)
{
    public static MotionMatchingWeights Default => new(1.0f, 1.0f, 0.75f, 0.5f, 0.15f, 0.25f);
}

/// <summary>
/// Contiguous 15 Hz, 32-float motion matching candidate database with per-feature Z-score normalization
/// computed over valid frames. Constant features receive zero inverse standard deviation.
/// </summary>
public sealed class MotionMatchingDatabase
{
    public const int FeatureDimensions = 32;
    public const float DefaultSampleRateHz = 15f;
    public const float FutureHorizonSeconds = 0.6f;

    private readonly AnimationClip[] _clips;
    private readonly MotionMatchingCandidate[] _candidates;
    private readonly float[] _features;
    private readonly float[] _means;
    private readonly float[] _invStdDevs;
    private readonly int[] _clipFirstCandidate;
    private readonly int[] _clipCandidateCounts;
    private readonly float _sampleRateHz;

    public MotionMatchingDatabase(
        ReadOnlySpan<AnimationClip> clips,
        ReadOnlySpan<MotionMatchingCandidate> candidates,
        ReadOnlySpan<float> features,
        float sampleRateHz = DefaultSampleRateHz)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(sampleRateHz);
        if (clips.IsEmpty)
            throw new ArgumentException("At least one clip is required.", nameof(clips));
        if (features.Length != candidates.Length * FeatureDimensions)
            throw new ArgumentException($"Expected {candidates.Length * FeatureDimensions} feature floats.", nameof(features));

        foreach (var clip in clips)
            ArgumentNullException.ThrowIfNull(clip, nameof(clips));

        _clips = clips.ToArray();
        _candidates = candidates.ToArray();
        _features = features.ToArray();
        _sampleRateHz = sampleRateHz;
        _means = new float[FeatureDimensions];
        _invStdDevs = new float[FeatureDimensions];
        _clipFirstCandidate = new int[_clips.Length];
        _clipCandidateCounts = new int[_clips.Length];
        Array.Fill(_clipFirstCandidate, -1);

        for (var i = 0; i < _candidates.Length; i++)
        {
            var clipIndex = _candidates[i].ClipIndex;
            if ((uint)clipIndex >= (uint)_clips.Length)
                throw new ArgumentOutOfRangeException(nameof(candidates), $"Candidate {i} references invalid clip index {clipIndex}.");
            if (_clipFirstCandidate[clipIndex] < 0)
                _clipFirstCandidate[clipIndex] = i;
            _clipCandidateCounts[clipIndex]++;
        }

        for (var i = 0; i < _features.Length; i++)
            ArgumentOutOfRangeException.ThrowIfNotFinite(_features[i], nameof(features));

        ComputeNormalization(_candidates, _features, _means, _invStdDevs);
    }

    public int ClipCount => _clips.Length;
    public int CandidateCount => _candidates.Length;
    public float SampleRateHz => _sampleRateHz;
    public long EstimatedFeatureBytes => (long)_features.Length * sizeof(float);
    public ReadOnlySpan<float> Means => _means;
    public ReadOnlySpan<float> InvStdDevs => _invStdDevs;
    public ReadOnlySpan<MotionMatchingCandidate> Candidates => _candidates;

    public AnimationClip GetClip(int clipIndex) => _clips[clipIndex];

    public ref readonly MotionMatchingCandidate GetCandidate(int candidateIndex) => ref _candidates[candidateIndex];

    public ReadOnlySpan<float> GetFeatures(int candidateIndex) =>
        _features.AsSpan(candidateIndex * FeatureDimensions, FeatureDimensions);

    /// <summary>Maps a clip index and local time to the nearest contiguous candidate index in O(1), or -1 if unavailable.</summary>
    public int FindCandidateIndex(int clipIndex, float timeSeconds)
    {
        if ((uint)clipIndex >= (uint)_clips.Length)
            return -1;
        var first = _clipFirstCandidate[clipIndex];
        var count = _clipCandidateCounts[clipIndex];
        if (first < 0 || count <= 0)
            return -1;
        var offset = Math.Clamp((int)MathF.Round(timeSeconds * _sampleRateHz), 0, count - 1);
        var idx = first + offset;
        return _candidates[idx].ClipIndex == clipIndex ? idx : first;
    }

    /// <summary>
    /// Samples authored clips at <paramref name="sampleRateHz"/> on <paramref name="skeleton"/> and extracts
    /// the 32-float trajectory, foot, pelvis, and context feature vector in character-facing local space.
    /// </summary>
    public static MotionMatchingDatabase BuildFromClips(
        Skeleton skeleton,
        ReadOnlySpan<AnimationClip> clips,
        ReadOnlySpan<MotionPostureTag> postures,
        ReadOnlySpan<bool> isLooping = default,
        float sampleRateHz = DefaultSampleRateHz)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(sampleRateHz);
        if (clips.IsEmpty)
            throw new ArgumentException("At least one clip is required.", nameof(clips));
        if (postures.Length != clips.Length)
            throw new ArgumentException("Posture count must match clip count.", nameof(postures));
        if (!isLooping.IsEmpty && isLooping.Length != clips.Length)
            throw new ArgumentException("Loop flag count must match clip count.", nameof(isLooping));

        var hips = skeleton.Humanoid[HumanoidBone.Hips];
        var leftFoot = skeleton.Humanoid[HumanoidBone.LeftFoot];
        var leftToe = skeleton.Humanoid[HumanoidBone.LeftToe];
        var rightFoot = skeleton.Humanoid[HumanoidBone.RightFoot];
        var rightToe = skeleton.Humanoid[HumanoidBone.RightToe];
        if (hips < 0 || leftFoot < 0 || rightFoot < 0)
            throw new InvalidDataException("Skeleton is missing required humanoid hips or foot joints.");

        var restModel = new Matrix4x4[skeleton.JointCount];
        SkeletonPose.ComputeModelTransforms(skeleton, skeleton.RestPose, restModel);
        var restForward = ResolveRestCharacterForwardXZ(restModel, leftFoot, leftToe, rightFoot, rightToe);
        var hipsLocalForward = -Vector3.UnitZ;
        if (Matrix4x4.Invert(restModel[hips], out var invRestHips))
        {
            var transformed = Vector3.TransformNormal(restForward, invRestHips);
            var lenSq = transformed.LengthSquared();
            if (lenSq > 1e-8f)
                hipsLocalForward = transformed / MathF.Sqrt(lenSq);
        }

        var leftTracker = leftToe >= 0 ? new FootContactTracker(leftFoot, leftToe, restModel) : null;
        var rightTracker = rightToe >= 0 ? new FootContactTracker(rightFoot, rightToe, restModel) : null;

        var pose = new JointTransform[skeleton.JointCount];
        var model = new Matrix4x4[skeleton.JointCount];
        var candidateList = new List<MotionMatchingCandidate>();
        var featureList = new List<float>();

        var dt = 1f / sampleRateHz;
        Span<float> vec = stackalloc float[FeatureDimensions];

        for (var c = 0; c < clips.Length; c++)
        {
            var clip = clips[c];
            if (clip.Duration <= 1e-4f)
                continue;
            var posture = postures[c];
            var loops = isLooping.IsEmpty || isLooping[c];
            var steps = Math.Max(1, (int)MathF.Floor(clip.Duration * sampleRateHz));
            leftTracker?.Reset();
            rightTracker?.Reset();

            var avgVel = clip.Metadata is { IsValidated: true } meta
                ? meta.AverageVelocity
                : EstimateInPlaceVelocity(skeleton, clip, hips, leftFoot, rightFoot,
                    restModel[leftFoot].Translation.Y, restModel[rightFoot].Translation.Y, pose, model);

            for (var s = 0; s <= steps; s++)
            {
                var t = MathF.Min(s * dt, clip.Duration);
                var valid = loops ? clip.Duration >= FutureHorizonSeconds : (clip.Duration - t) >= FutureHorizonSeconds;

                SampleModel(skeleton, clip, t, pose, model);
                var hipsPos0 = model[hips].Translation;
                var forward0 = ExtractForwardXZ(model[hips], hipsLocalForward, restForward);
                var yaw0 = MathF.Atan2(-forward0.X, -forward0.Z);
                var invYaw0 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -yaw0);
                var lFoot0 = model[leftFoot].Translation;
                var rFoot0 = model[rightFoot].Translation;

                bool leftPlanted;
                bool rightPlanted;
                if (clip.Metadata is { IsValidated: true } validatedMeta)
                {
                    var normPhase = Math.Clamp(t / clip.Duration, 0f, 1f);
                    _ = validatedMeta.GetContactRegion(FootSide.Left, normPhase, out var lw);
                    _ = validatedMeta.GetContactRegion(FootSide.Right, normPhase, out var rw);
                    leftPlanted = lw >= 0.5f;
                    rightPlanted = rw >= 0.5f;
                }
                else
                {
                    leftPlanted = leftTracker is not null && leftTracker.Update(model, avgVel * t, t).Planted;
                    rightPlanted = rightTracker is not null && rightTracker.Update(model, avgVel * t, t).Planted;
                }

                // Previous sample for velocities.
                var tPrev = loops ? clip.WrapTime(t - dt) : MathF.Max(0f, t - dt);
                var actualDt = loops ? dt : MathF.Abs(t - tPrev);
                if (actualDt < 1e-5f) actualDt = dt;
                SampleModel(skeleton, clip, tPrev, pose, model);
                var hipsPrev = model[hips].Translation - avgVel * actualDt;
                var forwardPrev = ExtractForwardXZ(model[hips], hipsLocalForward, restForward);
                var yawPrev = MathF.Atan2(-forwardPrev.X, -forwardPrev.Z);
                var lFootPrev = model[leftFoot].Translation;
                var rFootPrev = model[rightFoot].Translation;

                vec.Clear();

                // [0..11]: Future XZ positions and facing vectors at 0.2s, 0.4s, 0.6s.
                for (var h = 0; h < 3; h++)
                {
                    var horizon = (h + 1) * 0.2f;
                    var tFut = loops ? clip.WrapTime(t + horizon) : MathF.Min(clip.Duration, t + horizon);
                    SampleModel(skeleton, clip, tFut, pose, model);
                    var worldDelta = (model[hips].Translation + avgVel * horizon) - hipsPos0;
                    var localDelta = Vector3.Transform(worldDelta, invYaw0);
                    var futForward = Vector3.Transform(ExtractForwardXZ(model[hips], hipsLocalForward, restForward), invYaw0);
                    vec[h * 4 + 0] = localDelta.X;
                    vec[h * 4 + 1] = localDelta.Z;
                    vec[h * 4 + 2] = futForward.X;
                    vec[h * 4 + 3] = futForward.Z;
                }

                // [12..23]: 3D pos and vel of left foot (6) + right foot (6) in character local facing space.
                var lLocal = Vector3.Transform(lFoot0 - new Vector3(hipsPos0.X, 0f, hipsPos0.Z), invYaw0);
                var lVel = Vector3.Transform((lFoot0 - lFootPrev) / actualDt, invYaw0);
                var rLocal = Vector3.Transform(rFoot0 - new Vector3(hipsPos0.X, 0f, hipsPos0.Z), invYaw0);
                var rVel = Vector3.Transform((rFoot0 - rFootPrev) / actualDt, invYaw0);
                WriteVec3(vec, 12, lLocal);
                WriteVec3(vec, 15, lVel);
                WriteVec3(vec, 18, rLocal);
                WriteVec3(vec, 21, rVel);

                // [24..27]: 3D pelvis velocity + yaw rate.
                var hipsVel = Vector3.Transform((hipsPos0 - hipsPrev) / actualDt, invYaw0);
                var yawDelta = MathF.Atan2(MathF.Sin(yaw0 - yawPrev), MathF.Cos(yaw0 - yawPrev));
                WriteVec3(vec, 24, hipsVel);
                vec[27] = yawDelta / actualDt;

                // [28..31]: Pelvis height, local planar speed (vx, vz), support reference height.
                vec[28] = hipsPos0.Y;
                vec[29] = hipsVel.X;
                vec[30] = hipsVel.Z;
                vec[31] = MathF.Min(lFoot0.Y, rFoot0.Y);

                candidateList.Add(new MotionMatchingCandidate(c, t, posture, leftPlanted, rightPlanted, valid));
                for (var d = 0; d < FeatureDimensions; d++)
                    featureList.Add(vec[d]);
            }
        }

        return new MotionMatchingDatabase(clips, candidateList.ToArray(), featureList.ToArray(), sampleRateHz);
    }

    private static void ComputeNormalization(
        ReadOnlySpan<MotionMatchingCandidate> candidates,
        ReadOnlySpan<float> features,
        float[] means,
        float[] invStdDevs)
    {
        var validCount = 0;
        Array.Clear(means);
        Array.Clear(invStdDevs);

        for (var i = 0; i < candidates.Length; i++)
        {
            if (!candidates[i].IsValid)
                continue;
            validCount++;
            var offset = i * FeatureDimensions;
            for (var d = 0; d < FeatureDimensions; d++)
                means[d] += features[offset + d];
        }

        if (validCount == 0)
            return;

        var invCount = 1f / validCount;
        for (var d = 0; d < FeatureDimensions; d++)
            means[d] *= invCount;

        for (var i = 0; i < candidates.Length; i++)
        {
            if (!candidates[i].IsValid)
                continue;
            var offset = i * FeatureDimensions;
            for (var d = 0; d < FeatureDimensions; d++)
            {
                var diff = features[offset + d] - means[d];
                invStdDevs[d] += diff * diff;
            }
        }

        for (var d = 0; d < FeatureDimensions; d++)
        {
            var stdDev = MathF.Sqrt(invStdDevs[d] * invCount);
            invStdDevs[d] = stdDev > 1e-4f ? 1f / stdDev : 0f;
        }
    }

    private static void SampleModel(Skeleton skeleton, AnimationClip clip, float time, JointTransform[] pose, Matrix4x4[] model)
    {
        skeleton.RestPose.CopyTo(pose);
        clip.Sample(time, pose);
        SkeletonPose.ComputeModelTransforms(skeleton, pose, model);
    }

    private static Vector3 ResolveRestCharacterForwardXZ(
        ReadOnlySpan<Matrix4x4> restModel,
        int leftFoot,
        int leftToe,
        int rightFoot,
        int rightToe)
    {
        var sum = Vector3.Zero;
        if (leftToe >= 0)
        {
            var d = restModel[leftToe].Translation - restModel[leftFoot].Translation;
            d.Y = 0f;
            if (d.LengthSquared() > 1e-6f)
                sum += Vector3.Normalize(d);
        }
        if (rightToe >= 0)
        {
            var d = restModel[rightToe].Translation - restModel[rightFoot].Translation;
            d.Y = 0f;
            if (d.LengthSquared() > 1e-6f)
                sum += Vector3.Normalize(d);
        }
        if (sum.LengthSquared() > 1e-6f)
            return Vector3.Normalize(sum);

        var right = restModel[rightFoot].Translation - restModel[leftFoot].Translation;
        right.Y = 0f;
        if (right.LengthSquared() > 1e-6f)
        {
            var fwd = Vector3.Cross(Vector3.UnitY, Vector3.Normalize(right));
            if (fwd.LengthSquared() > 1e-6f)
                return Vector3.Normalize(fwd);
        }
        return -Vector3.UnitZ;
    }

    private static Vector3 EstimateInPlaceVelocity(
        Skeleton skeleton,
        AnimationClip clip,
        int hips,
        int leftFoot,
        int rightFoot,
        float restLeftY,
        float restRightY,
        JointTransform[] pose,
        Matrix4x4[] model)
    {
        if (clip.Duration <= 1e-4f)
            return Vector3.Zero;

        var frames = Math.Max(2, (int)MathF.Round(clip.Duration * 30f));
        var step = clip.Duration / frames;

        SampleModel(skeleton, clip, 0f, pose, model);
        var hipsStart = model[hips].Translation;
        SampleModel(skeleton, clip, clip.Duration, pose, model);
        var hipsEnd = model[hips].Translation;
        var rootDisp = hipsEnd - hipsStart;
        rootDisp.Y = 0f;
        // Root-motion clips already carry their horizontal progression on the hips track.
        if (rootDisp.Length() / clip.Duration > 0.15f)
            return Vector3.Zero;

        var prevLeft = Vector3.Zero;
        var prevRight = Vector3.Zero;
        var stanceVelSum = Vector3.Zero;
        var stanceSamples = 0;
        var allVelSum = Vector3.Zero;
        var allSamples = 0;
        const float maxStanceHeightMeters = 0.045f;

        for (var f = 0; f <= frames; f++)
        {
            var t = clip.Duration * f / frames;
            SampleModel(skeleton, clip, t, pose, model);
            var curLeft = model[leftFoot].Translation;
            var curRight = model[rightFoot].Translation;
            if (f > 0)
            {
                var leftAbove = 0.5f * (prevLeft.Y + curLeft.Y) - restLeftY;
                var rightAbove = 0.5f * (prevRight.Y + curRight.Y) - restRightY;
                var leftLower = leftAbove <= rightAbove;
                var delta = leftLower ? (curLeft - prevLeft) : (curRight - prevRight);
                delta.Y = 0f;
                // Opposite of the stance foot's backward slide gives the character's progression velocity.
                var vel = -delta / step;
                allVelSum += vel;
                allSamples++;
                if (MathF.Min(leftAbove, rightAbove) <= maxStanceHeightMeters)
                {
                    stanceVelSum += vel;
                    stanceSamples++;
                }
            }
            prevLeft = curLeft;
            prevRight = curRight;
        }

        if (stanceSamples > 0)
            return stanceVelSum / stanceSamples;
        return allSamples > 0 ? allVelSum / allSamples : Vector3.Zero;
    }

    private static Vector3 ExtractForwardXZ(in Matrix4x4 m, Vector3 localForward, Vector3 fallback = default)
    {
        var raw = Vector3.TransformNormal(localForward, m);
        raw.Y = 0f;
        var lenSq = raw.LengthSquared();
        if (lenSq > 1e-8f)
            return raw / MathF.Sqrt(lenSq);
        return fallback.LengthSquared() > 1e-8f ? fallback : -Vector3.UnitZ;
    }

    private static void WriteVec3(Span<float> dst, int offset, Vector3 v)
    {
        dst[offset] = v.X;
        dst[offset + 1] = v.Y;
        dst[offset + 2] = v.Z;
    }
}
