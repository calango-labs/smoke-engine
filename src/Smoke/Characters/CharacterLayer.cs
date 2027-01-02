using Smoke.Animation;
using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>
/// One clip blended over what lies below it in an <see cref="AnimatedCharacter"/>, such as an aim pose or a hit reaction.
/// Changes show in the next <see cref="AnimatedCharacter.Advance"/>, and every change of clip or weight takes the fade of the layer.
/// Create it with <see cref="AnimatedCharacter.AddLayer"/>.
/// </summary>
public sealed class CharacterLayer
{
    private CharacterAnimationSet _set;
    private readonly BoneMask? _mask;
    private readonly float _fade;
    private readonly bool _isAdditive;
    private readonly JointTransform[] _pose;
    // What the layer showed when its clip changed. The new clip fades in from it.
    private readonly JointTransform[] _from;
    // The first frame of an additive clip, whose difference from the other frames is added.
    private readonly JointTransform[] _start;
    private AnimationClip? _clip;
    private bool _isLooping;
    private float? _seek;
    private float _fromWeight;
    private float _shownWeight;

    internal CharacterLayer(CharacterAnimationSet set, BoneMask? mask, float fade, bool overAction, bool isAdditive)
    {
        _set = set;
        _mask = mask;
        _fade = fade;
        _isAdditive = isAdditive;
        IsOverAction = overAction;
        var joints = set.Model.Skeleton.JointCount;
        _pose = new JointTransform[joints];
        _from = new JointTransform[joints];
        _start = isAdditive ? new JointTransform[joints] : [];
    }

    internal bool IsOverAction { get; }

    /// <summary>The clip being shown, also while it fades out. Null when the layer has no effect.</summary>
    public AnimationClip? Clip => _clip;
    /// <summary>The clip time shown, in seconds.</summary>
    public float Time { get; private set; }
    /// <summary>The blend from 0 to 1 that the layer fades to while it plays. It starts at 1.</summary>
    public float Weight
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotNormalized(value);
            field = value;
        }
    } = 1f;
    /// <summary>False once the clip ended or was stopped, even if it is still fading out.</summary>
    public bool IsPlaying { get; private set; }

    /// <summary>Repeats a clip until another call changes it. The same clip keeps its time, so this can be called every step.</summary>
    /// <exception cref="ArgumentException">The clip does not belong to the model.</exception>
    public void Loop(AnimationClip clip)
    {
        if (!IsPlaying || !_isLooping || !ReferenceEquals(clip, _clip))
            Start(clip, isLooping: true);
    }

    /// <summary>Plays a clip once from its start, also when it is already playing. It fades out as it ends.</summary>
    /// <exception cref="ArgumentException">The clip does not belong to the model.</exception>
    public void Play(AnimationClip clip) => Start(clip, isLooping: false);

    /// <summary>Fades the clip out.</summary>
    public void Stop() => IsPlaying = false;

    /// <summary>
    /// Makes the next <see cref="AnimatedCharacter.Advance"/> show this clip time instead of adding its step. Call it every step to
    /// make the clip follow the simulation, so that a blow is seen in the step in which it does damage.
    /// </summary>
    /// <example><c>layer.Seek(contact * elapsed / windup)</c> reaches the contact of the clip when the windup ends.</example>
    public void Seek(float seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(seconds);
        _seek = seconds;
    }

    internal void Clear()
    {
        _clip = null;
        _seek = null;
        IsPlaying = false;
        Time = _shownWeight = _fromWeight = 0f;
    }

    private void Start(AnimationClip clip, bool isLooping)
    {
        _set.RequireClip(clip, nameof(clip));
        if (!(clip.Duration > 0f))
            throw new ArgumentException($"Clip '{clip.Name}' has no duration.", nameof(clip));
        _fromWeight = 0f;
        if (_shownWeight > 0f && _fade > 0f)
        {
            _pose.CopyTo(_from, 0);
            _fromWeight = 1f;
        }
        _clip = clip;
        _isLooping = isLooping;
        _seek = null;
        Time = 0f;
        IsPlaying = true;
        SampleStart();
    }

    /// <summary>
    /// Continues with the clip of the same name in another set, at the same time and weight. Clears the layer when the set has no such clip.
    /// </summary>
    internal void ReplaceSet(CharacterAnimationSet set)
    {
        _set = set;
        if (_clip is not { } old)
            return;
        _clip = null;
        foreach (var clip in set.Model.Clips)
        {
            if (clip.Name == old.Name && clip.Duration > 0f)
            {
                _clip = clip;
                break;
            }
        }
        if (_clip is null)
            Clear();
        else
            SampleStart();
    }

    private void SampleStart()
    {
        if (!_isAdditive)
            return;
        _set.Model.Skeleton.RestPose.CopyTo(_start);
        _clip!.Sample(0f, _start);
    }

    /// <summary>Moves the clock and the fades, and samples the clip.</summary>
    internal void Advance(float deltaTime)
    {
        if (_clip is null)
            return;
        var time = Time;
        if (deltaTime > 0f)
        {
            time = _seek ?? Time + deltaTime;
            _seek = null;
        }
        Time = _isLooping ? _clip.WrapTime(time) : MathF.Min(time, _clip.Duration);
        // A short clip still reaches half of its fade.
        if (!_isLooping && Time >= _clip.Duration - MathF.Min(_fade, _clip.Duration * 0.5f))
            IsPlaying = false;

        var step = _fade > 0f ? deltaTime / _fade : 1f;
        var target = IsPlaying ? Weight : 0f;
        _shownWeight = target > _shownWeight ? MathF.Min(target, _shownWeight + step) : MathF.Max(target, _shownWeight - step);
        _fromWeight = MathF.Max(0f, _fromWeight - step);
        if (_shownWeight <= 0f)
        {
            if (!IsPlaying)
                Clear();
            return;
        }

        _set.Model.Skeleton.RestPose.CopyTo(_pose);
        _clip.Sample(Time, _pose);
        if (_isAdditive)
        {
            for (var joint = 0; joint < _pose.Length; joint++)
            {
                var (pose, start) = (_pose[joint], _start[joint]);
                _pose[joint] = new(pose.Translation - start.Translation, Quaternion.Normalize(Quaternion.Inverse(start.Rotation) * pose.Rotation),
                    pose.Scale - start.Scale + Vector3.One);
            }
        }
        if (_fromWeight > 0f)
            PoseBlend.Lerp(_pose, _from, _fromWeight, _pose);
    }

    internal void Apply(Span<JointTransform> pose)
    {
        if (_shownWeight <= 0f)
            return;
        if (_isAdditive)
        {
            for (var joint = 0; joint < pose.Length; joint++)
            {
                var weight = _mask is null ? _shownWeight : _mask.Weights[joint] * _shownWeight;
                if (weight <= 0f)
                    continue;
                ref var target = ref pose[joint];
                var change = PoseBlend.Lerp(JointTransform.Identity, _pose[joint], weight);
                target = new(target.Translation + change.Translation, Quaternion.Normalize(target.Rotation * change.Rotation), target.Scale + change.Scale - Vector3.One);
            }
        }
        else if (_mask is null)
            PoseBlend.Lerp(pose, _pose, _shownWeight, pose);
        else
            PoseBlend.BlendMasked(pose, _pose, _mask, _shownWeight, pose);
    }
}
