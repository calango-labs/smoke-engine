using Smoke.Extensions;

namespace Smoke.Animation;

/// <summary>
/// Allocation-free pre-IK humanoid locomotion evaluator shared between the game runtime and AnimationLab.
/// Combines periodic angle x speed blending, descent blending, and pre-IK inertialization on discrete switches.
/// </summary>
public sealed class HumanoidLocomotionEvaluator
{
    private readonly PoseInertializer _inertializer;
    private readonly JointTransform[] _previousPose;
    private readonly JointTransform[] _previousPoseBefore;
    private readonly JointTransform[] _targetBefore;
    private readonly JointTransform[] _targetTwoBefore;
    private readonly JointTransform[] _cornerBuffer;
    private readonly JointTransform[] _scratchA;
    private readonly JointTransform[] _scratchB;
    private readonly LocomotionGridCorner[] _corners = new LocomotionGridCorner[4];
    private readonly object _freeLocomotionKey = new();
    private readonly float _inertializationSeconds;
    private readonly bool _useInertialization;
    private object? _lastSourceKey;
    private float _previousDeltaSeconds;
    private float _previousGaitPhase;
    private bool _hasHistory;
    private bool _hasSecondHistory;

    public HumanoidLocomotionEvaluator(int jointCount, float inertializationSeconds = 0.26f, bool useInertialization = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(jointCount);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(inertializationSeconds);

        JointCount = jointCount;
        _inertializationSeconds = inertializationSeconds;
        _useInertialization = useInertialization;
        _inertializer = new PoseInertializer(jointCount);
        _previousPose = new JointTransform[jointCount];
        _previousPoseBefore = new JointTransform[jointCount];
        _targetBefore = new JointTransform[jointCount];
        _targetTwoBefore = new JointTransform[jointCount];
        _cornerBuffer = new JointTransform[4 * jointCount];
        _scratchA = new JointTransform[jointCount];
        _scratchB = new JointTransform[jointCount];
    }

    private int _activeCount;
    public ReadOnlySpan<LocomotionGridCorner> ActiveCorners => _corners.AsSpan(0, _activeCount);
    public int JointCount { get; }
    public bool IsInertializing => _inertializer.IsActive;

    public void Reset()
    {
        _activeCount = 0;
        _inertializer.Cancel();
        _lastSourceKey = null;
        _previousDeltaSeconds = 0f;
        _previousGaitPhase = 0f;
        _hasHistory = false;
        _hasSecondHistory = false;
    }

    /// <summary>Computes the weighted stride length in meters across the currently active periodic grid corners, or -1 if inactive.</summary>
    public float ComputeActiveWeightedStride(IReadOnlyDictionary<AnimationClip, float>? fallbackStrides = null)
    {
        if (_activeCount == 0)
            return -1f;
        var stride = PeriodicLocomotionGrid.ComputeWeightedStride(ActiveCorners, fallbackStrides);
        return stride > 1e-4f ? stride : -1f;
    }

    /// <summary>
    /// Evaluates speed-blended free forward locomotion (<paramref name="walkClip"/>, <paramref name="runClip"/>,
    /// <paramref name="sprintClip"/>) synchronized by <paramref name="sample"/> gait phase with pre-IK inertialization.
    /// </summary>
    public void EvaluateFreeLocomotion(
        Skeleton skeleton,
        in HumanoidLocomotionSample sample,
        AnimationClip? walkClip,
        AnimationClip? runClip,
        AnimationClip? sprintClip,
        float walkSpeed,
        float runSpeed,
        float sprintSpeed,
        float groundSpeed,
        float deltaSeconds,
        Span<JointTransform> pose,
        object? sourceKey = null)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (skeleton.JointCount != JointCount || pose.Length != JointCount)
            throw new ArgumentException($"Pose and skeleton must have {JointCount} joints.");
        ArgumentOutOfRangeException.ThrowIfNotFinite(walkSpeed);
        ArgumentOutOfRangeException.ThrowIfNotFinite(runSpeed);
        ArgumentOutOfRangeException.ThrowIfNotFinite(sprintSpeed);
        ArgumentOutOfRangeException.ThrowIfNotFinite(groundSpeed);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        _activeCount = 0;
        var isFreeClip = walkClip is { Duration: > 1e-4f } w && runClip is { Duration: > 1e-4f } r && !sample.IsAirborne &&
            (ReferenceEquals(sample.Clip, w) || ReferenceEquals(sample.Clip, r) ||
             (sprintClip is { Duration: > 1e-4f } sp0 && ReferenceEquals(sample.Clip, sp0)));

