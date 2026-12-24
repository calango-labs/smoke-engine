namespace Smoke.Animation;

/// <summary>Comparison operator evaluated by <see cref="AnimationGraphTransition"/>.</summary>
public enum AnimationConditionOp : byte
{
    GreaterThan = 0,
    LessThan = 1,
    GreaterOrEqual = 2,
    LessOrEqual = 3,
    ApproximatelyEqual = 4
}

/// <summary>Single numeric parameter predicate for an <see cref="AnimationStateGraph"/> transition.</summary>
public readonly record struct AnimationGraphCondition(int ParameterIndex, AnimationConditionOp Op, float Threshold)
{
    public bool Evaluate(ReadOnlySpan<float> parameters)
    {
        if ((uint)ParameterIndex >= (uint)parameters.Length)
            return false;
        var v = parameters[ParameterIndex];
        return Op switch
        {
            AnimationConditionOp.GreaterThan => v > Threshold,
            AnimationConditionOp.LessThan => v < Threshold,
            AnimationConditionOp.GreaterOrEqual => v >= Threshold,
            AnimationConditionOp.LessOrEqual => v <= Threshold,
            AnimationConditionOp.ApproximatelyEqual => MathF.Abs(v - Threshold) <= 1e-3f,
            _ => false
        };
    }
}

/// <summary>Named clip state inside a declarative <see cref="AnimationStateGraph"/>.</summary>
public readonly record struct AnimationGraphState(
    string Name,
    AnimationClip Clip,
    bool Loop = true,
    float PlaybackSpeed = 1f);

/// <summary>Directed transition between two states in an <see cref="AnimationStateGraph"/>.</summary>
public readonly record struct AnimationGraphTransition(
    int FromState,
    int ToState,
    float CrossfadeSeconds,
    AnimationGraphCondition Condition,
    int Priority = 0);

/// <summary>
/// Immutable, Native AOT-safe declarative animation state graph shared across characters.
/// </summary>
public sealed class AnimationStateGraph
{
    public const int AnyState = -1;

    private readonly AnimationGraphState[] _states;
    private readonly AnimationGraphTransition[] _transitions;

    public AnimationStateGraph(
        AnimationGraphState[] states,
        AnimationGraphTransition[] transitions,
        int parameterCount,
        int defaultStateIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(transitions);
        if (states.Length == 0)
            throw new ArgumentException("An animation state graph requires at least one state.", nameof(states));
        if ((uint)defaultStateIndex >= (uint)states.Length)
            throw new ArgumentOutOfRangeException(nameof(defaultStateIndex));
        ArgumentOutOfRangeException.ThrowIfNegative(parameterCount);

        _states = (AnimationGraphState[])states.Clone();
        _transitions = (AnimationGraphTransition[])transitions.Clone();
        Array.Sort(_transitions, static (a, b) => b.Priority.CompareTo(a.Priority));

        for (var i = 0; i < _transitions.Length; i++)
        {
            var t = _transitions[i];
            if (t.FromState != AnyState && (uint)t.FromState >= (uint)_states.Length)
                throw new ArgumentOutOfRangeException(nameof(transitions), $"Invalid FromState {t.FromState}.");
            if ((uint)t.ToState >= (uint)_states.Length)
                throw new ArgumentOutOfRangeException(nameof(transitions), $"Invalid ToState {t.ToState}.");
        }

        ParameterCount = parameterCount;
        DefaultStateIndex = defaultStateIndex;
    }

    public ReadOnlySpan<AnimationGraphState> States => _states;
    public ReadOnlySpan<AnimationGraphTransition> Transitions => _transitions;
    public int ParameterCount { get; }
    public int DefaultStateIndex { get; }
}

/// <summary>
/// Zero-allocation runtime instance evaluating an <see cref="AnimationStateGraph"/> with smooth crossfades.
/// </summary>
public sealed class AnimationStateGraphRuntime
{
    private readonly AnimationStateGraph _graph;
    private readonly float[] _parameters;
    private int _currentState;
    private float _currentTime;
    private int _previousState = -1;
    private float _previousTime;
    private float _fadeElapsed;
    private float _fadeDuration;

    public AnimationStateGraphRuntime(AnimationStateGraph graph)
    {
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        _parameters = new float[Math.Max(1, graph.ParameterCount)];
        _currentState = graph.DefaultStateIndex;
    }

    /// <summary>Restarts the default state, clearing parameters and any pending crossfade.</summary>
    public void Reset()
    {
        Array.Clear(_parameters);
        _currentState = _graph.DefaultStateIndex;
        _currentTime = 0f;
        _previousState = -1;
        _previousTime = 0f;
        _fadeDuration = 0f;
        _fadeElapsed = 0f;
    }

