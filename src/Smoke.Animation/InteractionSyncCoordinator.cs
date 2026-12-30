using Smoke.Extensions;

namespace Smoke.Animation;

/// <summary>Lifecycle state of a synchronized multi-participant interaction.</summary>
public enum InteractionSyncState : byte
{
    Idle = 0,
    Running = 1,
    Paused = 2,
    Completed = 3,
    Cancelled = 4
}

/// <summary>Clock authority policy determining the master duration of a synchronized interaction.</summary>
public enum InteractionClockAuthority : byte
{
    /// <summary>The first registered (leader) participant's duration drives canonical phase.</summary>
    LeaderDuration = 0,

    /// <summary>The longest active participant's duration drives canonical phase.</summary>
    LongestDuration = 1,

    /// <summary>An explicit caller-supplied master duration drives canonical phase.</summary>
    ExplicitDuration = 2
}

/// <summary>Descriptor for a participant participating in a synchronized animated interaction.</summary>
public readonly record struct SyncParticipantConfig(
    ulong ParticipantId,
    float ClipDurationSeconds,
    float ContactTimeSeconds);

/// <summary>Per-participant synchronized playback time computed from the authoritative <see cref="SyncGroupClock"/>.</summary>
public readonly record struct SyncParticipantSample(
    ulong ParticipantId,
    float ClipTimeSeconds,
    float CanonicalPhase);

/// <summary>Contact event emitted exactly once per expected cycle when the authoritative clock crosses the contact marker.</summary>
public readonly record struct SyncContactEvent(
    long CycleIndex,
    float CanonicalContactPhase,
    int ActiveParticipantCount);

/// <summary>Temporal marker event emitted once when the authoritative clock crosses a caller-supplied canonical phase.</summary>
public readonly record struct SyncMarkerEvent(
    long CycleIndex,
    int MarkerIndex,
    float CanonicalPhase,
    int ActiveParticipantCount);

/// <summary>
/// Allocation-free multi-participant interaction synchronizer built on <see cref="SyncGroupClock"/>.
/// Maps participants with different clip durations onto a single authoritative canonical phase clock
/// so their contact markers align at the exact same canonical phase, firing each contact event once
/// per expected cycle across boundary hits, cycle wraps, large delta jumps, pause/resume, participant
/// removal, and pre-contact cancellation.
/// </summary>
public sealed class InteractionSyncCoordinator
{
    private const float ContactPhaseEpsilon = 1e-6f;

    private readonly List<SyncParticipantConfig> _participants = [];
    private readonly InteractionClockAuthority _authority;
    private readonly float _explicitDurationSeconds;
    private readonly float _canonicalContactPhase;
    private readonly bool _loop;

    private SyncGroupClock _clock;
    private long _cycleIndex;
    private bool _contactFiredThisCycle;
    private bool _startedAtExactZero;

    public InteractionSyncCoordinator(
        InteractionClockAuthority authority = InteractionClockAuthority.LeaderDuration,
        float canonicalContactPhase = 0.5f,
        bool loop = false,
        float explicitDurationSeconds = 1f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(canonicalContactPhase);
        if (canonicalContactPhase < 0f || canonicalContactPhase > 1f)
            throw new ArgumentOutOfRangeException(nameof(canonicalContactPhase), "Canonical contact phase must be in [0, 1].");
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(explicitDurationSeconds);

        _authority = authority;
        _canonicalContactPhase = canonicalContactPhase;
        _loop = loop;
        _explicitDurationSeconds = explicitDurationSeconds;
        State = InteractionSyncState.Idle;
    }

    public InteractionSyncState State { get; private set; }
    public float Phase => _clock.Phase;
    public long CycleIndex => _cycleIndex;
    public int ParticipantCount => _participants.Count;
    public int TotalContactsEmitted { get; private set; }

