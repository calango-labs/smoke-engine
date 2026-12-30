using Smoke.Core;
using Smoke.Extensions;

namespace Smoke.Simulation;

/// <summary>Operation kind applied to an attribute's base value.</summary>
public enum AttributeModifierOperation : byte
{
    /// <summary>Added directly to the base value before scaling.</summary>
    Additive = 0,

    /// <summary>Summed with other additive percentages and applied as <c>(1 + sum)</c>.</summary>
    AdditivePercent = 1,

    /// <summary>Multiplied into the running value after additive and additive-percent stages.</summary>
    Multiplicative = 2
}

/// <summary>Policy applied when adding a modifier that matches an existing active modifier from the same source.</summary>
public enum AttributeStackingPolicy : byte
{
    /// <summary>Keep all modifiers independently, even from the same source.</summary>
    Stack = 0,

    /// <summary>Replace existing modifiers matching <c>(AttributeId, SourceId, Operation)</c>.</summary>
    Replace = 1,

    /// <summary>Keep the modifier with the largest effective magnitude for <c>(AttributeId, SourceId, Operation)</c>.</summary>
    KeepStrongest = 2,

    /// <summary>Keep the existing value and extend expiration to the later deadline (or permanent if either has no deadline).</summary>
    RefreshExpiration = 3
}

/// <summary>Opaque handle identifying a single modifier instance within an <see cref="AttributeModifierSet"/>.</summary>
public readonly record struct AttributeModifierHandle(ulong Value)
{
    public bool IsValid => Value != 0;
}

/// <summary>Definition of a single attribute's base value and clamping limits.</summary>
public readonly record struct AttributeDefinition(
    int AttributeId,
    double BaseValue,
    double MinValue = double.NegativeInfinity,
    double MaxValue = double.PositiveInfinity);

/// <summary>Serializable state of a single active modifier.</summary>
public readonly record struct AttributeModifierRecord(
    ulong HandleValue,
    int AttributeId,
    long SourceId,
    AttributeModifierOperation Operation,
    double Value,
    bool HasExpiration,
    SimulationTime ExpiresAt);

/// <summary>Serializable snapshot of an <see cref="AttributeModifierSet"/>.</summary>
public sealed record AttributeModifierSetSnapshot(
    ulong NextHandle,
    AttributeDefinition[] Definitions,
    AttributeModifierRecord[] Modifiers);

/// <summary>
/// Opt-in, domain-agnostic attribute and modifier evaluator composed with <see cref="SimulationTime"/> (microseconds).
/// </summary>
/// <remarks>
/// <para>
/// Evaluation order for an attribute is deterministic and independent of insertion order:
/// <c>clamp((BaseValue + sum(Additive)) * (1 + sum(AdditivePercent)) * product(Multiplicative), MinValue, MaxValue)</c>.
/// Within each stage, terms are accumulated in canonical sorted order so permuting modifier insertion order
/// yields bit-identical results.
/// </para>
/// <para>
/// Expiration uses half-open semantics in <see cref="SimulationTime"/> microseconds: a modifier with
/// <c>ExpiresAt</c> is active while <c>currentTime &lt; ExpiresAt</c> and expires when <c>currentTime &gt;= ExpiresAt</c>.
/// </para>
/// </remarks>
public sealed class AttributeModifierSet
{
    private struct AttributeEntry
    {
        public double BaseValue;
        public double MinValue;
        public double MaxValue;
        public double CachedValue;
        public bool Dirty;
    }

    private struct ModifierEntry
    {
        public ulong HandleValue;
        public int AttributeId;
        public long SourceId;
        public AttributeModifierOperation Operation;
        public double Value;
        public bool HasExpiration;
        public SimulationTime ExpiresAt;
    }

    private readonly Dictionary<int, AttributeEntry> _attributes = new();
    private readonly List<ModifierEntry> _modifiers = new();
    private readonly List<ModifierEntry> _evalScratch = new();
    private ulong _nextHandle = 1;

    /// <summary>Number of defined attributes.</summary>
    public int AttributeCount => _attributes.Count;

    /// <summary>Number of currently stored modifiers (before any un-pruned expirations).</summary>
    public int ModifierCount => _modifiers.Count;

