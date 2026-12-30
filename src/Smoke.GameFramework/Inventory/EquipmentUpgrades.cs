using Smoke.Persistence;

namespace Smoke.Inventory;

/// <summary>Immutable definition of one permanent upgrade node in an <see cref="UpgradeGraph"/>.</summary>
public sealed class UpgradeNodeDefinition
{
    public UpgradeNodeDefinition(
        string nodeId,
        int maxLevel,
        ReadOnlySpan<int> levelCosts,
        ReadOnlySpan<EquipmentAttributeModifier> perLevelModifiers,
        ReadOnlySpan<string> prerequisiteNodeIds = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLevel);
        if (levelCosts.Length != maxLevel)
            throw new ArgumentException($"Level costs length ({levelCosts.Length}) must equal MaxLevel ({maxLevel}).", nameof(levelCosts));
        foreach (int c in levelCosts)
            ArgumentOutOfRangeException.ThrowIfNegative(c);
        foreach (var m in perLevelModifiers)
            if (!double.IsFinite(m.Value))
                throw new ArgumentOutOfRangeException(nameof(perLevelModifiers), "Upgrade modifier value must be finite.");

        NodeId = nodeId;
        MaxLevel = maxLevel;
        LevelCosts = levelCosts.ToArray();
        PerLevelModifiers = perLevelModifiers.ToArray();
        PrerequisiteNodeIds = prerequisiteNodeIds.ToArray();
    }

    public string NodeId { get; }
    public int MaxLevel { get; }
    public int[] LevelCosts { get; }
    public EquipmentAttributeModifier[] PerLevelModifiers { get; }
    public string[] PrerequisiteNodeIds { get; }
}

/// <summary>Validated directed acyclic graph of permanent equipment upgrades.</summary>
public sealed class UpgradeGraph
{
    private readonly UpgradeNodeDefinition[] _nodes;
    private readonly Dictionary<string, int> _indexById;

    public UpgradeGraph(ReadOnlySpan<UpgradeNodeDefinition> nodes)
    {
        if (nodes.IsEmpty)
            throw new ArgumentException("Upgrade graph requires at least one node.", nameof(nodes));

        _nodes = nodes.ToArray();
        _indexById = new Dictionary<string, int>(_nodes.Length, StringComparer.Ordinal);
        for (int i = 0; i < _nodes.Length; i++)
        {
            var n = _nodes[i] ?? throw new ArgumentNullException(nameof(nodes));
            if (!_indexById.TryAdd(n.NodeId, i))
                throw new ArgumentException($"Duplicate upgrade node ID '{n.NodeId}'.", nameof(nodes));
        }

        // Validate missing prerequisites and reject cycles (3-color DFS).
        var state = new byte[_nodes.Length]; // 0=unvisited, 1=visiting, 2=visited
        for (int i = 0; i < _nodes.Length; i++)
            DetectCycles(i, state);
    }

    public ReadOnlySpan<UpgradeNodeDefinition> Nodes => _nodes;

    public bool TryGetNode(string nodeId, out UpgradeNodeDefinition? node)
    {
        if (!string.IsNullOrEmpty(nodeId) && _indexById.TryGetValue(nodeId, out int idx))
        {
            node = _nodes[idx];
            return true;
        }
        node = null;
        return false;
    }

    private void DetectCycles(int index, byte[] state)
    {
        if (state[index] == 2) return;
        if (state[index] == 1)
            throw new ArgumentException($"Cycle detected in upgrade graph involving '{_nodes[index].NodeId}'.");

        state[index] = 1;
        var prereqs = _nodes[index].PrerequisiteNodeIds;
        for (int i = 0; i < prereqs.Length; i++)
        {
            if (!_indexById.TryGetValue(prereqs[i], out int prereqIndex))
                throw new ArgumentException($"Upgrade node '{_nodes[index].NodeId}' references missing prerequisite '{prereqs[i]}'.");
            DetectCycles(prereqIndex, state);
        }
        state[index] = 2;
    }
}

/// <summary>Non-mutating preview of applying one level of a permanent upgrade.</summary>
public readonly record struct UpgradePreview(
    bool IsValid,
    string? FailureReason,
    string NodeId,
    int TargetLevel,
    int Cost,
    uint ExpectedRevision,
    IReadOnlyDictionary<int, double> ResultingAttributes);

/// <summary>
/// Tracks permanent upgrade levels over an <see cref="UpgradeGraph"/>, coordinates preview + commit
/// with balance revalidation and <see cref="ModularEquipmentAssembly"/> integration, and serializes by stable IDs.
/// </summary>
public sealed class EquipmentUpgradeTracker : ISaveParticipant
{
    private readonly UpgradeGraph _graph;
    private readonly Dictionary<string, int> _levels = new(StringComparer.Ordinal);
    private uint _revision = 1;

