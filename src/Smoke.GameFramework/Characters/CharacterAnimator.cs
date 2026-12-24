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
    public void PlayAction(int clip) => _actionLayer.Play(clip);
    public void CancelAction() => _actionLayer.Cancel();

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
    private bool _started;

    public bool Active { get; private set; }
    public readonly int Clip => Active ? _clip : -1;

    public void Play(int clip)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(clip);
        _clip = clip;
        _elapsed = 0f;
        _started = false;
        Active = true;
    }

    public void Cancel() => this = default;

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
        var previous = _started ? _elapsed / duration : -1f;
        _started = true;
        _elapsed = MathF.Min(_elapsed + deltaSeconds, duration);
        var current = _elapsed / duration;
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
