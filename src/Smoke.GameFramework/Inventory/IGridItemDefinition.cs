namespace Smoke.Inventory;

/// <summary>Storage data supplied by a game's item definition.</summary>
public interface IGridItemDefinition
{
    ItemId Id { get; }
    byte GridWidth { get; }
    byte GridHeight { get; }
    int CellArea { get; }
    ushort MaxStack { get; }
    bool IsRotatable { get; }
    bool IsStackable { get; }
    bool CanStoreInGrid { get; }
    /// <summary>Non-negative category priority used before footprint when organizing storage.</summary>
    int SortRank { get; }
    (byte Width, byte Height) GetFootprint(bool rotated);
    float CalculateStackMassKg(ushort quantity);
}