    public EquipmentUpgradeTracker(UpgradeGraph graph, string saveSectionId = "equipment.upgrades")
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrWhiteSpace(saveSectionId);
        _graph = graph;
        SectionId = saveSectionId;
    }

    public UpgradeGraph Graph => _graph;
    public string SectionId { get; }
    public uint SchemaVersion => 1;
    public uint Revision => _revision;

    public int GetLevel(string nodeId) => _levels.TryGetValue(nodeId, out int lvl) ? lvl : 0;

    public UpgradePreview PreviewUpgrade(string nodeId, int currentBalance, ModularEquipmentAssembly? assembly = null)
    {
        if (!_graph.TryGetNode(nodeId, out var node) || node is null)
            return new UpgradePreview(false, $"Unknown upgrade node '{nodeId}'.", nodeId, 0, 0, _revision, new Dictionary<int, double>());

        int currentLevel = GetLevel(nodeId);
        if (currentLevel >= node.MaxLevel)
            return new UpgradePreview(false, $"Upgrade '{nodeId}' is already at max level {node.MaxLevel}.", nodeId, currentLevel, 0, _revision, new Dictionary<int, double>());

        foreach (var prereq in node.PrerequisiteNodeIds)
        {
            if (GetLevel(prereq) < 1)
                return new UpgradePreview(false, $"Upgrade '{nodeId}' requires prerequisite '{prereq}'.", nodeId, currentLevel + 1, node.LevelCosts[currentLevel], _revision, new Dictionary<int, double>());
        }

        int cost = node.LevelCosts[currentLevel];
        if (currentBalance < cost)
            return new UpgradePreview(false, $"Insufficient balance ({currentBalance} < {cost}).", nodeId, currentLevel + 1, cost, _revision, new Dictionary<int, double>());

        IReadOnlyDictionary<int, double> attrs = assembly is not null
            ? assembly.PreviewWithAdditionalPermanentModifiers(node.PerLevelModifiers)
            : new Dictionary<int, double>();

        return new UpgradePreview(true, null, nodeId, currentLevel + 1, cost, _revision, attrs);
    }

    /// <summary>
    /// Revalidates preview revision, balance, and prerequisites before mutating state.
    /// Rejects stale previews and repeated commits; leaves balance and assembly untouched on failure.
    /// </summary>
    public bool TryCommitUpgrade(
        in UpgradePreview preview,
        ref int balance,
        ModularEquipmentAssembly? assembly = null)
    {
        if (!preview.IsValid || preview.ExpectedRevision != _revision)
            return false;

        var fresh = PreviewUpgrade(preview.NodeId, balance, assembly);
        if (!fresh.IsValid || fresh.TargetLevel != preview.TargetLevel || fresh.Cost != preview.Cost)
            return false;

        if (!_graph.TryGetNode(preview.NodeId, out var node) || node is null)
            return false;

        balance -= fresh.Cost;
        _levels[preview.NodeId] = fresh.TargetLevel;
        _revision++;

        if (assembly is not null)
            ApplyToAssembly(assembly);

        return true;
    }

    /// <summary>Synchronizes all permanent upgrade modifiers onto <paramref name="assembly"/>.</summary>
    public void ApplyToAssembly(ModularEquipmentAssembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        assembly.ClearPermanentModifiers();
        long sourceCounter = 1;
        var nodes = _graph.Nodes;
        for (int i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            int lvl = GetLevel(node.NodeId);
            for (int l = 0; l < lvl; l++)
            {
                for (int m = 0; m < node.PerLevelModifiers.Length; m++)
                    assembly.AddPermanentModifier(sourceCounter++, in node.PerLevelModifiers[m]);
            }
        }
    }

    public void WriteState(BinaryWriter writer)
    {
        var keys = _levels.Keys.ToArray();
        Array.Sort(keys, StringComparer.Ordinal);
        writer.Write(keys.Length);
        for (int i = 0; i < keys.Length; i++)
        {
            writer.Write(keys[i]);
            writer.Write(_levels[keys[i]]);
        }
    }

    public void ReadState(BinaryReader reader, uint schemaVersion)
    {
        if (schemaVersion != 1)
            throw new NotSupportedException($"Unsupported upgrade tracker schema version {schemaVersion}.");
        int count = reader.ReadInt32();
        if (count < 0 || count > 1024)
            throw new InvalidDataException("Invalid upgrade count.");

        var loaded = new Dictionary<string, int>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string nodeId = reader.ReadString();
            int level = reader.ReadInt32();
            if (!_graph.TryGetNode(nodeId, out var node) || node is null || level < 0 || level > node.MaxLevel)
                throw new InvalidDataException($"Invalid saved upgrade '{nodeId}' level {level}.");
            if (level > 0)
                loaded[nodeId] = level;
        }

        _levels.Clear();
        foreach (var kv in loaded)
            _levels[kv.Key] = kv.Value;
        _revision++;
    }
}