    public bool AddParticipant(in SyncParticipantConfig config)
    {
        if (config.ParticipantId == 0)
            throw new ArgumentException("ParticipantId must be non-zero.", nameof(config));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(config.ClipDurationSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(config.ContactTimeSeconds);
        if (config.ContactTimeSeconds > config.ClipDurationSeconds)
            throw new ArgumentOutOfRangeException(nameof(config), "ContactTimeSeconds cannot exceed ClipDurationSeconds.");

        for (var i = 0; i < _participants.Count; i++)
        {
            if (_participants[i].ParticipantId == config.ParticipantId)
                return false;
        }

        _participants.Add(config);
        return true;
    }

    /// <summary>
    /// Removes a participant. If fewer than 1 participant remains while running/paused, cancels the sync cleanly.
    /// </summary>
    public bool RemoveParticipant(ulong participantId, bool cancelIfBelowTwo = true)
    {
        for (var i = 0; i < _participants.Count; i++)
        {
            if (_participants[i].ParticipantId == participantId)
            {
                _participants.RemoveAt(i);
                if (State is InteractionSyncState.Running or InteractionSyncState.Paused &&
                    (_participants.Count == 0 || (cancelIfBelowTwo && _participants.Count < 2)))
                {
                    State = InteractionSyncState.Cancelled;
                }
                return true;
            }
        }

        return false;
    }

    public void Start(float initialPhase = 0f)
    {
        if (_participants.Count == 0)
            throw new InvalidOperationException("At least one participant is required to start synchronization.");

        _clock.Reset(initialPhase);
        _cycleIndex = 0;
        _contactFiredThisCycle = false;
        _startedAtExactZero = initialPhase == 0f;
        TotalContactsEmitted = 0;
        State = InteractionSyncState.Running;
    }

    public void Pause()
    {
        if (State == InteractionSyncState.Running)
            State = InteractionSyncState.Paused;
    }

    public void Resume()
    {
        if (State == InteractionSyncState.Paused && _participants.Count > 0)
            State = InteractionSyncState.Running;
    }

    public void Cancel()
    {
        if (State is InteractionSyncState.Running or InteractionSyncState.Paused)
            State = InteractionSyncState.Cancelled;
    }

    /// <summary>Clears all participants and resets coordinator state to <see cref="InteractionSyncState.Idle"/> for reuse.</summary>
    public void Clear()
    {
        _participants.Clear();
        _clock.Reset(0f);
        _cycleIndex = 0;
        _contactFiredThisCycle = false;
        _startedAtExactZero = false;
        TotalContactsEmitted = 0;
        State = InteractionSyncState.Idle;
    }

    /// <summary>
    /// Advances a synchronized interaction by <paramref name="deltaSeconds"/> and writes every
    /// caller-supplied canonical phase marker in <paramref name="canonicalMarkers"/> crossed during this step
    /// into <paramref name="outMarkers"/> (in input order per cycle, dropping excess events when the buffer fills).
    /// </summary>
    public int StepWithMarkers(
        float deltaSeconds,
        ReadOnlySpan<float> canonicalMarkers,
        Span<SyncMarkerEvent> outMarkers)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        if (State != InteractionSyncState.Running || deltaSeconds == 0f || _participants.Count == 0)
            return 0;

        var start = _clock.Phase;
        var includeZero = _startedAtExactZero;
        var cycle = _cycleIndex;
        Step(deltaSeconds, Span<SyncContactEvent>.Empty);

        var written = 0;
        while (written < outMarkers.Length)
        {
            var end = cycle < _cycleIndex || State == InteractionSyncState.Completed ? 1f : _clock.Phase;
            if (end == 0f && cycle == _cycleIndex && _startedAtExactZero)
                break;

            var before = written;
            for (var i = 0; i < canonicalMarkers.Length && written < outMarkers.Length; i++)
            {
                var marker = canonicalMarkers[i];
                if (!float.IsFinite(marker) || marker < 0f || marker > 1f)
                    continue;

                if (marker == 0f ? includeZero : start < marker && marker <= end)
                    outMarkers[written++] = new SyncMarkerEvent(cycle, i, marker, _participants.Count);
            }

            // An empty complete cycle means no later cycle can produce events.
            if (cycle == _cycleIndex || (includeZero && start == 0f && written == before))
                break;
            cycle++;
            start = 0f;
            includeZero = true;
        }

        return written;
    }

    /// <summary>
    /// Advances the authoritative clock by <paramref name="deltaSeconds"/> and writes any triggered
    /// <see cref="SyncContactEvent"/>s (at most one per cycle) into <paramref name="outContacts"/>. Excess contacts are counted but not written.
    /// </summary>
    public int Step(float deltaSeconds, Span<SyncContactEvent> outContacts)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        if (State != InteractionSyncState.Running || deltaSeconds == 0f || _participants.Count == 0)
            return 0;

        var masterDuration = ResolveMasterDuration();
        var phaseDelta = deltaSeconds / masterDuration;
        var emitted = 0;

