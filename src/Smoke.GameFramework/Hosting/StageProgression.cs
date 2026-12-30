using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Hosting;

/// <summary>Stable authored entry point inside a stage with world position and orientation.</summary>
public readonly record struct EntryPointDefinition
{
    public EntryPointDefinition(string entryId, Vector3 position, Quaternion orientation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryId);
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        if (!float.IsFinite(orientation.X) || !float.IsFinite(orientation.Y) ||
            !float.IsFinite(orientation.Z) || !float.IsFinite(orientation.W) ||
            orientation.LengthSquared() < 1e-8f)
            throw new ArgumentOutOfRangeException(nameof(orientation), "Orientation must be a finite non-zero quaternion.");

        EntryId = entryId;
        Position = position;
        Orientation = Quaternion.Normalize(orientation);
    }

    public string EntryId { get; }
    public Vector3 Position { get; }
    public Quaternion Orientation { get; }
}

/// <summary>Directed transition edge between stages in a <see cref="StageCatalog"/>.</summary>
public readonly record struct StageTransitionDefinition
{
    public StageTransitionDefinition(string fromStageId, string toStageId, string targetEntryId, string? requiredFlag = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fromStageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(toStageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetEntryId);

        FromStageId = fromStageId;
        ToStageId = toStageId;
        TargetEntryId = targetEntryId;
        RequiredFlag = string.IsNullOrWhiteSpace(requiredFlag) ? null : requiredFlag;
    }

    public string FromStageId { get; }
    public string ToStageId { get; }
    public string TargetEntryId { get; }
    public string? RequiredFlag { get; }
}

/// <summary>Immutable definition of one stage and its stable entry points.</summary>
public sealed class StageDefinition
{
    private readonly EntryPointDefinition[] _entries;
    private readonly Dictionary<string, int> _entryById;

    public StageDefinition(string stageId, ReadOnlySpan<EntryPointDefinition> entryPoints, bool isTerminal = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stageId);
        if (entryPoints.IsEmpty)
            throw new ArgumentException($"Stage '{stageId}' must define at least one entry point.", nameof(entryPoints));

        StageId = stageId;
        IsTerminal = isTerminal;
        _entries = entryPoints.ToArray();
        _entryById = new Dictionary<string, int>(_entries.Length, StringComparer.Ordinal);
        for (int i = 0; i < _entries.Length; i++)
        {
            if (!_entryById.TryAdd(_entries[i].EntryId, i))
                throw new ArgumentException($"Duplicate entry point ID '{_entries[i].EntryId}' in stage '{stageId}'.", nameof(entryPoints));
        }
    }

    public string StageId { get; }
    public bool IsTerminal { get; }
    public ReadOnlySpan<EntryPointDefinition> EntryPoints => _entries;

    public bool TryGetEntry(string entryId, out EntryPointDefinition entry)
    {
        if (!string.IsNullOrEmpty(entryId) && _entryById.TryGetValue(entryId, out int index))
        {
            entry = _entries[index];
            return true;
        }
        entry = default;
        return false;
    }
}

/// <summary>
/// Validated, order-independent progression graph of stages, entry points, and directed transitions.
/// Supports linear paths, branching, hub returns (intentional cycles), and terminal destinations.
/// </summary>
public sealed class StageCatalog
{
    private readonly StageDefinition[] _stages;
    private readonly Dictionary<string, StageDefinition> _stageById;
    private readonly StageTransitionDefinition[] _transitions;

    public StageCatalog(ReadOnlySpan<StageDefinition> stages, ReadOnlySpan<StageTransitionDefinition> transitions)
    {
        if (stages.IsEmpty)
            throw new ArgumentException("Stage catalog requires at least one stage.", nameof(stages));

        _stages = stages.ToArray();
        _stageById = new Dictionary<string, StageDefinition>(_stages.Length, StringComparer.Ordinal);
        for (int i = 0; i < _stages.Length; i++)
        {
            var stage = _stages[i] ?? throw new ArgumentNullException(nameof(stages), $"Stage at index {i} is null.");
            if (!_stageById.TryAdd(stage.StageId, stage))
                throw new ArgumentException($"Duplicate stage ID '{stage.StageId}' in catalog.", nameof(stages));
        }

        _transitions = transitions.ToArray();
        var seenEdges = new HashSet<(string From, string To, string Entry)>();
        for (int i = 0; i < _transitions.Length; i++)
        {
            var t = _transitions[i];
            if (!_stageById.TryGetValue(t.FromStageId, out var fromStage))
                throw new ArgumentException($"Transition references nonexistent source stage '{t.FromStageId}'.", nameof(transitions));
            if (fromStage.IsTerminal)
                throw new ArgumentException($"Terminal stage '{t.FromStageId}' cannot have outgoing transitions.", nameof(transitions));
            if (!_stageById.TryGetValue(t.ToStageId, out var toStage))
                throw new ArgumentException($"Transition references nonexistent target stage '{t.ToStageId}'.", nameof(transitions));
            if (!toStage.TryGetEntry(t.TargetEntryId, out _))
                throw new ArgumentException($"Transition to stage '{t.ToStageId}' references nonexistent entry '{t.TargetEntryId}'.", nameof(transitions));
            if (!seenEdges.Add((t.FromStageId, t.ToStageId, t.TargetEntryId)))
                throw new ArgumentException($"Duplicate transition '{t.FromStageId}' -> '{t.ToStageId}#{t.TargetEntryId}'.", nameof(transitions));
        }
    }

    public int StageCount => _stages.Length;
    public int TransitionCount => _transitions.Length;

    public bool TryGetStage(string stageId, out StageDefinition? stage)
    {
        if (!string.IsNullOrEmpty(stageId) && _stageById.TryGetValue(stageId, out var found))
        {
            stage = found;
            return true;
        }
        stage = null;
        return false;
    }

    public bool TryGetEntry(string stageId, string entryId, out EntryPointDefinition entry)
    {
        if (TryGetStage(stageId, out var stage) && stage is not null)
            return stage.TryGetEntry(entryId, out entry);
        entry = default;
        return false;
    }

    public bool CanTransition(string fromStageId, string toStageId, string targetEntryId, Func<string, bool>? hasFlag = null)
    {
        for (int i = 0; i < _transitions.Length; i++)
        {
            var t = _transitions[i];
            if (string.Equals(t.FromStageId, fromStageId, StringComparison.Ordinal) &&
                string.Equals(t.ToStageId, toStageId, StringComparison.Ordinal) &&
                string.Equals(t.TargetEntryId, targetEntryId, StringComparison.Ordinal))
            {
                if (t.RequiredFlag is null)
                    return true;
                return hasFlag is not null && hasFlag(t.RequiredFlag);
            }
        }
        return false;
    }
}