    /// <summary>Defines or updates an attribute's base value and inclusive clamping bounds.</summary>
    public void DefineAttribute(
        int attributeId,
        double baseValue,
        double minValue = double.NegativeInfinity,
        double maxValue = double.PositiveInfinity)
    {
        ValidateFinite(baseValue, nameof(baseValue));
        ValidateBounds(minValue, maxValue);

        _attributes[attributeId] = new AttributeEntry
        {
            BaseValue = baseValue,
            MinValue = minValue,
            MaxValue = maxValue,
            CachedValue = 0d,
            Dirty = true
        };
    }

    /// <summary>Updates the base value of an existing attribute.</summary>
    public void SetBaseValue(int attributeId, double baseValue)
    {
        ValidateFinite(baseValue, nameof(baseValue));
        if (!_attributes.TryGetValue(attributeId, out var entry))
            throw new KeyNotFoundException($"Attribute {attributeId} is not defined.");

        entry.BaseValue = baseValue;
        entry.Dirty = true;
        _attributes[attributeId] = entry;
    }

    /// <summary>Returns the base value of a defined attribute.</summary>
    public double GetBaseValue(int attributeId)
    {
        if (!_attributes.TryGetValue(attributeId, out var entry))
            throw new KeyNotFoundException($"Attribute {attributeId} is not defined.");

        return entry.BaseValue;
    }

    /// <summary>Returns whether an attribute has been defined.</summary>
    public bool HasAttribute(int attributeId) => _attributes.ContainsKey(attributeId);

    /// <summary>
    /// Adds a modifier to <paramref name="attributeId"/> with an optional absolute expiration time in
    /// <see cref="SimulationTime"/> microseconds.
    /// </summary>
    public AttributeModifierHandle AddModifier(
        int attributeId,
        long sourceId,
        AttributeModifierOperation operation,
        double value,
        SimulationTime? expiresAt = null,
        AttributeStackingPolicy stackingPolicy = AttributeStackingPolicy.Stack)
    {
        if (!_attributes.ContainsKey(attributeId))
            throw new KeyNotFoundException($"Attribute {attributeId} is not defined.");

        ValidateOperation(operation);
        ValidateStackingPolicy(stackingPolicy);
        ValidateFinite(value, nameof(value));

        var hasExpiration = expiresAt.HasValue;
        var deadline = expiresAt.GetValueOrDefault();

        var replaceExisting = false;
        if (stackingPolicy != AttributeStackingPolicy.Stack)
        {
            var existingIndex = FindMatchingIndex(attributeId, sourceId, operation);
            if (existingIndex >= 0)
            {
                var existing = _modifiers[existingIndex];
                switch (stackingPolicy)
                {
                    case AttributeStackingPolicy.Replace:
                        replaceExisting = true;
                        break;

                    case AttributeStackingPolicy.KeepStrongest:
                        if (GetEffectMagnitude(operation, value) <= GetEffectMagnitude(operation, existing.Value))
                        {
                            // Keep existing value, but refresh expiration if new deadline is later or permanent.
                            if (!hasExpiration || (existing.HasExpiration && deadline > existing.ExpiresAt))
                            {
                                existing.HasExpiration = hasExpiration && existing.HasExpiration;
                                if (existing.HasExpiration)
                                    existing.ExpiresAt = deadline;
                                _modifiers[existingIndex] = existing;
                            }
                            return new AttributeModifierHandle(existing.HandleValue);
                        }

                        replaceExisting = true;
                        break;

                    case AttributeStackingPolicy.RefreshExpiration:
                        if (!hasExpiration)
                        {
                            existing.HasExpiration = false;
                            existing.ExpiresAt = SimulationTime.Zero;
                        }
                        else if (existing.HasExpiration && deadline > existing.ExpiresAt)
                        {
                            existing.ExpiresAt = deadline;
                        }

                        _modifiers[existingIndex] = existing;
                        return new AttributeModifierHandle(existing.HandleValue);
                }
            }
        }

        var handle = checked(_nextHandle++);
        if (replaceExisting)
            RemoveAllMatching(attributeId, sourceId, operation);
        _modifiers.Add(new ModifierEntry
        {
            HandleValue = handle,
            AttributeId = attributeId,
            SourceId = sourceId,
            Operation = operation,
            Value = value,
            HasExpiration = hasExpiration,
            ExpiresAt = deadline
        });

        MarkDirty(attributeId);
        return new AttributeModifierHandle(handle);
    }

