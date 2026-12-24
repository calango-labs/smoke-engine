namespace Smoke.Interaction;

/// <summary>Selects the first action that offers a prompt for the current context.</summary>
public static class OrderedInteraction
{
    public static TAction? Resolve<TAction, TContext, TPrompt>(
        ReadOnlySpan<TAction> actions, in TContext context, Func<TAction, TContext, TPrompt?> getPrompt, out TPrompt? prompt)
        where TAction : class
        where TPrompt : struct
    {
        foreach (var action in actions)
        {
            prompt = getPrompt(action, context);
            if (prompt.HasValue)
                return action;
        }

        prompt = null;
        return null;
    }
}
