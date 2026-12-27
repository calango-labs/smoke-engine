namespace Smoke.Animation;

/// <summary>One declarative rule inside <see cref="AnimationChooser{TContext, TResult}"/>.</summary>
public readonly record struct AnimationChooserRule<TContext, TResult>(
    string Name,
    Func<TContext, bool> Predicate,
    TResult Value,
    int Priority = 0);

/// <summary>Selection outcome reported by <see cref="AnimationChooser{TContext, TResult}.Evaluate"/>, including the winning rule name for debugging.</summary>
public readonly record struct AnimationChooserMatch<TResult>(
    bool Matched,
    int RuleIndex,
    string RuleName,
    TResult Value);

/// <summary>
/// Declarative, statically typed, zero-allocation chooser table inspired by Unreal Engine 5 Chooser Tables.
/// Compiles rules sorted by descending priority at construction and reports the exact winning rule for diagnostics.
/// </summary>
public sealed class AnimationChooser<TContext, TResult>
{
    private readonly AnimationChooserRule<TContext, TResult>[] _rules;
    private readonly TResult _defaultValue;
    private readonly string _defaultRuleName;

    public AnimationChooser(
        ReadOnlySpan<AnimationChooserRule<TContext, TResult>> rules,
        TResult defaultValue,
        string defaultRuleName = "Default")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultRuleName);

        var compiled = new (AnimationChooserRule<TContext, TResult> Rule, int Order)[rules.Length];
        for (var i = 0; i < rules.Length; i++)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rules[i].Name, nameof(rules));
            ArgumentNullException.ThrowIfNull(rules[i].Predicate, nameof(rules));
            compiled[i] = (rules[i], i);
        }

        Array.Sort(compiled, static (a, b) =>
        {
            var p = b.Rule.Priority.CompareTo(a.Rule.Priority);
            return p != 0 ? p : a.Order.CompareTo(b.Order);
        });

        _rules = new AnimationChooserRule<TContext, TResult>[compiled.Length];
        for (var i = 0; i < compiled.Length; i++)
            _rules[i] = compiled[i].Rule;

        _defaultValue = defaultValue;
        _defaultRuleName = defaultRuleName;
    }

    public int RuleCount => _rules.Length;
    public ReadOnlySpan<AnimationChooserRule<TContext, TResult>> Rules => _rules;

    /// <summary>Evaluates rules in priority order and returns the first match or the configured default. Zero allocations.</summary>
    public AnimationChooserMatch<TResult> Evaluate(TContext context)
    {
        var rules = _rules;
        for (var i = 0; i < rules.Length; i++)
        {
            ref readonly var rule = ref rules[i];
            if (rule.Predicate(context))
                return new AnimationChooserMatch<TResult>(true, i, rule.Name, rule.Value);
        }

        return new AnimationChooserMatch<TResult>(false, -1, _defaultRuleName, _defaultValue);
    }
}
