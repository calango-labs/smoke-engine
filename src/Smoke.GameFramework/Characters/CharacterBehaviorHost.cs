namespace Smoke.Characters;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class CharacterBehaviorAttribute(string id) : Attribute
{
    public string Id { get; } = id;
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class CharacterActionAttribute(string id) : Attribute
{
    public string Id { get; } = id;
}

/// <summary>Portable observations from simulation. The caller retains ownership of world and inventory mutations.</summary>
public readonly record struct CharacterMotion(float Speed, float GaitPhase, bool Alerted, bool Aiming = false,
    bool Crouched = false, bool Driving = false);

public readonly ref struct CharacterTickContext(CharacterAnimator animation, CharacterMotion motion)
{
    public CharacterAnimationControl Animation { get; } = new(animation);
    public CharacterMotion Motion { get; } = motion;
}

/// <summary>Animation commands available to behavior modules during their tick.</summary>
public readonly struct CharacterAnimationControl(CharacterAnimator animator)
{
    public int ActionClip => animator.ActionClip;
    public void SetFloat(int id, float value) => animator.SetFloat(id, value);
    public void SetBool(int id, bool value) => animator.SetBool(id, value);
    public void FireTrigger(int id) => animator.FireTrigger(id);
    public void ClearTriggers(uint mask) => animator.ClearTriggers(mask);
    public void PlayAction(int clip) => animator.PlayAction(clip);
    public void CancelAction() => animator.CancelAction();
}

public interface ICharacterBehavior
{
    void Tick(ref CharacterTickContext context);
}

public interface ICharacterAction
{
    int Priority { get; }
    bool CanInterrupt { get; }
    uint OwnedTriggers { get; }
    void Enter(ref CharacterTickContext context);
    bool Tick(ref CharacterTickContext context);
    void Exit(ref CharacterTickContext context, bool interrupted);
}

/// <summary>Runs one base behavior and one action. Modules are supplied by composition before ticking.</summary>
public sealed class CharacterBehaviorHost
{
    public ICharacterBehavior? Behavior { get; set; }
    public ICharacterAction? Action { get; private set; }

    public bool TryStart(ICharacterAction next, ref CharacterTickContext context)
    {
        if (Action is { } active && (!active.CanInterrupt || next.Priority < active.Priority))
            return false;
        Stop(ref context, interrupted: true);
        Action = next;
        next.Enter(ref context);
        return true;
    }

    public void Tick(ref CharacterTickContext context)
    {
        Behavior?.Tick(ref context);
        if (Action is { } action && !action.Tick(ref context))
            Stop(ref context, interrupted: false);
    }

    public void Stop(ref CharacterTickContext context, bool interrupted = true)
    {
        if (Action is not { } action)
            return;
        Action = null;
        action.Exit(ref context, interrupted);
        if (interrupted)
            context.Animation.ClearTriggers(action.OwnedTriggers);
    }
}
