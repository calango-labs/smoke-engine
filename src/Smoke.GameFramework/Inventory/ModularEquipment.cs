using Smoke.Core;
using Smoke.Persistence;
using Smoke.Simulation;
using System.Numerics;

namespace Smoke.Inventory;

/// <summary>Policy when attempting to remove a part that provides a sub-slot currently occupied by dependent parts.</summary>
public enum DependentRemovalPolicy : byte
{
    /// <summary>Reject removal while any dependent sub-slot is occupied.</summary>
    RejectIfDependentsPresent = 0,

    /// <summary>Atomically remove dependent parts and return them to the stash (fails if stash lacks capacity).</summary>
    CascadeToStash = 1
}

/// <summary>Immutable attribute modifier contributed by an equipment part or upgrade.</summary>
public readonly record struct EquipmentAttributeModifier(
    int AttributeId,
    AttributeModifierOperation Operation,
    double Value);

/// <summary>Immutable definition of a typed equipment slot and its 3D socket placement.</summary>
public readonly record struct EquipmentSlotDefinition(
    string SlotId,
    int Category,
    string? SocketName,
    Matrix4x4 LocalSocketTransform,
    string? ParentSlotId = null,
    string? ProvidedByPartId = null);

/// <summary>Immutable definition of a modular equipment part.</summary>
public sealed class EquipmentPartDefinition
{
    public EquipmentPartDefinition(
        string partId,
        int category,
        ReadOnlySpan<EquipmentAttributeModifier> modifiers,
        ReadOnlySpan<string> mutuallyExclusivePartIds = default,
        ReadOnlySpan<string> requiredPartIds = default,
        ReadOnlySpan<string> providedSlotIds = default,
        Matrix4x4? localTransform = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partId);
        foreach (var m in modifiers)
        {
            if (!double.IsFinite(m.Value))
                throw new ArgumentOutOfRangeException(nameof(modifiers), "Modifier value must be finite.");
        }

        PartId = partId;
        Category = category;
        Modifiers = modifiers.ToArray();
        MutuallyExclusivePartIds = mutuallyExclusivePartIds.ToArray();
        RequiredPartIds = requiredPartIds.ToArray();
        ProvidedSlotIds = providedSlotIds.ToArray();
        LocalTransform = localTransform ?? Matrix4x4.Identity;
    }

    public string PartId { get; }
    public int Category { get; }
    public EquipmentAttributeModifier[] Modifiers { get; }
    public string[] MutuallyExclusivePartIds { get; }
    public string[] RequiredPartIds { get; }
    public string[] ProvidedSlotIds { get; }
    public Matrix4x4 LocalTransform { get; }
}

/// <summary>
/// Immutable, validated catalog of equipment slots and compatible parts.
/// Validates unique IDs, missing references, slot-provider cycles, and maximum attachment depth upfront.
/// </summary>
public sealed class EquipmentCatalog
{
    public const int DefaultMaxAttachmentDepth = 8;

    private readonly EquipmentSlotDefinition[] _slots;
    private readonly EquipmentPartDefinition[] _parts;
    private readonly Dictionary<string, int> _slotIndexById;
    private readonly Dictionary<string, int> _partIndexById;