    /// <summary>
    /// Adds a timed modifier that expires at <c>currentTime + duration</c>.
    /// A zero duration expires immediately (not added, returns <c>default</c>).
    /// </summary>
    public AttributeModifierHandle AddTimedModifier(
        int attributeId,
        long sourceId,
        AttributeModifierOperation operation,
        double value,
        SimulationTime currentTime,
        SimulationTime duration,
        AttributeStackingPolicy stackingPolicy = AttributeStackingPolicy.Stack)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(duration.Microseconds, nameof(duration));
        if (duration.Microseconds == 0)
        {
            if (!_attributes.ContainsKey(attributeId))
                throw new KeyNotFoundException($"Attribute {attributeId} is not defined.");
            ValidateOperation(operation);
            ValidateStackingPolicy(stackingPolicy);
            ValidateFinite(value, nameof(value));
            return default;
        }

        return AddModifier(attributeId, sourceId, operation, value, currentTime + duration, stackingPolicy);
    }

    /// <summary>Removes a single modifier by handle. Safe and idempotent if already removed or expired.</summary>
    public bool RemoveModifier(AttributeModifierHandle handle)
    {
        if (!handle.IsValid)
            return false;

        for (var i = 0; i < _modifiers.Count; i++)
        {
            if (_modifiers[i].HandleValue == handle.Value)
            {
                var attributeId = _modifiers[i].AttributeId;
                RemoveAtSwapBack(i);
                MarkDirty(attributeId);
                return true;
            }
        }

        return false;
    }

    /// <summary>Removes all modifiers originating from <paramref name="sourceId"/>. Returns the count removed.</summary>
    public int RemoveBySource(long sourceId)
    {
        var removed = 0;
        for (var i = _modifiers.Count - 1; i >= 0; i--)
        {
            if (_modifiers[i].SourceId == sourceId)
            {
                var attributeId = _modifiers[i].AttributeId;
                RemoveAtSwapBack(i);
                MarkDirty(attributeId);
                removed++;
            }
        }

        return removed;
    }

    /// <summary>
    /// Removes all modifiers whose expiration deadline satisfies <c>ExpiresAt &lt;= currentTime</c>.
    /// Returns the number of expired modifiers removed.
    /// </summary>
    public int PruneExpired(SimulationTime currentTime)
    {
        var removed = 0;
        for (var i = _modifiers.Count - 1; i >= 0; i--)
        {
            var entry = _modifiers[i];
            if (entry.HasExpiration && entry.ExpiresAt <= currentTime)
            {
                RemoveAtSwapBack(i);
                MarkDirty(entry.AttributeId);
                removed++;
            }
        }

        return removed;
    }

    /// <summary>
    /// Evaluates the current effective value of <paramref name="attributeId"/> at <paramref name="currentTime"/>.
    /// Expired modifiers are excluded without mutating the set; call <see cref="PruneExpired"/> to reclaim them.
    /// </summary>
    public double Evaluate(int attributeId, SimulationTime currentTime)
    {
        if (!_attributes.TryGetValue(attributeId, out var entry))
            throw new KeyNotFoundException($"Attribute {attributeId} is not defined.");

        return ComputeValue(attributeId, in entry, checkExpiration: true, currentTime);
    }

    /// <summary>
    /// Evaluates the current effective value of <paramref name="attributeId"/> using all currently stored modifiers
    /// (assuming the caller already called <see cref="PruneExpired"/> for the current step). Uses per-attribute caching.
    /// </summary>
    public double EvaluateCached(int attributeId)
    {
        if (!_attributes.TryGetValue(attributeId, out var entry))
            throw new KeyNotFoundException($"Attribute {attributeId} is not defined.");

        if (!entry.Dirty)
            return entry.CachedValue;

        var computed = ComputeValue(attributeId, in entry, checkExpiration: false, SimulationTime.Zero);
        entry.CachedValue = computed;
        entry.Dirty = false;
        _attributes[attributeId] = entry;
        return computed;
    }

    /// <summary>Captures a deterministic snapshot of all definitions and active modifiers.</summary>
    public AttributeModifierSetSnapshot CaptureSnapshot()
    {
        var definitions = new AttributeDefinition[_attributes.Count];
        var defIndex = 0;
        foreach (var kvp in _attributes)
        {
            definitions[defIndex++] = new AttributeDefinition(
                kvp.Key,
                kvp.Value.BaseValue,
                kvp.Value.MinValue,
                kvp.Value.MaxValue);
        }
        Array.Sort(definitions, static (a, b) => a.AttributeId.CompareTo(b.AttributeId));

        var records = new AttributeModifierRecord[_modifiers.Count];
        for (var i = 0; i < _modifiers.Count; i++)
        {
            var m = _modifiers[i];
            records[i] = new AttributeModifierRecord(
                m.HandleValue,
                m.AttributeId,
                m.SourceId,
                m.Operation,
                m.Value,
                m.HasExpiration,
                m.ExpiresAt);
        }
        Array.Sort(records, static (a, b) => a.HandleValue.CompareTo(b.HandleValue));

        return new AttributeModifierSetSnapshot(_nextHandle, definitions, records);
    }

    /// <summary>Restores definitions and modifiers from a previously captured snapshot.</summary>
    public void Restore(AttributeModifierSetSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(snapshot.Definitions);
        ArgumentNullException.ThrowIfNull(snapshot.Modifiers);

        // Validate everything before mutating current state.
        var definedIds = new HashSet<int>(snapshot.Definitions.Length);
        for (var i = 0; i < snapshot.Definitions.Length; i++)
        {
            var def = snapshot.Definitions[i];
            ValidateFinite(def.BaseValue, nameof(snapshot));
            ValidateBounds(def.MinValue, def.MaxValue);
            if (!definedIds.Add(def.AttributeId))
                throw new ArgumentException($"Duplicate attribute ID {def.AttributeId} in snapshot.", nameof(snapshot));
        }

        var handles = new HashSet<ulong>(snapshot.Modifiers.Length);
        var maxHandle = 0UL;
        for (var i = 0; i < snapshot.Modifiers.Length; i++)
        {
            var mod = snapshot.Modifiers[i];
            if (mod.HandleValue == 0)
                throw new ArgumentOutOfRangeException(nameof(snapshot), "Snapshot contains an invalid zero modifier handle.");
            if (!handles.Add(mod.HandleValue))
                throw new ArgumentException($"Duplicate modifier handle {mod.HandleValue} in snapshot.", nameof(snapshot));
            if (mod.HandleValue == ulong.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(snapshot), "Modifier handle leaves no room for a cursor.");
            if (!definedIds.Contains(mod.AttributeId))
                throw new ArgumentException($"Modifier references undefined attribute {mod.AttributeId}.", nameof(snapshot));
            ValidateOperation(mod.Operation);
            ValidateFinite(mod.Value, nameof(snapshot));
            if (mod.HandleValue > maxHandle)
                maxHandle = mod.HandleValue;
        }

        _attributes.Clear();
        _modifiers.Clear();
        for (var i = 0; i < snapshot.Definitions.Length; i++)
        {
            var def = snapshot.Definitions[i];
            _attributes[def.AttributeId] = new AttributeEntry
            {
                BaseValue = def.BaseValue,
                MinValue = def.MinValue,
                MaxValue = def.MaxValue,
                CachedValue = 0d,
                Dirty = true
            };
        }

        for (var i = 0; i < snapshot.Modifiers.Length; i++)
        {
            var mod = snapshot.Modifiers[i];
            _modifiers.Add(new ModifierEntry
            {
                HandleValue = mod.HandleValue,
                AttributeId = mod.AttributeId,
                SourceId = mod.SourceId,
                Operation = mod.Operation,
                Value = mod.Value,
                HasExpiration = mod.HasExpiration,
                ExpiresAt = mod.ExpiresAt
            });
        }

        _nextHandle = Math.Max(snapshot.NextHandle, maxHandle + 1UL);
    }

    /// <summary>Clears all attributes and modifiers.</summary>
    public void Clear()
    {
        _attributes.Clear();
        _modifiers.Clear();
        _evalScratch.Clear();
        _nextHandle = 1;
    }

    private double ComputeValue(
        int attributeId,
        in AttributeEntry entry,
        bool checkExpiration,
        SimulationTime currentTime)
    {
        _evalScratch.Clear();
        for (var i = 0; i < _modifiers.Count; i++)
        {
            var m = _modifiers[i];
            if (m.AttributeId != attributeId)
                continue;
            if (checkExpiration && m.HasExpiration && m.ExpiresAt <= currentTime)
                continue;
            _evalScratch.Add(m);
        }

        if (_evalScratch.Count == 0)
            return Clamp(entry.BaseValue, entry.MinValue, entry.MaxValue);

        // Sort canonically by (Operation, SourceId, Value, HasExpiration, ExpiresAt) so evaluation
        // is bit-identical regardless of insertion order.
        _evalScratch.Sort(static (a, b) =>
        {
            var c = a.Operation.CompareTo(b.Operation);
            if (c != 0) return c;
            c = a.SourceId.CompareTo(b.SourceId);
            if (c != 0) return c;
            c = a.Value.CompareTo(b.Value);
            if (c != 0) return c;
            c = a.HasExpiration.CompareTo(b.HasExpiration);
            if (c != 0) return c;
            return a.ExpiresAt.CompareTo(b.ExpiresAt);
        });

        var additiveSum = 0d;
        var additivePercentSum = 0d;
        var multiplicativeProduct = 1d;

        for (var i = 0; i < _evalScratch.Count; i++)
        {
            var m = _evalScratch[i];
            switch (m.Operation)
            {
                case AttributeModifierOperation.Additive:
                    additiveSum += m.Value;
                    break;
                case AttributeModifierOperation.AdditivePercent:
                    additivePercentSum += m.Value;
                    break;
                case AttributeModifierOperation.Multiplicative:
                    multiplicativeProduct *= m.Value;
                    break;
            }
        }

        var result = (entry.BaseValue + additiveSum) * (1d + additivePercentSum) * multiplicativeProduct;
        if (!double.IsFinite(result))
        {
            if (double.IsPositiveInfinity(result))
                return double.IsFinite(entry.MaxValue) ? entry.MaxValue : double.MaxValue;
            if (double.IsNegativeInfinity(result))
                return double.IsFinite(entry.MinValue) ? entry.MinValue : double.MinValue;
            return Clamp(entry.BaseValue, entry.MinValue, entry.MaxValue);
        }

        return Clamp(result, entry.MinValue, entry.MaxValue);
    }

    private int FindMatchingIndex(int attributeId, long sourceId, AttributeModifierOperation operation)
    {
        for (var i = 0; i < _modifiers.Count; i++)
        {
            var m = _modifiers[i];
            if (m.AttributeId == attributeId && m.SourceId == sourceId && m.Operation == operation)
                return i;
        }
        return -1;
    }

    private void RemoveAllMatching(int attributeId, long sourceId, AttributeModifierOperation operation)
    {
        for (var i = _modifiers.Count - 1; i >= 0; i--)
        {
            var m = _modifiers[i];
            if (m.AttributeId == attributeId && m.SourceId == sourceId && m.Operation == operation)
                RemoveAtSwapBack(i);
        }
    }

    private void RemoveAtSwapBack(int index)
    {
        var last = _modifiers.Count - 1;
        if (index < last)
            _modifiers[index] = _modifiers[last];
        _modifiers.RemoveAt(last);
    }

    private void MarkDirty(int attributeId)
    {
        if (_attributes.TryGetValue(attributeId, out var entry))
        {
            entry.Dirty = true;
            _attributes[attributeId] = entry;
        }
    }

    private static double GetEffectMagnitude(AttributeModifierOperation operation, double value) =>
        operation == AttributeModifierOperation.Multiplicative
            ? Math.Abs(value - 1d)
            : Math.Abs(value);

    private static double Clamp(double value, double min, double max)
    {
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }

    private static void ValidateFinite(double value, string paramName)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(value, paramName);
    }

    private static void ValidateBounds(double minValue, double maxValue)
    {
        if (double.IsNaN(minValue))
            throw new ArgumentOutOfRangeException(nameof(minValue), "Minimum value cannot be NaN.");
        if (double.IsNaN(maxValue))
            throw new ArgumentOutOfRangeException(nameof(maxValue), "Maximum value cannot be NaN.");
        if (minValue > maxValue)
            throw new ArgumentOutOfRangeException(nameof(minValue), "Minimum value cannot exceed maximum value.");
    }

    private static void ValidateOperation(AttributeModifierOperation operation)
    {
        if (operation > AttributeModifierOperation.Multiplicative)
            throw new ArgumentOutOfRangeException(nameof(operation));
    }

    private static void ValidateStackingPolicy(AttributeStackingPolicy policy)
    {
        if (policy > AttributeStackingPolicy.RefreshExpiration)
            throw new ArgumentOutOfRangeException(nameof(policy));
    }
}
