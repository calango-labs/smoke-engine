using Smoke.Extensions;

namespace Smoke.AI;

/// <summary>
/// Lightweight, zero-allocation finite-state tracker for enum-based AI and gameplay states.
/// </summary>
public struct StateMachine<TState> where TState : unmanaged, Enum
{
    public TState CurrentState { get; private set; }
    public TState PreviousState { get; private set; }
    public float TimeInState { get; private set; }
    public int TransitionCount { get; private set; }

    /// <summary>Resets the machine to <paramref name="initialState"/> with zero elapsed time and transitions.</summary>
    public void Initialize(TState initialState)
    {
        CurrentState = initialState;
        PreviousState = initialState;
        TimeInState = 0f;
        TransitionCount = 0;
    }

    /// <summary>Transitions to <paramref name="nextState"/>, returning <c>false</c> if already in that state (unless <paramref name="allowReenter"/> is <c>true</c>).</summary>
    public bool TransitionTo(TState nextState, bool allowReenter = false)
    {
        if (!allowReenter && EqualityComparer<TState>.Default.Equals(CurrentState, nextState))
            return false;

        PreviousState = CurrentState;
        CurrentState = nextState;
        TimeInState = 0f;
        TransitionCount++;
        return true;
    }

    /// <summary>Advances <see cref="TimeInState"/> by <paramref name="dt"/> seconds.</summary>
    public void Step(float dt)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(dt);
        TimeInState += dt;
    }

    /// <summary>Returns <c>true</c> when the current state has been active for at least <paramref name="seconds"/>.</summary>
    public readonly bool HasBeenInStateFor(float seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(seconds);
        return TimeInState >= seconds;
    }
}
