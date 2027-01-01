using System.Numerics;

namespace Smoke.Persistence;

/// <summary>
/// Records one body's pose over fixed simulation steps into storage reserved up front, for time-trial ghosts and
/// replays. Call <see cref="TryAppend"/> once per step, starting with the pose at time zero.
/// </summary>
public sealed class PoseTrackRecorder
{
    // Room for the extra samples that discontinuities store, two for each.
    private const int DiscontinuityReserve = 32;

    private readonly PoseTrack.Key[] _keys;
    private readonly float[] _channels;
    private readonly float _stepSeconds;
    private readonly int _stepsPerSample;
    private readonly int _maxSteps;
    private int _count;
    private int _steps;

    // The newest pose waits in the slot after the stored ones, so a track can always end on it.
    private bool _pending;
    private bool _discontinuity;

    /// <param name="stepSeconds">Length of one fixed step, at most one second.</param>
    /// <param name="stepsPerSample">Steps between stored samples, such as 6 for ten samples per second at 60 Hz.</param>
    /// <param name="channelCount">Caller-defined values per sample, such as steer or wheel spin; may be zero.</param>
    /// <param name="maxDurationSeconds">Longest recording; its storage is allocated here.</param>
    public PoseTrackRecorder(float stepSeconds, int stepsPerSample, int channelCount, float maxDurationSeconds)
    {
        if (!(stepSeconds > 0f && stepSeconds <= 1f))
            throw new ArgumentOutOfRangeException(nameof(stepSeconds));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepsPerSample);
        ArgumentOutOfRangeException.ThrowIfNegative(channelCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channelCount, PoseTrack.MaxChannels);
        if (!(maxDurationSeconds > 0f && float.IsFinite(maxDurationSeconds)))
            throw new ArgumentOutOfRangeException(nameof(maxDurationSeconds));

        var steps = Math.Floor(maxDurationSeconds / (double)stepSeconds + 1e-3);
        var samples = Math.Floor(steps / stepsPerSample) + 2 + DiscontinuityReserve;
        if (steps >= int.MaxValue || samples > PoseTrack.MaxSamples)
            throw new ArgumentOutOfRangeException(nameof(maxDurationSeconds),
                $"The recording would exceed {PoseTrack.MaxSamples} samples.");

        _stepSeconds = stepSeconds;
        _stepsPerSample = stepsPerSample;
        _maxSteps = (int)steps;
        ChannelCount = channelCount;
        _keys = new PoseTrack.Key[(int)samples];
        _channels = new float[(int)samples * channelCount];
    }

    public int ChannelCount { get; }

    /// <summary>Time of the last appended pose, in seconds from the first.</summary>
    public float Duration => (float)(Math.Max(_steps - 1, 0) * (double)_stepSeconds);

    /// <summary>Set once an append was refused; only <see cref="Reset"/> clears it.</summary>
    public bool IsFull { get; private set; }

    /// <summary>
    /// Marks the next appended pose as a jump, such as a respawn, so playback does not slide towards it.
    /// </summary>
    public void MarkDiscontinuity() => _discontinuity = true;

    /// <summary>Records the pose after one fixed step. Does not allocate.</summary>
    /// <returns>
    /// False, recording nothing, when the maximum duration or the sample storage (32 samples are spare for
    /// discontinuities) is used up. What was recorded stays available.
    /// </returns>
    public bool TryAppend(Vector3 position, Quaternion orientation, ReadOnlySpan<float> channels = default)
    {
        if (!IsValid(position.X) || !IsValid(position.Y) || !IsValid(position.Z))
            throw new ArgumentOutOfRangeException(nameof(position));
        var lengthSquared = orientation.LengthSquared();
        if (!(lengthSquared > 1e-12f && float.IsFinite(lengthSquared)))
            throw new ArgumentOutOfRangeException(nameof(orientation));
        if (channels.Length != ChannelCount)
            throw new ArgumentException($"Expected {ChannelCount} channels.", nameof(channels));
        foreach (var value in channels)
        {
            if (!float.IsFinite(value))
                throw new ArgumentOutOfRangeException(nameof(channels));
        }

        var cut = _discontinuity && _steps > 0;
        // A jump also keeps the pose it left from.
        var needed = cut && _pending ? 2 : 1;
        IsFull |= _steps > _maxSteps || _count + needed > _keys.Length;
        if (IsFull)
            return false;

        if (needed == 2)
            _count++;
        _keys[_count] = new PoseTrack.Key(_steps, ToMillimetres(position.X), ToMillimetres(position.Y),
            ToMillimetres(position.Z), PoseTrack.Pack(orientation), cut);
        channels.CopyTo(_channels.AsSpan(_count * ChannelCount));
        _pending = !cut && _steps % _stepsPerSample != 0;
        if (!_pending)
            _count++;
        _steps++;
        _discontinuity = false;
        return true;
    }

    /// <summary>
    /// Copies the recording into an immutable track ending exactly on the last appended pose. Allocates, and leaves
    /// the recorder as it was.
    /// </summary>
    public PoseTrack ToTrack()
    {
        var count = _count + (_pending ? 1 : 0);
        if (count == 0)
            throw new InvalidOperationException("Nothing was recorded.");
        return new PoseTrack(_stepSeconds, ChannelCount, _keys.AsSpan(0, count).ToArray(),
            _channels.AsSpan(0, count * ChannelCount).ToArray());
    }

    /// <summary>Discards the recording for the next lap, keeping the storage.</summary>
    public void Reset()
    {
        _count = 0;
        _steps = 0;
        _pending = false;
        _discontinuity = false;
        IsFull = false;
    }

    private static bool IsValid(float coordinate) => MathF.Abs(coordinate) <= PoseTrack.MaxCoordinate;

    private static int ToMillimetres(float metres) => (int)Math.Round(metres * 1000.0);
}
