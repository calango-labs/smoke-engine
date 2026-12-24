using Smoke.Extensions;

namespace Smoke.Animation;

/// <summary>Active base selector mode for experimental hybrid locomotion.</summary>
public enum LocomotionSelectorMode : byte
{
    FallbackA = 0,
    MotionMatching = 1
}

/// <summary>Diagnostic result from one <see cref="HybridLocomotionController.Step"/> evaluation.</summary>
public readonly record struct HybridLocomotionResult(
    LocomotionSelectorMode Mode,
    bool PerformedSearch,
    bool JumpedSegment,
    int CandidateIndex,
    float MatchCost);

/// <summary>
/// Allocation-free experimental hybrid locomotion controller (option C): queries <see cref="MotionMatchingDatabase"/>
/// periodically, applies pre-IK inertialization only on segment jumps, and falls back explicitly to option A when
/// no acceptable candidate exists or motion matching is disallowed.
/// </summary>
public sealed class HybridLocomotionController
{
    private readonly PoseInertializer _inertializer;
    private readonly JointTransform[] _previousPose;
    private readonly JointTransform[] _previousPoseBefore;
    private readonly JointTransform[] _targetBefore;
    private readonly JointTransform[] _targetTwoBefore;
    private readonly MotionMatchingCandidateCost[] _topK = new MotionMatchingCandidateCost[5];
    private readonly int _searchIntervalTicks;
    private readonly float _inertializationSeconds;

    private int _activeCandidate = -1;
    private int _activeClipIndex = -1;
    private MotionPostureTag _activePosture;
    private float _activeTime;
    private float _dwellSeconds;
    private float _lastMatchCost;
    private int _ticksSinceSearch;
    private bool _hasHistory;
    private bool _hasSecondHistory;

    public HybridLocomotionController(int jointCount, int searchIntervalTicks = 6, float inertializationSeconds = 0.18f)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(jointCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(searchIntervalTicks);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(inertializationSeconds);

        JointCount = jointCount;
        _searchIntervalTicks = searchIntervalTicks;
        _inertializationSeconds = inertializationSeconds;
        _inertializer = new PoseInertializer(jointCount);
        _previousPose = new JointTransform[jointCount];
        _previousPoseBefore = new JointTransform[jointCount];
        _targetBefore = new JointTransform[jointCount];
        _targetTwoBefore = new JointTransform[jointCount];
    }

    public int JointCount { get; }
    public bool IsInertializing => _inertializer.IsActive;
    public ReadOnlySpan<MotionMatchingCandidateCost> LastTopCandidates => _topK;

    public void Reset()
    {
        _inertializer.Cancel();
        ClearSelection();
        _hasHistory = false;
        _hasSecondHistory = false;
    }

    /// <summary>Feeds a pose evaluated by Fallback A so transitioning back into Motion Matching stays continuous.</summary>
    public void ObserveExternalPose(ReadOnlySpan<JointTransform> pose)
    {
        if (pose.Length != JointCount)
            throw new ArgumentException($"Pose must have {JointCount} joints.", nameof(pose));
        if (_hasHistory)
        {
            _previousPose.AsSpan().CopyTo(_previousPoseBefore);
            _hasSecondHistory = true;
        }
        pose.CopyTo(_previousPose);
        _hasHistory = true;
    }

    public HybridLocomotionResult Step(
        Skeleton skeleton,
        MotionMatchingDatabase? database,
        MotionMatchingSearcher searcher,
        ReadOnlySpan<float> queryFeatures32,
        in MotionMatchingQuery query,
        bool allowMotionMatching,
        float deltaSeconds,
        Span<JointTransform> pose,
        out AnimationClip? selectedClip,
        out float selectedTime)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(searcher);
        if (skeleton.JointCount != JointCount || pose.Length != JointCount)
            throw new ArgumentException($"Skeleton and pose must have {JointCount} joints.");
        if (queryFeatures32.Length != MotionMatchingDatabase.FeatureDimensions)
            throw new ArgumentException($"Expected {MotionMatchingDatabase.FeatureDimensions} query floats.", nameof(queryFeatures32));
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        if (!allowMotionMatching || database is null || database.CandidateCount == 0)
        {
            ClearSelection();
            _inertializer.Cancel();
            selectedClip = null;
            selectedTime = 0f;
            return new HybridLocomotionResult(LocomotionSelectorMode.FallbackA, false, false, -1, float.PositiveInfinity);
        }

