using Smoke.Mathematics;
using Smoke.Persistence;
using System.Numerics;

namespace Smoke.Camera;

/// <summary>Keyframed 3D camera pose along a cinematic track.</summary>
public readonly record struct CinematicCameraKey(
    long TimeMicroseconds,
    Vector3 Eye,
    Vector3 Target,
    float VerticalFovRadians = MathF.PI / 3f,
    bool IsCut = false);

/// <summary>Authored animation clip playback cue (no procedural skeletal timelines).</summary>
public readonly record struct CinematicClipCue(long TimeMicroseconds, int ClipId, int ActorId);

/// <summary>Audio command cue owned by the cinematic sequence.</summary>
public readonly record struct CinematicAudioCue(long TimeMicroseconds, int AudioCueId);

/// <summary>Subtitle display cue owned by the cinematic sequence.</summary>
public readonly record struct CinematicSubtitleCue(long TimeMicroseconds, long DurationMicroseconds, int SubtitleId);

/// <summary>Gameplay/narrative event cue with deterministic priority for coincident timestamps and explicit skip policy.</summary>
public readonly record struct CinematicEventCue(
    long TimeMicroseconds,
    int EventId,
    int Priority = 0,
    bool ApplyOnSkip = true);

/// <summary>Immutable definition of a multi-track 3D cinematic sequence. All tracks are optional.</summary>
public sealed class CinematicSequenceDefinition
{
    public CinematicSequenceDefinition(
        int sequenceId,
        long durationMicroseconds,
        ReadOnlySpan<CinematicCameraKey> cameraKeys = default,
        ReadOnlySpan<CinematicClipCue> clipCues = default,
        ReadOnlySpan<CinematicAudioCue> audioCues = default,
        ReadOnlySpan<CinematicSubtitleCue> subtitleCues = default,
        ReadOnlySpan<CinematicEventCue> eventCues = default,
        int ownerTag = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(durationMicroseconds);
        SequenceId = sequenceId;
        DurationMicroseconds = durationMicroseconds;
        OwnerTag = ownerTag;

        CameraKeys = cameraKeys.ToArray();
        Array.Sort(CameraKeys, static (a, b) => a.TimeMicroseconds.CompareTo(b.TimeMicroseconds));

        ClipCues = clipCues.ToArray();
        Array.Sort(ClipCues, static (a, b) => a.TimeMicroseconds.CompareTo(b.TimeMicroseconds));

        AudioCues = audioCues.ToArray();
        Array.Sort(AudioCues, static (a, b) => a.TimeMicroseconds.CompareTo(b.TimeMicroseconds));

        SubtitleCues = subtitleCues.ToArray();
        Array.Sort(SubtitleCues, static (a, b) => a.TimeMicroseconds.CompareTo(b.TimeMicroseconds));

        EventCues = eventCues.ToArray();
        // Deterministic ordering: Time ascending, Priority descending, EventId ascending.
        Array.Sort(EventCues, static (a, b) =>
        {
            int t = a.TimeMicroseconds.CompareTo(b.TimeMicroseconds);
            if (t != 0) return t;
            int p = b.Priority.CompareTo(a.Priority);
            return p != 0 ? p : a.EventId.CompareTo(b.EventId);
        });
    }

    public int SequenceId { get; }
    public long DurationMicroseconds { get; }
    public int OwnerTag { get; }
    public CinematicCameraKey[] CameraKeys { get; }
    public CinematicClipCue[] ClipCues { get; }
    public CinematicAudioCue[] AudioCues { get; }
    public CinematicSubtitleCue[] SubtitleCues { get; }
    public CinematicEventCue[] EventCues { get; }
}

/// <summary>Reference-counted input lock coordinator so cinematic release never unlocks another owner's input lock.</summary>
public sealed class InputLockCoordinator
{
    private readonly HashSet<int> _owners = [];
    public bool IsInputLocked => _owners.Count > 0;
    public int ActiveLockCount => _owners.Count;

    public bool AcquireLock(int ownerId) => _owners.Add(ownerId);
    public bool ReleaseLock(int ownerId) => _owners.Remove(ownerId);
    public bool HasLock(int ownerId) => _owners.Contains(ownerId);
}

/// <summary>Playback state of a <see cref="CinematicSequencer"/>.</summary>
public enum CinematicPlaybackState : byte
{
    Idle = 0,
    Playing = 1,
    Paused = 2,
    Completed = 3,
    Skipped = 4,
    Cancelled = 5
}