    public EquipmentCatalog(
        ReadOnlySpan<EquipmentSlotDefinition> slots,
        ReadOnlySpan<EquipmentPartDefinition> parts,
        int maxAttachmentDepth = DefaultMaxAttachmentDepth)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttachmentDepth);
        if (slots.IsEmpty)
            throw new ArgumentException("Equipment catalog requires at least one slot.", nameof(slots));

        MaxAttachmentDepth = maxAttachmentDepth;
        _slots = slots.ToArray();
        _parts = parts.ToArray();
        _slotIndexById = new Dictionary<string, int>(_slots.Length, StringComparer.Ordinal);
        _partIndexById = new Dictionary<string, int>(_parts.Length, StringComparer.Ordinal);

        for (int i = 0; i < _slots.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(_slots[i].SlotId))
                throw new ArgumentException("SlotId cannot be null or whitespace.", nameof(slots));
            if (!_slotIndexById.TryAdd(_slots[i].SlotId, i))
                throw new ArgumentException($"Duplicate slot ID '{_slots[i].SlotId}'.", nameof(slots));
        }

        for (int i = 0; i < _parts.Length; i++)
        {
            var part = _parts[i] ?? throw new ArgumentNullException(nameof(parts));
            if (!_partIndexById.TryAdd(part.PartId, i))
                throw new ArgumentException($"Duplicate part ID '{part.PartId}'.", nameof(parts));
        }

        // Validate slot parent references, provider references, cycles, and depth.
        for (int i = 0; i < _slots.Length; i++)
        {
            var s = _slots[i];
            if (s.ParentSlotId is not null && !_slotIndexById.ContainsKey(s.ParentSlotId))
                throw new ArgumentException($"Slot '{s.SlotId}' references nonexistent parent slot '{s.ParentSlotId}'.", nameof(slots));
            if (s.ProvidedByPartId is not null && !_partIndexById.ContainsKey(s.ProvidedByPartId))
                throw new ArgumentException($"Slot '{s.SlotId}' references nonexistent provider part '{s.ProvidedByPartId}'.", nameof(slots));

            int depth = 0;
            var cursor = s.ParentSlotId;
            var visited = new HashSet<string>(StringComparer.Ordinal) { s.SlotId };
            while (cursor is not null)
            {
                if (!visited.Add(cursor))
                    throw new ArgumentException($"Cycle detected in slot hierarchy involving '{cursor}'.", nameof(slots));
                depth++;
                if (depth > maxAttachmentDepth)
                    throw new ArgumentException($"Slot '{s.SlotId}' exceeds MaxAttachmentDepth ({maxAttachmentDepth}).", nameof(slots));
                cursor = _slots[_slotIndexById[cursor]].ParentSlotId;
            }
        }

        // Validate part references (exclusions, requirements, provided slots).
        for (int i = 0; i < _parts.Length; i++)
        {
            var p = _parts[i];
            foreach (var ex in p.MutuallyExclusivePartIds)
                if (!_partIndexById.ContainsKey(ex))
                    throw new ArgumentException($"Part '{p.PartId}' references nonexistent mutually exclusive part '{ex}'.", nameof(parts));
            foreach (var req in p.RequiredPartIds)
            {
                if (string.Equals(req, p.PartId, StringComparison.Ordinal))
                    throw new ArgumentException($"Part '{p.PartId}' cannot require itself.", nameof(parts));
                if (!_partIndexById.ContainsKey(req))
                    throw new ArgumentException($"Part '{p.PartId}' references nonexistent required part '{req}'.", nameof(parts));
            }
            foreach (var provided in p.ProvidedSlotIds)
                if (!_slotIndexById.ContainsKey(provided))
                    throw new ArgumentException($"Part '{p.PartId}' provides nonexistent slot '{provided}'.", nameof(parts));
        }
    }

    public int MaxAttachmentDepth { get; }
    public ReadOnlySpan<EquipmentSlotDefinition> Slots => _slots;
    public ReadOnlySpan<EquipmentPartDefinition> Parts => _parts;

    public bool TryGetSlot(string slotId, out EquipmentSlotDefinition slot)
    {
        if (!string.IsNullOrEmpty(slotId) && _slotIndexById.TryGetValue(slotId, out int idx))
        {
            slot = _slots[idx];
            return true;
        }
        slot = default;
        return false;
    }

    public bool TryGetPart(string partId, out EquipmentPartDefinition? part)
    {
        if (!string.IsNullOrEmpty(partId) && _partIndexById.TryGetValue(partId, out int idx))
        {
            part = _parts[idx];
            return true;
        }
        part = null;
        return false;
    }
}

/// <summary>Bounded-capacity part stash for transactional equipment swaps.</summary>
public sealed class EquipmentStash
{
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private int _totalItems;

    public EquipmentStash(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        Capacity = capacity;
    }