        object? activeKey;
        skeleton.RestPose.CopyTo(pose);
        if (isFreeClip)
        {
            AnimationClip a;
            AnimationClip? b = null;
            var weightB = 0f;
            if (sprintClip is { Duration: > 1e-4f } sp && groundSpeed > runSpeed && sprintSpeed > runSpeed + 1e-3f)
            {
                a = runClip!;
                b = sp;
                weightB = Math.Clamp((groundSpeed - runSpeed) / (sprintSpeed - runSpeed), 0f, 1f);
            }
            else if (groundSpeed > walkSpeed && runSpeed > walkSpeed + 1e-3f)
            {
                a = walkClip!;
                b = runClip!;
                weightB = Math.Clamp((groundSpeed - walkSpeed) / (runSpeed - walkSpeed), 0f, 1f);
            }
            else
            {
                a = walkClip!;
            }

            a.Sample(SyncGroupClock.MapPhaseToClipTime(a, sample.GaitPhase), pose);
            if (b is { Duration: > 1e-4f } clipB && weightB > 1e-3f)
            {
                skeleton.RestPose.CopyTo(_scratchA);
                clipB.Sample(SyncGroupClock.MapPhaseToClipTime(clipB, sample.GaitPhase), _scratchA);
                PoseBlend.Lerp(pose, _scratchA, weightB, pose);
                _corners[0] = new LocomotionGridCorner(a, 1f - weightB);
                _corners[1] = new LocomotionGridCorner(clipB, weightB);
                _activeCount = 2;
            }
            else
            {
                _corners[0] = new LocomotionGridCorner(a, 1f);
                _activeCount = 1;
            }
            activeKey = sourceKey ?? _freeLocomotionKey;
        }
        else
        {
            if (sample.Clip is { Duration: > 1e-4f } active)
                active.Sample(Math.Clamp(sample.ClipTime, 0f, active.Duration), pose);
            activeKey = sample.Clip;
        }

        if (sample.DescentWeight > 1e-3f && sample.DescentGroundClip is { Duration: > 1e-4f } ground)
        {
            skeleton.RestPose.CopyTo(_scratchA);
            ground.Sample(sample.DescentGroundTime % ground.Duration, _scratchA);
            PoseBlend.Lerp(pose, _scratchA, sample.DescentWeight, pose);
        }