/// <summary>Optional output sinks invoked by <see cref="CinematicSequencer"/>. All delegates are optional for headless use.</summary>
public readonly record struct CinematicSinks(
    Action<Camera3D>? ApplyCamera = null,
    Action<int, int>? PlayAuthoredClip = null,
    Action<int>? PlayCinematicAudio = null,
    Action<int>? StopCinematicAudio = null,
    Action<int>? ShowSubtitle = null,
    Action<int>? ClearSubtitle = null,
    Action<int>? DispatchEvent = null);

/// <summary>
/// Opt-in 3D cinematic sequence player with typed camera/clip/audio/subtitle/event tracks,
/// smooth interpolation + hard cuts, deterministic coincident-key priority, safe camera and
/// reference-counted input lock restoration, skip-with-state-convergence, and checkpoint support.
/// </summary>
public sealed class CinematicSequencer : ISaveParticipant
{
    private const int CinematicLockOwnerId = 0x43494E45; // "CINE"

    private readonly InputLockCoordinator? _inputLocks;
    private readonly HashSet<int> _activeAudioIds = [];
    private readonly HashSet<int> _activeSubtitleIds = [];
    private CinematicSequenceDefinition? _sequence;
    private Camera3D _savedCamera;
    private bool _hasSavedCamera;
    private bool _holdsInputLock;
    private CinematicPlaybackState _state = CinematicPlaybackState.Idle;
    private long _currentTimeUs;
    private int _nextClipIndex;
    private int _nextAudioIndex;
    private int _nextSubtitleIndex;
    private int _nextEventIndex;

