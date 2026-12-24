namespace Smoke.Inventory;

/// <summary>Stages an inventory mutation on a value copy before publishing the result.</summary>
public static class InventoryTransaction
{
    public delegate bool Operation<TState, TInputs>(ref TState staged, in TInputs inputs)
        where TState : struct
        where TInputs : allows ref struct;

    public static bool TryApply<TState, TInputs>(ref TState state, in TInputs inputs, Operation<TState, TInputs> operation)
        where TState : struct
        where TInputs : allows ref struct
    {
        var staged = state;
        if (!operation(ref staged, in inputs))
            return false;
        state = staged;
        return true;
    }
}