        if (_useInertialization)
            ApplyInertialization(skeleton, in sample, activeKey, cornerCount: _activeCount,
                deltaSeconds, pose);
        else
            _lastSourceKey = activeKey;
    }

    public void Evaluate(
        Skeleton skeleton,
        in HumanoidLocomotionSample sample,
        int hipsJoint,
        AnimationClip? turnBridge,
        float bridgeDegrees,
        float deltaSeconds,
        PeriodicLocomotionGrid? periodicGrid,
        bool usePeriodicGrid,
        float moveAngleDegrees,
        float groundSpeed,
        Span<JointTransform> pose)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (skeleton.JointCount != JointCount || pose.Length != JointCount)
            throw new ArgumentException($"Pose and skeleton must have {JointCount} joints.");
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        var corners = _corners.AsSpan();
        var cornerCount = 0;
        if (usePeriodicGrid && periodicGrid is not null && !sample.IsAirborne)
            cornerCount = periodicGrid.Evaluate(moveAngleDegrees, groundSpeed, corners);

        object? activeKey;
        _activeCount = cornerCount;
        if (cornerCount > 0)
        {
            PeriodicLocomotionGrid.Sample(skeleton, corners[..cornerCount], sample.GaitPhase, pose, _cornerBuffer);
            if (sample.DescentWeight > 1e-3f && sample.DescentGroundClip is { Duration: > 1e-4f } ground)
            {
                skeleton.RestPose.CopyTo(_scratchA);
                ground.Sample(sample.DescentGroundTime % ground.Duration, _scratchA);
                PoseBlend.Lerp(pose, _scratchA, sample.DescentWeight, pose);
            }
            activeKey = periodicGrid;
        }
        else if (_useInertialization)
        {
            skeleton.RestPose.CopyTo(pose);
            if (sample.Clip is { Duration: > 1e-4f } active)
                active.Sample(sample.ClipTime, pose);
            if (sample.DescentWeight > 1e-3f && sample.DescentGroundClip is { Duration: > 1e-4f } ground)
            {
                skeleton.RestPose.CopyTo(_scratchA);
                ground.Sample(sample.DescentGroundTime % ground.Duration, _scratchA);
                PoseBlend.Lerp(pose, _scratchA, sample.DescentWeight, pose);
            }
            activeKey = sample.Clip;
        }
        else
        {
            HumanoidLocomotionSampler.Evaluate(skeleton, in sample, hipsJoint, turnBridge, bridgeDegrees,
                pose, _scratchA, _scratchB);
            activeKey = sample.Clip;
        }

        if (_useInertialization)
            ApplyInertialization(skeleton, in sample, activeKey, cornerCount, deltaSeconds, pose);

        if (!_useInertialization)
            _lastSourceKey = activeKey;
    }

    private void ApplyInertialization(
        Skeleton skeleton,
        in HumanoidLocomotionSample sample,
        object? activeKey,
        int cornerCount,
        float deltaSeconds,
        Span<JointTransform> pose)
    {
        var switched = _hasHistory && !ReferenceEquals(activeKey, _lastSourceKey) && deltaSeconds > 1e-5f;
        if (switched)
        {
            var velocityDt = _previousDeltaSeconds > 1e-4f ? _previousDeltaSeconds : deltaSeconds;
            if (_hasSecondHistory && cornerCount == 0 && sample.Clip is { Duration: > 1e-4f } active)
            {
                var rawT1 = sample.ClipTime - deltaSeconds;
                var rawT2 = rawT1 - velocityDt;
                var t1 = !sample.IsAirborne && rawT1 < 0f
                    ? active.WrapTime(rawT1)
                    : MathF.Max(0f, rawT1);
                var t2 = !sample.IsAirborne && rawT2 < 0f
                    ? active.WrapTime(rawT2)
                    : MathF.Max(0f, rawT2);
                skeleton.RestPose.CopyTo(_targetBefore);
                active.Sample(t1, _targetBefore);
                skeleton.RestPose.CopyTo(_targetTwoBefore);
                active.Sample(t2, _targetTwoBefore);
                _inertializer.Begin(_previousPose, _previousPoseBefore, _targetBefore, _targetTwoBefore,
                    velocityDt, _inertializationSeconds);
            }
            else if (_hasSecondHistory && cornerCount > 0 && sample.Clip is { Duration: > 1e-4f } gridClip)
            {
                var deltaPhase = sample.GaitPhase - _previousGaitPhase;
                if (deltaPhase < 0f)
                    deltaPhase += 1f;
                if (!float.IsFinite(deltaPhase) || deltaPhase > deltaSeconds * 3f / gridClip.Duration)
                    deltaPhase = deltaSeconds / gridClip.Duration;
                var phaseRate = deltaPhase / deltaSeconds;
                var phase1 = Wrap01(sample.GaitPhase - deltaPhase);
                var phase2 = Wrap01(phase1 - phaseRate * velocityDt);
                PeriodicLocomotionGrid.Sample(skeleton, _corners.AsSpan(0, cornerCount), phase1, _targetBefore, _cornerBuffer);
                PeriodicLocomotionGrid.Sample(skeleton, _corners.AsSpan(0, cornerCount), phase2, _targetTwoBefore, _cornerBuffer);
                _inertializer.Begin(_previousPose, _previousPoseBefore, _targetBefore, _targetTwoBefore,
                    velocityDt, _inertializationSeconds);
            }
            else if (_hasSecondHistory)
            {
                _inertializer.Begin(_previousPose, _previousPoseBefore, pose, pose,
                    velocityDt, _inertializationSeconds);
            }
            else
            {
                _inertializer.Begin(_previousPose, pose, _inertializationSeconds);
            }
            _inertializer.Apply(pose, deltaSeconds);
        }
        else if (_inertializer.IsActive)
        {
            _inertializer.Apply(pose, deltaSeconds);
        }

        if (_hasHistory)
        {
            _previousPose.AsSpan().CopyTo(_previousPoseBefore);
            _hasSecondHistory = true;
        }
        pose.CopyTo(_previousPose);
        _previousDeltaSeconds = deltaSeconds;
        _previousGaitPhase = sample.GaitPhase;
        _hasHistory = true;
        _lastSourceKey = activeKey;
    }

    private static float Wrap01(float phase)
    {
        var wrapped = phase % 1f;
        if (wrapped < 0f)
            wrapped += 1f;
        return wrapped >= 1f ? 0f : wrapped;
    }
}
