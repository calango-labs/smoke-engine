using Smoke.Extensions;

namespace Smoke.Characters;

public readonly record struct AnimationMarker<TEvent>(float NormalizedTime, TEvent Id) where TEvent : unmanaged;

public readonly record struct CharacterLayerSample(int Clip, float Time, float Weight);

/// <summary>Character animation parameters and layers. Playback clocks advance independently of pose cadence.</summary>
public sealed class CharacterAnimator
{
    private readonly float[] _floats;
    private readonly bool[] _bools;
    private readonly int _triggerCount;
    private uint _triggers;
    private CharacterLayerPlayback _actionLayer;

    public CharacterAnimator(int floatCount, int boolCount, int triggerCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(floatCount);
        ArgumentOutOfRangeException.ThrowIfNegative(boolCount);
        ArgumentOutOfRangeException.ThrowIfNegative(triggerCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(triggerCount, 32);
        _floats = new float[floatCount];
        _bools = new bool[boolCount];
        _triggerCount = triggerCount;
    }

    public void SetFloat(int id, float value) => _floats[id] = value;
    public float GetFloat(int id) => _floats[id];
    public void SetBool(int id, bool value) => _bools[id] = value;
    public bool GetBool(int id) => _bools[id];
    public void FireTrigger(int id) => _triggers |= TriggerBit(id);
    public void ClearTriggers(uint mask) => _triggers &= ~mask;
    public int ActionClip => _actionLayer.Clip;
    /// <summary>The playback of the action, for a character that changes its clips while it runs.</summary>
    internal ref CharacterLayerPlayback ActionPlayback => ref _actionLayer;
    public void PlayAction(int clip) => _actionLayer.Play(clip);
    public void CancelAction() => _actionLayer.Cancel();
    /// <summary>
    /// Makes the next <see cref="AdvanceAction"/> go to this clip time instead of adding its step. Call it every step to make the action
    /// follow the simulation, so that a blow is seen in the step in which it does damage. Markers on the way are reported once.
    /// </summary>
    /// <example><c>animator.SeekAction(contact * elapsed / windup)</c> reaches the contact of the clip when the windup ends.</example>
    public void SeekAction(float seconds) => _actionLayer.Seek(seconds);

    public int AdvanceAction<TEvent>(float deltaSeconds, float duration, float fadeIn, float fadeOut,
        ReadOnlySpan<AnimationMarker<TEvent>> markers, Span<TEvent> output, out CharacterLayerSample sample)
        where TEvent : unmanaged =>
        _actionLayer.Advance(deltaSeconds, duration, fadeIn, fadeOut, markers, output, out sample);

    public bool ConsumeTrigger(int id)
    {
        var bit = TriggerBit(id);
        var pending = (_triggers & bit) != 0;
        _triggers &= ~bit;
        return pending;
    }

    private uint TriggerBit(int id)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(id);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(id, _triggerCount);
        return 1u << id;
    }
}

/// <summary>Playback state for one layer. Markers use (previous, current], including zero on the first advance.</summary>
public struct CharacterLayerPlayback
{
    private int _clip;
    private float _elapsed;
    private float? _seek;

    public bool Active { get; private set; }
    public readonly int Clip => Active ? _clip : -1;
    /// <summary>The normalized time up to which markers were reported, or -1 before the first advance.</summary>
    internal float ReportedTime { get; private set; }
    /// <summary>Whether <see cref="Continue"/> was called since the clip started.</summary>
    internal bool IsContinued { get; private set; }

    public void Play(int clip)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(clip);
        _clip = clip;
        _elapsed = 0f;
        _seek = null;
        ReportedTime = -1f;
        IsContinued = false;
        Active = true;
    }

    /// <summary>
    /// Keeps the elapsed time for a clip with another duration. The next advance looks at every marker up to the current time again,
    /// so the caller leaves out those already reported.
    /// </summary>
    internal void Continue(float duration)
    {
        _elapsed = MathF.Min(_elapsed, duration);
        ReportedTime = -1f;
        IsContinued = true;
    }

    public void Cancel() => this = default;

    /// <summary>Makes the next <see cref="Advance"/> go to this clip time instead of adding its step.</summary>
    public void Seek(float seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(seconds);
        _seek = seconds;
    }

    /// <summary>Advances all crossed markers even when the caller skips sampling. A short output drops excess markers.</summary>
    public int Advance<TEvent>(float deltaSeconds, float duration, float fadeIn, float fadeOut,
        ReadOnlySpan<AnimationMarker<TEvent>> markers, Span<TEvent> output, out CharacterLayerSample sample)
        where TEvent : unmanaged
    {
        sample = default;
        if (!Active)
            return 0;

        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(duration);
        if (deltaSeconds == 0f)
        {
            sample = Evaluate(_clip, _elapsed, duration, fadeIn, fadeOut);
            return 0;
        }
        var previous = ReportedTime;
        _elapsed = MathF.Min(_seek ?? _elapsed + deltaSeconds, duration);
        _seek = null;
        var current = ReportedTime = _elapsed / duration;
        var count = 0;
        foreach (ref readonly var marker in markers)
        {
            if (count == output.Length)
                break;
            if (marker.NormalizedTime > previous && marker.NormalizedTime <= current)
                output[count++] = marker.Id;
        }

        Active = _elapsed < duration;
        if (Active)
            sample = Evaluate(_clip, _elapsed, duration, fadeIn, fadeOut);
        return count;
    }

    public static CharacterLayerSample Evaluate(int clip, float time, float duration, float fadeIn, float fadeOut)
    {
        var inWeight = fadeIn > 0f ? Math.Clamp(time / fadeIn, 0f, 1f) : 1f;
        var outWeight = fadeOut > 0f ? Math.Clamp((duration - time) / fadeOut, 0f, 1f) : 1f;
        return new CharacterLayerSample(clip, time, MathF.Min(inWeight, outWeight));
    }
}
