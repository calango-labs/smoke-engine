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
    private readonly float _inertializationSeconds;
    private readonly bool _useInertialization;
    private object? _lastSourceKey;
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
        _hasHistory = false;
        _hasSecondHistory = false;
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
        {
            var switched = _hasHistory && !ReferenceEquals(activeKey, _lastSourceKey) && deltaSeconds > 1e-5f;
            if (switched)
            {
                if (_hasSecondHistory && cornerCount == 0 && sample.Clip is { Duration: > 1e-4f } active)
                {
                    var t1 = !sample.IsAirborne && sample.ClipTime < deltaSeconds
                        ? active.WrapTime(sample.ClipTime - deltaSeconds)
                        : MathF.Max(0f, sample.ClipTime - deltaSeconds);
                    var t2 = !sample.IsAirborne && sample.ClipTime < 2f * deltaSeconds
                        ? active.WrapTime(sample.ClipTime - 2f * deltaSeconds)
                        : MathF.Max(0f, sample.ClipTime - 2f * deltaSeconds);
                    skeleton.RestPose.CopyTo(_targetBefore);
                    active.Sample(t1, _targetBefore);
                    skeleton.RestPose.CopyTo(_targetTwoBefore);
                    active.Sample(t2, _targetTwoBefore);
                    _inertializer.Begin(_previousPose, _previousPoseBefore, _targetBefore, _targetTwoBefore,
                        deltaSeconds, _inertializationSeconds);
                }
                else if (_hasSecondHistory)
                {
                    _inertializer.Begin(_previousPose, _previousPoseBefore, pose, pose,
                        deltaSeconds, _inertializationSeconds);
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
            _hasHistory = true;
        }

        _lastSourceKey = activeKey;
    }
}
