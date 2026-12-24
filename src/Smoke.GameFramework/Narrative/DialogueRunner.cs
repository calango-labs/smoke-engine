namespace Smoke.Narrative;

/// <summary>Blackboard precondition evaluated before exposing a dialogue choice or bark.</summary>
public readonly record struct NarrativeCondition(
    NarrativeFactId FactId,
    int MinValue = 1,
    int MaxValue = int.MaxValue)
{
    public bool IsNone => !FactId.IsValid;

    public bool IsSatisfied(in NarrativeBlackboard blackboard)
    {
        if (!FactId.IsValid)
            return true;
        var value = blackboard.GetOrDefault(FactId, 0);
        return value >= MinValue && value <= MaxValue;
    }
}

/// <summary>Blackboard mutation applied when entering a dialogue node or selecting a choice.</summary>
public readonly record struct NarrativeEffect(
    NarrativeFactId FactId,
    int Value = 1,
    bool IsDelta = false)
{
    public void Apply(ref NarrativeBlackboard blackboard)
    {
        if (!FactId.IsValid)
            return;
        if (IsDelta)
            blackboard.Increment(FactId, Value);
        else
            blackboard.Set(FactId, Value);
    }
}

/// <summary>Authored dialogue branch option referencing a target node (-1 terminates the conversation).</summary>
public readonly record struct DialogueChoice(
    int TargetNodeIndex,
    uint TextKeyCode,
    NarrativeCondition Condition = default,
    NarrativeEffect Effect = default);

/// <summary>Single dialogue node referencing a contiguous slice of <see cref="DialogueChoice"/> entries.</summary>
public readonly record struct DialogueNode(
    uint SpeakerCode,
    uint TextKeyCode,
    int FirstChoiceIndex,
    int ChoiceCount,
    NarrativeEffect OnEnterEffect = default);

/// <summary>
/// Deterministic, zero-allocation dialogue state machine executing over caller-supplied node/choice tables
/// and mutating <see cref="NarrativeBlackboard"/> without string allocations.
/// </summary>
public struct DialogueRunner
{
    public int CurrentNodeIndex { get; private set; }
    public bool IsActive { get; private set; }

    public bool Start(
        int rootNodeIndex,
        ReadOnlySpan<DialogueNode> nodes,
        ref NarrativeBlackboard blackboard)
    {
        if ((uint)rootNodeIndex >= (uint)nodes.Length)
        {
            End();
            return false;
        }

        CurrentNodeIndex = rootNodeIndex;
        IsActive = true;
        nodes[rootNodeIndex].OnEnterEffect.Apply(ref blackboard);
        return true;
    }

    public readonly int CollectAvailableChoices(
        ReadOnlySpan<DialogueNode> nodes,
        ReadOnlySpan<DialogueChoice> choices,
        in NarrativeBlackboard blackboard,
        Span<int> destination)
    {
        if (!IsActive || (uint)CurrentNodeIndex >= (uint)nodes.Length || destination.IsEmpty)
            return 0;

        ref readonly var node = ref nodes[CurrentNodeIndex];
        if (node.FirstChoiceIndex < 0 || node.ChoiceCount <= 0)
            return 0;

        var start = node.FirstChoiceIndex;
        var end = Math.Min(choices.Length, start + node.ChoiceCount);
        var written = 0;
        for (var i = start; i < end && written < destination.Length; i++)
        {
            if (choices[i].Condition.IsSatisfied(in blackboard))
                destination[written++] = i;
        }
        return written;
    }

    public bool TrySelectChoice(
        int choiceIndex,
        ReadOnlySpan<DialogueNode> nodes,
        ReadOnlySpan<DialogueChoice> choices,
        ref NarrativeBlackboard blackboard)
    {
        if (!IsActive || (uint)CurrentNodeIndex >= (uint)nodes.Length)
            return false;

        ref readonly var node = ref nodes[CurrentNodeIndex];
        if (choiceIndex < node.FirstChoiceIndex ||
            choiceIndex >= node.FirstChoiceIndex + node.ChoiceCount ||
            (uint)choiceIndex >= (uint)choices.Length)
        {
            return false;
        }

        ref readonly var choice = ref choices[choiceIndex];
        if (!choice.Condition.IsSatisfied(in blackboard))
            return false;

        choice.Effect.Apply(ref blackboard);
        if (choice.TargetNodeIndex < 0 || choice.TargetNodeIndex >= nodes.Length)
        {
            End();
            return true;
        }

        CurrentNodeIndex = choice.TargetNodeIndex;
        nodes[CurrentNodeIndex].OnEnterEffect.Apply(ref blackboard);
        return true;
    }

    public void End()
    {
        CurrentNodeIndex = -1;
        IsActive = false;
    }
}