    public int Capacity { get; }
    public int TotalItems => _totalItems;
    public int RemainingCapacity => Capacity - _totalItems;

    public int GetCount(string partId) => _counts.TryGetValue(partId, out int c) ? c : 0;

    public bool TryAdd(string partId, int quantity = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        if (_totalItems + quantity > Capacity)
            return false;
        _counts[partId] = GetCount(partId) + quantity;
        _totalItems += quantity;
        return true;
    }

    public bool TryRemove(string partId, int quantity = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        int current = GetCount(partId);
        if (current < quantity)
            return false;
        if (current == quantity)
            _counts.Remove(partId);
        else
            _counts[partId] = current - quantity;
        _totalItems -= quantity;
        return true;
    }
}

/// <summary>Non-mutating preview of a proposed equipment change.</summary>
public readonly record struct EquipmentPreview(
    bool IsValid,
    string? FailureReason,
    string SlotId,
    string? PartId,
    uint ExpectedRevision,
    IReadOnlyDictionary<int, double> ResultingAttributes);

/// <summary>Resolved 3D world transform for one installed equipment part.</summary>
public readonly record struct ResolvedAttachmentTransform(
    string SlotId,
    string PartId,
    string? SocketName,
    Matrix4x4 WorldMatrix);

/// <summary>
/// Per-instance modular equipment state over an immutable <see cref="EquipmentCatalog"/>.
/// Composes <see cref="AttributeModifierSet"/> for deterministic, drift-free attribute resolution
/// and supports non-mutating previews, transactional install/swap/remove, chained 3D attachment transforms,
/// permanent upgrade modifier integration, and checkpoint serialization by stable IDs.
/// </summary>
public sealed class ModularEquipmentAssembly : ISaveParticipant
{
    private const long PartModifierSourceBase = 1_000_000L;
    private const long PermanentUpgradeSourceBase = 2_000_000L;

    private readonly EquipmentCatalog _catalog;
    private readonly AttributeDefinition[] _baseAttributes;
    private readonly AttributeModifierSet _attributes = new();
    private readonly List<AttributeModifierHandle> _activeHandles = [];
    private readonly Dictionary<string, string> _installedBySlot = new(StringComparer.Ordinal);
    private readonly List<(long SourceId, EquipmentAttributeModifier Modifier)> _permanentModifiers = [];
    private uint _revision = 1;

    public ModularEquipmentAssembly(
        EquipmentCatalog catalog,
        ReadOnlySpan<AttributeDefinition> baseAttributes,
        string saveSectionId = "equipment.assembly")
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(saveSectionId);

        _catalog = catalog;
        _baseAttributes = baseAttributes.ToArray();
        SectionId = saveSectionId;

