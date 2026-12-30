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

    /// <summary>
    /// Advances the authoritative clock by <paramref name="deltaSeconds"/> and writes any triggered
    /// <see cref="SyncContactEvent"/>s (at most one per cycle) into <paramref name="outContacts"/>.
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

        // Looping mode: process large update jumps cycle-by-cycle so every expected cycle emits exactly once.
        var remaining = phaseDelta;
        while (remaining > 0f)
        {
            var prevPhase = _clock.Phase;
            var toCycleEnd = 1f - prevPhase;

            if (remaining >= toCycleEnd - ContactPhaseEpsilon)
            {
                // Crosses cycle boundary [prevPhase -> 1.0].
                if (!_contactFiredThisCycle && CrossedContact(prevPhase, 1f, _startedAtExactZero))
                {
                    _contactFiredThisCycle = true;
                    TotalContactsEmitted++;
                    if (emitted < outContacts.Length)
                        outContacts[emitted++] = new SyncContactEvent(_cycleIndex, _canonicalContactPhase, _participants.Count);
                }

                remaining = MathF.Max(0f, remaining - toCycleEnd);
                _cycleIndex++;
                _contactFiredThisCycle = false;
                _startedAtExactZero = true;
                _clock.Reset(0f);
            }
            else
            {
                var nextPhase = prevPhase + remaining;
                if (!_contactFiredThisCycle && CrossedContact(prevPhase, nextPhase, _startedAtExactZero))
                {
                    _contactFiredThisCycle = true;
                    TotalContactsEmitted++;
                    if (emitted < outContacts.Length)
                        outContacts[emitted++] = new SyncContactEvent(_cycleIndex, _canonicalContactPhase, _participants.Count);
                }

                _startedAtExactZero = false;
                _clock.Reset(nextPhase);
                remaining = 0f;
            }
        }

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