    public int CurrentStateIndex => _currentState;
    public string CurrentStateName => _graph.States[_currentState].Name;
    public float CurrentStateTime => _currentTime;
    public bool IsTransitioning => _previousState >= 0 && _fadeDuration > 0f && _fadeElapsed < _fadeDuration;

    public void SetParameter(int index, float value)
    {
        if ((uint)index >= (uint)_parameters.Length)
            throw new ArgumentOutOfRangeException(nameof(index));
        _parameters[index] = value;
    }

    public float GetParameter(int index) =>
        (uint)index < (uint)_parameters.Length ? _parameters[index] : 0f;

    public void ForceState(int stateIndex, float crossfadeSeconds = 0f)
    {
        if ((uint)stateIndex >= (uint)_graph.States.Length)
            throw new ArgumentOutOfRangeException(nameof(stateIndex));
        if (stateIndex == _currentState)
            return;

        if (crossfadeSeconds > 1e-4f)
        {
            _previousState = _currentState;
            _previousTime = _currentTime;
            _fadeElapsed = 0f;
            _fadeDuration = crossfadeSeconds;
        }
        else
        {
            _previousState = -1;
            _fadeDuration = 0f;
            _fadeElapsed = 0f;
        }

        _currentState = stateIndex;
        _currentTime = 0f;
    }

    /// <summary>
    /// Evaluates transitions, advances state clocks, and writes the blended local pose into <paramref name="poseOut"/>
    /// with zero heap allocations.
    /// </summary>
    public void UpdateAndSample(
        Skeleton skeleton,
        float deltaSeconds,
        Span<JointTransform> poseOut,
        Span<JointTransform> blendScratch)
    {
        var dt = deltaSeconds > 0f && float.IsFinite(deltaSeconds) ? deltaSeconds : 0f;

        // Evaluate highest-priority matching transition.
        var transitions = _graph.Transitions;
        for (var i = 0; i < transitions.Length; i++)
        {
            ref readonly var tr = ref transitions[i];
            if (tr.ToState == _currentState)
                continue;
            if (tr.FromState != AnimationStateGraph.AnyState && tr.FromState != _currentState)
                continue;
            if (tr.Condition.Evaluate(_parameters))
            {
                ForceState(tr.ToState, tr.CrossfadeSeconds);
                break;
            }
        }

        ref readonly var current = ref _graph.States[_currentState];
        _currentTime = AdvanceTime(_currentTime, dt * current.PlaybackSpeed, current.Clip.Duration, current.Loop);
        skeleton.RestPose.CopyTo(poseOut);
        current.Clip.Sample(_currentTime, poseOut);

        if (_previousState >= 0)
        {
            _fadeElapsed += dt;
            if (_fadeElapsed >= _fadeDuration || _fadeDuration <= 1e-4f)
            {
                _previousState = -1;
                _fadeDuration = 0f;
                _fadeElapsed = 0f;
            }
            else
            {
                ref readonly var prev = ref _graph.States[_previousState];
                _previousTime = AdvanceTime(_previousTime, dt * prev.PlaybackSpeed, prev.Clip.Duration, prev.Loop);
                skeleton.RestPose.CopyTo(blendScratch);
                prev.Clip.Sample(_previousTime, blendScratch);
                var alpha = Math.Clamp(_fadeElapsed / _fadeDuration, 0f, 1f);
                BlendTwo(blendScratch, poseOut, alpha, poseOut);
            }
        }
    }

    private static void BlendTwo(
        ReadOnlySpan<JointTransform> from,
        ReadOnlySpan<JointTransform> to,
        float alpha,
        Span<JointTransform> result)
    {
        for (var i = 0; i < result.Length; i++)
        {
            var a = from[i];
            var b = to[i];
            result[i] = new JointTransform(
                System.Numerics.Vector3.Lerp(a.Translation, b.Translation, alpha),
                System.Numerics.Quaternion.Slerp(a.Rotation, b.Rotation, alpha),
                System.Numerics.Vector3.Lerp(a.Scale, b.Scale, alpha));
        }
    }

    private static float AdvanceTime(float time, float delta, float duration, bool loop)
    {
        if (duration <= 1e-6f)
            return 0f;
        var next = time + delta;
        if (loop)
        {
            next %= duration;
            if (next < 0f)
                next += duration;
            return next;
        }
        return Math.Clamp(next, 0f, duration);
    }
}