        for (int i = 0; i < _baseAttributes.Length; i++)
        {
            var def = _baseAttributes[i];
            _attributes.DefineAttribute(def.AttributeId, def.BaseValue, def.MinValue, def.MaxValue);
        }
    }

    public EquipmentCatalog Catalog => _catalog;
    public string SectionId { get; }
    public uint SchemaVersion => 1;
    public uint Revision => _revision;
    public int InstalledCount => _installedBySlot.Count;

    public bool TryGetInstalledPart(string slotId, out string? partId) =>
        _installedBySlot.TryGetValue(slotId, out partId);

    public double EvaluateAttribute(int attributeId) =>
        _attributes.Evaluate(attributeId, default);

    public bool IsSlotAvailable(string slotId) => IsSlotAvailableIn(_installedBySlot, slotId);

    private bool IsSlotAvailableIn(Dictionary<string, string> installed, string slotId)
    {
        if (!_catalog.TryGetSlot(slotId, out var slot))
            return false;
        if (slot.ProvidedByPartId is null)
            return true;

        // Slot is available only if its provider part is installed in the parent slot (or any slot if ParentSlotId is null).
        if (slot.ParentSlotId is not null)
        {
            return installed.TryGetValue(slot.ParentSlotId, out var installedInParent) &&
                   string.Equals(installedInParent, slot.ProvidedByPartId, StringComparison.Ordinal) &&
                   IsSlotAvailableIn(installed, slot.ParentSlotId);
        }
        return ContainsPart(installed, slot.ProvidedByPartId);
    }

    public bool IsPartInstalled(string partId)
    {
        foreach (var kv in _installedBySlot)
        {
            if (string.Equals(kv.Value, partId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>Computes a non-mutating preview of installing <paramref name="partId"/> into <paramref name="slotId"/>.</summary>
    public EquipmentPreview PreviewInstall(string slotId, string partId)
    {
        if (!_catalog.TryGetSlot(slotId, out var slot))
            return InvalidPreview(slotId, partId, $"Unknown slot '{slotId}'.");
        if (!IsSlotAvailable(slotId))
            return InvalidPreview(slotId, partId, $"Slot '{slotId}' is not currently unlocked by its provider part.");
        if (!_catalog.TryGetPart(partId, out var part) || part is null)
            return InvalidPreview(slotId, partId, $"Unknown part '{partId}'.");
        if (part.Category != slot.Category)
            return InvalidPreview(slotId, partId, $"Part '{partId}' category {part.Category} does not match slot '{slotId}' category {slot.Category}.");

        // Build hypothetical installed map.
        var staged = new Dictionary<string, string>(_installedBySlot, StringComparer.Ordinal)
        {
            [slotId] = partId
        };

        if (!ValidatePartConstraints(staged, slotId, part, out string? failureReason))
            return InvalidPreview(slotId, partId, failureReason!);

        var attrs = EvaluateStagedAttributes(staged, extraPermanent: default);
        return new EquipmentPreview(true, null, slotId, partId, _revision, attrs);
    }

    private bool ValidatePartConstraints(
        Dictionary<string, string> staged,
        string slotId,
        EquipmentPartDefinition part,
        out string? failureReason)
    {
        // Check mutual exclusions (both directions).
        foreach (var ex in part.MutuallyExclusivePartIds)
        {
            if (ContainsPart(staged, ex))
            {
                failureReason = $"Part '{part.PartId}' is mutually exclusive with installed part '{ex}'.";
                return false;
            }
        }
        foreach (var kv in staged)
        {
            if (string.Equals(kv.Key, slotId, StringComparison.Ordinal))
                continue;
            if (_catalog.TryGetPart(kv.Value, out var existingPart) && existingPart is not null)
            {
                foreach (var ex in existingPart.MutuallyExclusivePartIds)
                {
                    if (string.Equals(ex, part.PartId, StringComparison.Ordinal))
                    {
                        failureReason = $"Installed part '{existingPart.PartId}' is mutually exclusive with '{part.PartId}'.";
                        return false;
                    }
                }
            }
        }

        // Check dependencies.
        foreach (var req in part.RequiredPartIds)
        {
            if (!ContainsPart(staged, req))
            {
                failureReason = $"Part '{part.PartId}' requires part '{req}' to be installed.";
                return false;
            }
        }

        failureReason = null;
        return true;
    }

    private bool ValidateAssembly(Dictionary<string, string> candidate, out string? failureReason)
    {
        foreach (var kv in candidate)
        {
            if (!_catalog.TryGetSlot(kv.Key, out var slot))
            {
                failureReason = $"Unknown slot '{kv.Key}'.";
                return false;
            }
            if (!_catalog.TryGetPart(kv.Value, out var part) || part is null)
            {
                failureReason = $"Unknown part '{kv.Value}'.";
                return false;
            }
            if (part.Category != slot.Category)
            {
                failureReason = $"Part '{kv.Value}' category {part.Category} does not match slot '{kv.Key}' category {slot.Category}.";
                return false;
            }
            if (!IsSlotAvailableIn(candidate, kv.Key))
            {
                failureReason = $"Slot '{kv.Key}' is not unlocked by its provider part.";
                return false;
            }
            if (!ValidatePartConstraints(candidate, kv.Key, part, out failureReason))
                return false;
        }

        failureReason = null;
        return true;
    }

    /// <summary>
    /// Atomically commits a validated <paramref name="preview"/>, verifying revision freshness and stash capacity.
    /// If the stash lacks the incoming part or cannot hold displaced parts, the entire operation fails with zero mutation.
    /// </summary>
    public bool TryCommitInstall(
        in EquipmentPreview preview,
        EquipmentStash? stash = null,
        DependentRemovalPolicy dependentPolicy = DependentRemovalPolicy.RejectIfDependentsPresent)
    {
        if (!preview.IsValid || preview.PartId is null || preview.ExpectedRevision != _revision)
            return false;

        // Revalidate against current state.
        var fresh = PreviewInstall(preview.SlotId, preview.PartId);
        if (!fresh.IsValid)
            return false;

        // Collect displaced part and any dependent sub-slot parts if replacing an existing provider part.
        var displaced = new List<(string SlotId, string PartId)>();
        if (_installedBySlot.TryGetValue(preview.SlotId, out var previousPartId))
        {
            displaced.Add((preview.SlotId, previousPartId));
            if (!string.Equals(previousPartId, preview.PartId, StringComparison.Ordinal))
            {
                CollectDependentSlots(preview.SlotId, displaced);
                if (displaced.Count > 1 && dependentPolicy == DependentRemovalPolicy.RejectIfDependentsPresent)
                    return false;
            }
        }

        if (stash is not null)
        {
            if (stash.GetCount(preview.PartId) < 1)
                return false;

            // Net change in stash item count: -1 (incoming removed) + displaced.Count (returned).
            int netDelta = displaced.Count - 1;
            if (netDelta > stash.RemainingCapacity)
                return false;

            // Apply stash mutation atomically.
            stash.TryRemove(preview.PartId, 1);
            for (int i = 0; i < displaced.Count; i++)
                stash.TryAdd(displaced[i].PartId, 1);
        }

        for (int i = 1; i < displaced.Count; i++)
            _installedBySlot.Remove(displaced[i].SlotId);
        _installedBySlot[preview.SlotId] = preview.PartId;

        RebuildAttributes();
        _revision++;
        return true;
    }

    /// <summary>Atomically removes the part installed in <paramref name="slotId"/>.</summary>
    public bool TryRemove(
        string slotId,
        EquipmentStash? stash = null,
        DependentRemovalPolicy dependentPolicy = DependentRemovalPolicy.RejectIfDependentsPresent)
    {
        if (!_installedBySlot.TryGetValue(slotId, out var existingPartId))
            return false;

        var removed = new List<(string SlotId, string PartId)> { (slotId, existingPartId) };
        CollectDependentSlots(slotId, removed);
        if (removed.Count > 1 && dependentPolicy == DependentRemovalPolicy.RejectIfDependentsPresent)
            return false;

        // Also check if any remaining installed part lists existingPartId in RequiredPartIds.
        foreach (var kv in _installedBySlot)
        {
            bool isBeingRemoved = false;
            for (int i = 0; i < removed.Count; i++)
            {
                if (string.Equals(removed[i].SlotId, kv.Key, StringComparison.Ordinal))
                {
                    isBeingRemoved = true;
                    break;
                }
            }
            if (isBeingRemoved) continue;
            if (_catalog.TryGetPart(kv.Value, out var other) && other is not null)
            {
                foreach (var req in other.RequiredPartIds)
                {
                    if (string.Equals(req, existingPartId, StringComparison.Ordinal))
                        return false;
                }
            }
        }

        if (stash is not null)
        {
            if (removed.Count > stash.RemainingCapacity)
                return false;
            for (int i = 0; i < removed.Count; i++)
                stash.TryAdd(removed[i].PartId, 1);
        }

        for (int i = 0; i < removed.Count; i++)
            _installedBySlot.Remove(removed[i].SlotId);

        RebuildAttributes();
        _revision++;
        return true;
    }

    /// <summary>Adds a permanent modifier (e.g., from an upgrade graph) that persists across removable part swaps.</summary>
    internal void AddPermanentModifier(long sourceId, in EquipmentAttributeModifier modifier)
    {
        _permanentModifiers.Add((PermanentUpgradeSourceBase + sourceId, modifier));
        RebuildAttributes();
        _revision++;
    }

    internal void ClearPermanentModifiers()
    {
        _permanentModifiers.Clear();
        RebuildAttributes();
        _revision++;
    }

    internal IReadOnlyDictionary<int, double> PreviewWithAdditionalPermanentModifiers(
        ReadOnlySpan<EquipmentAttributeModifier> extraPermanent) =>
        EvaluateStagedAttributes(_installedBySlot, extraPermanent);

    /// <summary>
    /// Resolves chained 3D world transforms for all installed parts relative to <paramref name="parentWorldMatrix"/>
    /// (including parent rotation and scale, and parts without sockets).
    /// </summary>
    public int ResolveWorldTransforms(in Matrix4x4 parentWorldMatrix, Span<ResolvedAttachmentTransform> output)
    {
        int written = 0;
        var slots = _catalog.Slots;
        for (int i = 0; i < slots.Length; i++)
        {
            var slot = slots[i];
            if (!_installedBySlot.TryGetValue(slot.SlotId, out var partId))
                continue;
            if (!_catalog.TryGetPart(partId, out var part) || part is null)
                continue;
            if (written >= output.Length)
                throw new ArgumentException("Output span is too small for installed equipment attachments.", nameof(output));

            var world = ResolveSlotWorldMatrix(slot.SlotId, in parentWorldMatrix);
            world = part.LocalTransform * world;
            output[written++] = new ResolvedAttachmentTransform(slot.SlotId, partId, slot.SocketName, world);
        }
        return written;
    }

    private Matrix4x4 ResolveSlotWorldMatrix(string slotId, in Matrix4x4 parentWorldMatrix)
    {
        _catalog.TryGetSlot(slotId, out var slot);
        if (slot.ParentSlotId is null)
            return slot.LocalSocketTransform * parentWorldMatrix;

        var parentSlotWorld = ResolveSlotWorldMatrix(slot.ParentSlotId, in parentWorldMatrix);
        if (_installedBySlot.TryGetValue(slot.ParentSlotId, out var parentPartId) &&
            _catalog.TryGetPart(parentPartId, out var parentPart) && parentPart is not null)
        {
            parentSlotWorld = parentPart.LocalTransform * parentSlotWorld;
        }
        return slot.LocalSocketTransform * parentSlotWorld;
    }

    private void CollectDependentSlots(string parentSlotId, List<(string SlotId, string PartId)> collected)
    {
        var slots = _catalog.Slots;
        for (int i = 0; i < slots.Length; i++)
        {
            if (string.Equals(slots[i].ParentSlotId, parentSlotId, StringComparison.Ordinal) &&
                _installedBySlot.TryGetValue(slots[i].SlotId, out var childPartId))
            {
                collected.Add((slots[i].SlotId, childPartId));
                CollectDependentSlots(slots[i].SlotId, collected);
            }
        }
    }

    private void RebuildAttributes()
    {
        for (int i = 0; i < _activeHandles.Count; i++)
            _attributes.RemoveModifier(_activeHandles[i]);
        _activeHandles.Clear();

        // Reapply permanent modifiers first.
        for (int i = 0; i < _permanentModifiers.Count; i++)
        {
            var (src, mod) = _permanentModifiers[i];
            if (_attributes.HasAttribute(mod.AttributeId))
                _activeHandles.Add(_attributes.AddModifier(mod.AttributeId, src, mod.Operation, mod.Value));
        }

        // Apply installed part modifiers in deterministic slot order.
        var slots = _catalog.Slots;
        for (int i = 0; i < slots.Length; i++)
        {
            if (!_installedBySlot.TryGetValue(slots[i].SlotId, out var partId))
                continue;
            if (!_catalog.TryGetPart(partId, out var part) || part is null)
                continue;

            long sourceId = PartModifierSourceBase + i;
            for (int m = 0; m < part.Modifiers.Length; m++)
            {
                var mod = part.Modifiers[m];
                if (_attributes.HasAttribute(mod.AttributeId))
                    _activeHandles.Add(_attributes.AddModifier(mod.AttributeId, sourceId, mod.Operation, mod.Value));
            }
        }
    }

    private Dictionary<int, double> EvaluateStagedAttributes(
        Dictionary<string, string> stagedInstalled,
        ReadOnlySpan<EquipmentAttributeModifier> extraPermanent)
    {
        var scratch = new AttributeModifierSet();
        for (int i = 0; i < _baseAttributes.Length; i++)
        {
            var def = _baseAttributes[i];
            scratch.DefineAttribute(def.AttributeId, def.BaseValue, def.MinValue, def.MaxValue);
        }

        for (int i = 0; i < _permanentModifiers.Count; i++)
        {
            var (src, mod) = _permanentModifiers[i];
            if (scratch.HasAttribute(mod.AttributeId))
                scratch.AddModifier(mod.AttributeId, src, mod.Operation, mod.Value);
        }

        for (int i = 0; i < extraPermanent.Length; i++)
        {
            var mod = extraPermanent[i];
            if (scratch.HasAttribute(mod.AttributeId))
                scratch.AddModifier(mod.AttributeId, PermanentUpgradeSourceBase + 900_000L + i, mod.Operation, mod.Value);
        }

        var slots = _catalog.Slots;
        for (int i = 0; i < slots.Length; i++)
        {
            if (!stagedInstalled.TryGetValue(slots[i].SlotId, out var partId))
                continue;
            if (!_catalog.TryGetPart(partId, out var part) || part is null)
                continue;

            long sourceId = PartModifierSourceBase + i;
            for (int m = 0; m < part.Modifiers.Length; m++)
            {
                var mod = part.Modifiers[m];
                if (scratch.HasAttribute(mod.AttributeId))
                    scratch.AddModifier(mod.AttributeId, sourceId, mod.Operation, mod.Value);
            }
        }

        var result = new Dictionary<int, double>(_baseAttributes.Length);
        for (int i = 0; i < _baseAttributes.Length; i++)
            result[_baseAttributes[i].AttributeId] = scratch.Evaluate(_baseAttributes[i].AttributeId, default);
        return result;
    }

    private static bool ContainsPart(Dictionary<string, string> map, string partId)
    {
        foreach (var kv in map)
        {
            if (string.Equals(kv.Value, partId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private EquipmentPreview InvalidPreview(string slotId, string partId, string reason) =>
        new(false, reason, slotId, partId, _revision, new Dictionary<int, double>());

    public void WriteState(BinaryWriter writer)
    {
        var keys = _installedBySlot.Keys.ToArray();
        Array.Sort(keys, StringComparer.Ordinal);
        writer.Write(keys.Length);
        for (int i = 0; i < keys.Length; i++)
        {
            writer.Write(keys[i]);
            writer.Write(_installedBySlot[keys[i]]);
        }
    }

    public void ReadState(BinaryReader reader, uint schemaVersion)
    {
        if (schemaVersion != 1)
            throw new NotSupportedException($"Unsupported equipment assembly schema version {schemaVersion}.");

        int count = reader.ReadInt32();
        if (count < 0 || count > 1024)
            throw new InvalidDataException("Invalid installed part count.");

        var loaded = new Dictionary<string, string>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string slotId = reader.ReadString();
            string partId = reader.ReadString();
            if (!_catalog.TryGetSlot(slotId, out _) || !_catalog.TryGetPart(partId, out _))
                throw new InvalidDataException($"Saved equipment references unknown slot '{slotId}' or part '{partId}'.");
            if (!loaded.TryAdd(slotId, partId))
                throw new InvalidDataException($"Saved equipment contains duplicate slot '{slotId}'.");
        }

        if (!ValidateAssembly(loaded, out string? failureReason))
            throw new InvalidDataException($"Saved equipment assembly is invalid: {failureReason}");

        _installedBySlot.Clear();
        foreach (var kv in loaded)
            _installedBySlot[kv.Key] = kv.Value;

        RebuildAttributes();
        _revision++;
    }
}