        if (!_loop)
        {
            var prevPhase = _clock.Phase;
            var nextUnclamped = prevPhase + phaseDelta;
            var nextPhase = MathF.Min(1f, nextUnclamped);

            if (!_contactFiredThisCycle && CrossedContact(prevPhase, nextPhase, _startedAtExactZero))
            {
                _contactFiredThisCycle = true;
                TotalContactsEmitted++;
                if (emitted < outContacts.Length)
                    outContacts[emitted++] = new SyncContactEvent(_cycleIndex, _canonicalContactPhase, _participants.Count);
            }

            _startedAtExactZero = false;
            if (nextUnclamped >= 1f - ContactPhaseEpsilon)
            {
                _clock.Reset(0f);
                State = InteractionSyncState.Completed;
            }
            else
            {
                _clock.Reset(nextPhase);
            }

            return emitted;
        }

        // Count full cycles arithmetically. Subtracting one from a large float can stall forever.
        var start = _clock.Phase;
        var end = (double)start + phaseDelta;
        var cycles = checked((int)Math.Floor(end));
        var residual = (float)(end - cycles);
        if (residual >= 1f - ContactPhaseEpsilon)
        {
            cycles = checked(cycles + 1);
            residual = 0f;
        }

        var first = !_contactFiredThisCycle &&
            CrossedContact(start, cycles > 0 ? 1f : residual, _startedAtExactZero);
        var last = cycles > 0 && residual > 0f && CrossedContact(0f, residual, true);
        var count = checked(Math.Max(0, cycles - 1) + (first ? 1 : 0) + (last ? 1 : 0));
        var nextCycle = checked(_cycleIndex + cycles);
        TotalContactsEmitted = checked(TotalContactsEmitted + count);
        emitted = Math.Min(count, outContacts.Length);
        for (var i = 0; i < emitted; i++)
            outContacts[i] = new SyncContactEvent(_cycleIndex + (first ? 0 : 1) + i, _canonicalContactPhase, _participants.Count);

        _cycleIndex = nextCycle;
        _contactFiredThisCycle = cycles == 0 ? _contactFiredThisCycle || first : last;
        _startedAtExactZero = cycles > 0 && residual == 0f;
        _clock.Reset(residual);
        return emitted;
    }

    /// <summary>
    /// Samples each active participant's local clip time aligned so that all participants reach their
    /// respective <see cref="SyncParticipantConfig.ContactTimeSeconds"/> at the exact same canonical contact phase.
    /// </summary>
    public int SampleParticipants(Span<SyncParticipantSample> destination)
    {
        var count = Math.Min(_participants.Count, destination.Length);
        var phase = State == InteractionSyncState.Completed ? 1f : _clock.Phase;

        for (var i = 0; i < count; i++)
        {
            var p = _participants[i];
            var clipTime = MapCanonicalPhaseToParticipantTime(phase, p.ClipDurationSeconds, p.ContactTimeSeconds);
            destination[i] = new SyncParticipantSample(p.ParticipantId, clipTime, phase);
        }

        return count;
    }

    private float MapCanonicalPhaseToParticipantTime(float phase, float duration, float contactTime)
    {
        if (_canonicalContactPhase <= ContactPhaseEpsilon)
            return phase * duration;
        if (_canonicalContactPhase >= 1f - ContactPhaseEpsilon)
            return phase * duration;

        if (phase <= _canonicalContactPhase)
        {
            var t = phase / _canonicalContactPhase;
            return t * contactTime;
        }
        else
        {
            var t = (phase - _canonicalContactPhase) / (1f - _canonicalContactPhase);
            return contactTime + t * (duration - contactTime);
        }
    }

    private bool CrossedContact(float prevPhase, float nextPhase, bool includeZeroBoundary)
    {
        if (_canonicalContactPhase <= ContactPhaseEpsilon)
            return includeZeroBoundary && nextPhase >= 0f;

        return prevPhase < _canonicalContactPhase + ContactPhaseEpsilon &&
               nextPhase >= _canonicalContactPhase - ContactPhaseEpsilon &&
               (prevPhase < _canonicalContactPhase - ContactPhaseEpsilon || includeZeroBoundary);
    }

    private float ResolveMasterDuration()
    {
        if (_authority == InteractionClockAuthority.ExplicitDuration)
            return _explicitDurationSeconds;

        if (_authority == InteractionClockAuthority.LeaderDuration)
            return _participants[0].ClipDurationSeconds;

        var longest = _participants[0].ClipDurationSeconds;
        for (var i = 1; i < _participants.Count; i++)
        {
            if (_participants[i].ClipDurationSeconds > longest)
                longest = _participants[i].ClipDurationSeconds;
        }

        return longest;
    }
}