    public CinematicSequencer(InputLockCoordinator? inputLocks = null, string saveSectionId = "world.cinematic")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(saveSectionId);
        _inputLocks = inputLocks;
        SectionId = saveSectionId;
    }

    public string SectionId { get; }
    public uint SchemaVersion => 1;
    public CinematicPlaybackState State => _state;
    public long CurrentTimeMicroseconds => _currentTimeUs;
    public bool IsActive => _state == CinematicPlaybackState.Playing || _state == CinematicPlaybackState.Paused;
    public int? ActiveSequenceId => _sequence?.SequenceId;

    /// <summary>Starts playing <paramref name="sequence"/>, saving <paramref name="currentCamera"/> and acquiring an input lock.</summary>
    public void Play(CinematicSequenceDefinition sequence, in Camera3D currentCamera, in CinematicSinks sinks = default)
    {
        ArgumentNullException.ThrowIfNull(sequence);
        if (IsActive)
            Cancel(in sinks);

        _sequence = sequence;
        _savedCamera = currentCamera;
        _hasSavedCamera = true;
        if (_inputLocks is not null)
            _holdsInputLock = _inputLocks.AcquireLock(CinematicLockOwnerId);

        _state = CinematicPlaybackState.Playing;
        _currentTimeUs = 0;
        _nextClipIndex = 0;
        _nextAudioIndex = 0;
        _nextSubtitleIndex = 0;
        _nextEventIndex = 0;

        // Evaluate initial t=0 camera & cues.
        EvaluateCamera(0, in sinks);
        DispatchCuesUpTo(0, in sinks);
    }

    public void Pause()
    {
        if (_state == CinematicPlaybackState.Playing)
            _state = CinematicPlaybackState.Paused;
    }

    public void Resume()
    {
        if (_state == CinematicPlaybackState.Paused)
            _state = CinematicPlaybackState.Playing;
    }

    /// <summary>Advances playback by <paramref name="deltaMicroseconds"/> (clamping large deltas cleanly to duration).</summary>
    public void Step(long deltaMicroseconds, in CinematicSinks sinks = default)
    {
        if (_state != CinematicPlaybackState.Playing || _sequence is null)
            return;
        ArgumentOutOfRangeException.ThrowIfNegative(deltaMicroseconds);

        long nextTime = Math.Min(_sequence.DurationMicroseconds, _currentTimeUs + deltaMicroseconds);
        _currentTimeUs = nextTime;

        DispatchCuesUpTo(nextTime, in sinks);
        ExpireSubtitles(nextTime, in sinks);
        EvaluateCamera(nextTime, in sinks);

        if (_currentTimeUs >= _sequence.DurationMicroseconds)
            Finish(CinematicPlaybackState.Completed, in sinks);
    }

    /// <summary>Seeks forward or backward to <paramref name="targetTimeMicroseconds"/> and updates camera pose.</summary>
    public void Seek(long targetTimeMicroseconds, in CinematicSinks sinks = default)
    {
        if (!IsActive || _sequence is null)
            return;
        long clamped = Math.Clamp(targetTimeMicroseconds, 0, _sequence.DurationMicroseconds);
        if (clamped >= _currentTimeUs)
        {
            _currentTimeUs = clamped;
            DispatchCuesUpTo(clamped, in sinks);
            ExpireSubtitles(clamped, in sinks);
            EvaluateCamera(clamped, in sinks);
        }
        else
        {
            foreach (int audioId in _activeAudioIds)
                sinks.StopCinematicAudio?.Invoke(audioId);
            _activeAudioIds.Clear();

            foreach (int subId in _activeSubtitleIds)
                sinks.ClearSubtitle?.Invoke(subId);
            _activeSubtitleIds.Clear();

            _nextClipIndex = FindFirstIndexAtOrAfter(_sequence.ClipCues, clamped, static c => c.TimeMicroseconds);
            _nextAudioIndex = FindFirstIndexAtOrAfter(_sequence.AudioCues, clamped, static c => c.TimeMicroseconds);
            _nextSubtitleIndex = FindFirstIndexAtOrAfter(_sequence.SubtitleCues, clamped, static c => c.TimeMicroseconds);
            _nextEventIndex = FindFirstIndexAtOrAfter(_sequence.EventCues, clamped, static c => c.TimeMicroseconds);

            _currentTimeUs = clamped;
            for (var i = 0; i < _nextSubtitleIndex; i++)
            {
                var cue = _sequence.SubtitleCues[i];
                if (cue.TimeMicroseconds < clamped && clamped < cue.TimeMicroseconds + cue.DurationMicroseconds)
                {
                    _activeSubtitleIds.Add(cue.SubtitleId);
                    sinks.ShowSubtitle?.Invoke(cue.SubtitleId);
                }
            }

            DispatchCuesUpTo(clamped, in sinks);
            ExpireSubtitles(clamped, in sinks);
            EvaluateCamera(clamped, in sinks);
        }
    }

    private static int FindFirstIndexAtOrAfter<T>(T[] cues, long timeUs, Func<T, long> getTime)
    {
        for (var i = 0; i < cues.Length; i++)
        {
            if (getTime(cues[i]) >= timeUs)
                return i;
        }
        return cues.Length;
    }

    /// <summary>
    /// Skips to the end: dispatches each remaining <c>ApplyOnSkip == true</c> event exactly once,
    /// discards temporary effects (audio/subtitles/non-persistent events), and restores camera + input locks.
    /// </summary>
    public void Skip(in CinematicSinks sinks = default)
    {
        if (!IsActive || _sequence is null)
            return;

        var events = _sequence.EventCues;
        while (_nextEventIndex < events.Length)
        {
            var evt = events[_nextEventIndex++];
            if (evt.ApplyOnSkip)
                sinks.DispatchEvent?.Invoke(evt.EventId);
        }

        _currentTimeUs = _sequence.DurationMicroseconds;
        Finish(CinematicPlaybackState.Skipped, in sinks);
    }

    /// <summary>Cancels playback immediately without applying remaining events, stopping cinematic audio/subtitles and restoring camera + input.</summary>
    public void Cancel(in CinematicSinks sinks = default)
    {
        if (!IsActive)
            return;
        Finish(CinematicPlaybackState.Cancelled, in sinks);
    }

    public bool CancelIfOwnerTagMatches(int ownerTag, in CinematicSinks sinks = default)
    {
        if (!IsActive || _sequence is null || _sequence.OwnerTag != ownerTag)
            return false;
        Cancel(in sinks);
        return true;
    }

    private void Finish(CinematicPlaybackState terminalState, in CinematicSinks sinks)
    {
        _state = terminalState;

        // Stop only audio and subtitles owned by this cinematic.
        foreach (int audioId in _activeAudioIds)
            sinks.StopCinematicAudio?.Invoke(audioId);
        _activeAudioIds.Clear();

        foreach (int subId in _activeSubtitleIds)
            sinks.ClearSubtitle?.Invoke(subId);
        _activeSubtitleIds.Clear();

        if (_hasSavedCamera)
        {
            sinks.ApplyCamera?.Invoke(_savedCamera);
            _hasSavedCamera = false;
        }

        if (_holdsInputLock && _inputLocks is not null)
        {
            _inputLocks.ReleaseLock(CinematicLockOwnerId);
            _holdsInputLock = false;
        }
    }

    private void DispatchCuesUpTo(long timeUs, in CinematicSinks sinks)
    {
        var seq = _sequence!;

        while (_nextClipIndex < seq.ClipCues.Length && seq.ClipCues[_nextClipIndex].TimeMicroseconds <= timeUs)
        {
            var c = seq.ClipCues[_nextClipIndex++];
            sinks.PlayAuthoredClip?.Invoke(c.ClipId, c.ActorId);
        }

        while (_nextAudioIndex < seq.AudioCues.Length && seq.AudioCues[_nextAudioIndex].TimeMicroseconds <= timeUs)
        {
            var a = seq.AudioCues[_nextAudioIndex++];
            _activeAudioIds.Add(a.AudioCueId);
            sinks.PlayCinematicAudio?.Invoke(a.AudioCueId);
        }

        while (_nextSubtitleIndex < seq.SubtitleCues.Length && seq.SubtitleCues[_nextSubtitleIndex].TimeMicroseconds <= timeUs)
        {
            var s = seq.SubtitleCues[_nextSubtitleIndex++];
            _activeSubtitleIds.Add(s.SubtitleId);
            sinks.ShowSubtitle?.Invoke(s.SubtitleId);
        }

        while (_nextEventIndex < seq.EventCues.Length && seq.EventCues[_nextEventIndex].TimeMicroseconds <= timeUs)
        {
            var e = seq.EventCues[_nextEventIndex++];
            sinks.DispatchEvent?.Invoke(e.EventId);
        }
    }

    private void ExpireSubtitles(long timeUs, in CinematicSinks sinks)
    {
        if (_activeSubtitleIds.Count == 0 || _sequence is null)
            return;

        var subs = _sequence.SubtitleCues;
        for (int i = 0; i < _nextSubtitleIndex; i++)
        {
            var s = subs[i];
            if (_activeSubtitleIds.Contains(s.SubtitleId) && timeUs >= s.TimeMicroseconds + s.DurationMicroseconds)
            {
                _activeSubtitleIds.Remove(s.SubtitleId);
                sinks.ClearSubtitle?.Invoke(s.SubtitleId);
            }
        }
    }

    private void EvaluateCamera(long timeUs, in CinematicSinks sinks)
    {
        if (sinks.ApplyCamera is null || _sequence is null || _sequence.CameraKeys.Length == 0)
            return;

        var keys = _sequence.CameraKeys;
        if (timeUs <= keys[0].TimeMicroseconds || keys.Length == 1)
        {
            var k = keys[0];
            sinks.ApplyCamera(new Camera3D(k.Eye, k.Target, Vector3.UnitY, k.VerticalFovRadians, 0.1f, 200f));
            return;
        }

        int last = keys.Length - 1;
        if (timeUs >= keys[last].TimeMicroseconds)
        {
            var k = keys[last];
            sinks.ApplyCamera(new Camera3D(k.Eye, k.Target, Vector3.UnitY, k.VerticalFovRadians, 0.1f, 200f));
            return;
        }

        // Find active segment [i, i+1].
        for (int i = 0; i < last; i++)
        {
            var a = keys[i];
            var b = keys[i + 1];
            if (timeUs >= a.TimeMicroseconds && timeUs <= b.TimeMicroseconds)
            {
                if (b.IsCut || b.TimeMicroseconds == a.TimeMicroseconds)
                {
                    var active = timeUs == b.TimeMicroseconds ? b : a;
                    sinks.ApplyCamera(new Camera3D(active.Eye, active.Target, Vector3.UnitY, active.VerticalFovRadians, 0.1f, 200f));
                    return;
                }

                float t = (float)(timeUs - a.TimeMicroseconds) / (b.TimeMicroseconds - a.TimeMicroseconds);
                // Smoothstep easing for smooth camera motion.
                float s = t * t * (3f - 2f * t);
                var eye = Vector3.Lerp(a.Eye, b.Eye, s);
                var target = Vector3.Lerp(a.Target, b.Target, s);
                float fov = a.VerticalFovRadians + (b.VerticalFovRadians - a.VerticalFovRadians) * s;
                sinks.ApplyCamera(new Camera3D(eye, target, Vector3.UnitY, fov, 0.1f, 200f));
                return;
            }
        }
    }

    public void WriteState(BinaryWriter writer)
    {
        writer.Write((byte)_state);
        writer.Write(_currentTimeUs);
        writer.Write(_nextClipIndex);
        writer.Write(_nextAudioIndex);
        writer.Write(_nextSubtitleIndex);
        writer.Write(_nextEventIndex);
    }

    public void ReadState(BinaryReader reader, uint schemaVersion)
    {
        if (schemaVersion != 1)
            throw new NotSupportedException($"Unsupported cinematic schema version {schemaVersion}.");
        _state = (CinematicPlaybackState)reader.ReadByte();
        _currentTimeUs = reader.ReadInt64();
        _nextClipIndex = reader.ReadInt32();
        _nextAudioIndex = reader.ReadInt32();
        _nextSubtitleIndex = reader.ReadInt32();
        _nextEventIndex = reader.ReadInt32();
    }
}
