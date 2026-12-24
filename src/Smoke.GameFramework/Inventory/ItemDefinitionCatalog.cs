namespace Smoke.Inventory;

/// <summary>
/// Dense, O(1), allocation-free lookup table for item definitions entries keyed by <see cref="ItemId"/>.
/// </summary>
public readonly struct ItemDefinitionCatalog<TDefinition> where TDefinition : struct, IGridItemDefinition
{
    private readonly TDefinition[] _byId;

    private ItemDefinitionCatalog(TDefinition[] byId, int count)
    {
        _byId = byId;
        Count = count;
    }

    public int Count { get; }

    /// <summary>Raw dense backing span indexed by <see cref="ItemId.Value"/>; entries with <see cref="ItemId.IsValid"/> == false are empty slots.</summary>
    public ReadOnlySpan<TDefinition> RawEntries => _byId;

    public static ItemDefinitionCatalog<TDefinition> Create(ReadOnlySpan<TDefinition> definitions)
    {
        ushort maxId = 0;
        for (var i = 0; i < definitions.Length; i++)
        {
            if (definitions[i].Id.Value > maxId)
                maxId = definitions[i].Id.Value;
        }

        var table = new TDefinition[maxId + 1];
        for (var i = 0; i < definitions.Length; i++)
        {
            var id = definitions[i].Id.Value;
            if (table[id].Id.IsValid)
                throw new ArgumentException($"Duplicate ItemId {id} in the catalog.", nameof(definitions));
            table[id] = definitions[i];
        }

        return new ItemDefinitionCatalog<TDefinition>(table, definitions.Length);
    }

    public bool TryGet(ItemId id, out TDefinition definition)
    {
        if (_byId is not null && id.IsValid && id.Value < _byId.Length)
        {
            var entry = _byId[id.Value];
            if (entry.Id.IsValid)
            {
                definition = entry;
                return true;
            }
        }

        definition = default;
        return false;
    }

    public TDefinition this[ItemId id] => TryGet(id, out var def)
        ? def
        : throw new KeyNotFoundException($"ItemId {id.Value} was not found in the catalog.");
}
