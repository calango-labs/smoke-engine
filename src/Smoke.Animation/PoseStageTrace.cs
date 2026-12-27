using System.Numerics;

namespace Smoke.Animation;

/// <summary>Compact per-stage diagnostic record emitted by <see cref="PoseStageRecorder"/>.</summary>
public readonly record struct PoseStageSample(
    int Frame,
    string StageName,
    float MaxPositionDeltaMm,
    float MaxAngleDeltaDeg,
    int WorstJointIndex,
    string? WorstJointName,
    string? Detail);

/// <summary>
/// Opt-in, allocation-free ring buffer recorder inspired by UE5 Pose Watch and Rewind Debugger.
/// Captures stage-by-stage joint deltas so AI agents and developers can pinpoint the exact first stage,
/// frame, and joint where a discontinuity or jump occurred.
/// </summary>
public sealed class PoseStageRecorder
{
    private readonly PoseStageSample[] _samples;
    private readonly JointTransform[] _previousStagePose;
    private bool _hasPreviousStage;
    private int _writeIndex;
    private int _count;

    public PoseStageRecorder(int jointCount, int capacity = 2048)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(jointCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        JointCount = jointCount;
        _samples = new PoseStageSample[capacity];
        _previousStagePose = new JointTransform[jointCount];
    }

    public int JointCount { get; }
    public int Count => _count;
    public int Capacity => _samples.Length;

    public void Clear()
    {
        _writeIndex = 0;
        _count = 0;
        _hasPreviousStage = false;
    }

    public void BeginFrame() => _hasPreviousStage = false;

    /// <summary>Records the pose after <paramref name="stageName"/> and computes peak delta vs the previous stage.</summary>
    public PoseStageSample RecordStage(
        Skeleton skeleton,
        int frame,
        string stageName,
        ReadOnlySpan<JointTransform> pose,
        string? detail = null)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (skeleton.JointCount != JointCount || pose.Length != JointCount)
            throw new ArgumentException($"Skeleton and pose must contain {JointCount} joints.");

        var maxPosMm = 0f;
        var maxAngDeg = 0f;
        var worstScore = 0f;
        var worstJoint = 0;

        if (_hasPreviousStage)
        {
            for (var j = 0; j < JointCount; j++)
            {
                var posMm = Vector3.Distance(pose[j].Translation, _previousStagePose[j].Translation) * 1000f;
                var dot = Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(pose[j].Rotation),
                    Quaternion.Normalize(_previousStagePose[j].Rotation))), 0f, 1f);
                var angDeg = float.RadiansToDegrees(2f * MathF.Acos(dot));
                if (posMm > maxPosMm)
                    maxPosMm = posMm;
                if (angDeg > maxAngDeg)
                    maxAngDeg = angDeg;
                var score = MathF.Max(posMm / 80f, angDeg / 35f);
                if (score > worstScore)
                {
                    worstScore = score;
                    worstJoint = j;
                }
            }
        }

        pose.CopyTo(_previousStagePose);
        _hasPreviousStage = true;

        var sample = new PoseStageSample(
            frame,
            stageName,
            maxPosMm,
            maxAngDeg,
            worstJoint,
            skeleton.Names[worstJoint],
            detail);

        _samples[_writeIndex] = sample;
        _writeIndex = (_writeIndex + 1) % _samples.Length;
        if (_count < _samples.Length)
            _count++;
        return sample;
    }

    /// <summary>Reads a recorded sample in chronological order (0 = oldest retained sample).</summary>
    public PoseStageSample GetChronological(int index)
    {
        if ((uint)index >= (uint)_count)
            throw new ArgumentOutOfRangeException(nameof(index));
        var start = (_writeIndex - _count + _samples.Length) % _samples.Length;
        return _samples[(start + index) % _samples.Length];
    }

    /// <summary>Finds the first recorded stage whose delta against the previous stage exceeds either threshold.</summary>
    public bool TryFindFirstDivergentStage(
        float positionJumpThresholdMm,
        float angleJumpThresholdDeg,
        out PoseStageSample divergent)
    {
        for (var i = 0; i < _count; i++)
        {
            var s = GetChronological(i);
            if (s.MaxPositionDeltaMm > positionJumpThresholdMm || s.MaxAngleDeltaDeg > angleJumpThresholdDeg)
            {
                divergent = s;
                return true;
            }
        }
        divergent = default;
        return false;
    }
}