        var dt = deltaSeconds;
        var continuingCandidate = -1;
        if (_activeClipIndex >= 0)
        {
            var curClip = database.GetClip(_activeClipIndex);
            _activeTime = curClip.Duration > 1e-4f ? curClip.WrapTime(_activeTime + dt) : 0f;
            _dwellSeconds += dt;
            continuingCandidate = database.FindCandidateIndex(_activeClipIndex, _activeTime);
        }

        var performedSearch = false;
        var jumped = false;
        if (_activeCandidate < 0 || query.AbruptIntent || query.Posture != _activePosture || _ticksSinceSearch >= _searchIntervalTicks)
        {
            performedSearch = true;
            _ticksSinceSearch = 0;
            var effectiveQuery = query with
            {
                ContinuingCandidateIndex = continuingCandidate,
                DwellSeconds = _dwellSeconds
            };
            var search = searcher.Search(database, queryFeatures32, in effectiveQuery, _topK);
            if (!search.Found)
            {
                ClearSelection();
                _inertializer.Cancel();
                selectedClip = null;
                selectedTime = 0f;
                return new HybridLocomotionResult(LocomotionSelectorMode.FallbackA, true, false, -1, search.BestCost);
            }

            if (_activeCandidate < 0 || search.Switched)
            {
                jumped = _activeCandidate >= 0;
                _activeCandidate = search.CandidateIndex;
                _activeClipIndex = search.ClipIndex;
                _activePosture = database.GetCandidate(_activeCandidate).Posture;
                _activeTime = search.TimeSeconds;
                _dwellSeconds = 0f;
            }
            else
            {
                _activeCandidate = continuingCandidate >= 0 ? continuingCandidate : search.CandidateIndex;
            }
            _lastMatchCost = search.BestCost;
        }
        else if (continuingCandidate >= 0)
        {
            _activeCandidate = continuingCandidate;
        }

        _ticksSinceSearch++;

        var active = database.GetClip(_activeClipIndex);
        selectedClip = active;
        selectedTime = _activeTime;

        skeleton.RestPose.CopyTo(pose);
        if (active.Duration > 1e-4f)
            active.Sample(_activeTime, pose);

        if (jumped && _hasHistory && dt > 1e-5f)
        {
            if (_hasSecondHistory && active.Duration > 1e-4f)
            {
                var t1 = active.WrapTime(_activeTime - dt);
                var t2 = active.WrapTime(_activeTime - 2f * dt);
                skeleton.RestPose.CopyTo(_targetBefore);
                active.Sample(t1, _targetBefore);
                skeleton.RestPose.CopyTo(_targetTwoBefore);
                active.Sample(t2, _targetTwoBefore);
                _inertializer.Begin(_previousPose, _previousPoseBefore, _targetBefore, _targetTwoBefore, dt, _inertializationSeconds);
            }
            else
            {
                _inertializer.Begin(_previousPose, pose, _inertializationSeconds);
            }
            _inertializer.Apply(pose, dt);
        }
        else if (_inertializer.IsActive)
        {
            _inertializer.Apply(pose, dt);
        }

        ObserveExternalPose(pose);
        return new HybridLocomotionResult(LocomotionSelectorMode.MotionMatching, performedSearch, jumped, _activeCandidate, _lastMatchCost);
    }

    private void ClearSelection()
    {
        _activeCandidate = -1;
        _activeClipIndex = -1;
        _activeTime = 0f;
        _dwellSeconds = 0f;
        _lastMatchCost = 0f;
        _ticksSinceSearch = 0;
    }
}
