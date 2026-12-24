using Smoke.Extensions;

namespace Smoke.Inventory;

/// <summary>Compact, Native AOT-safe item identifier (0 = empty/invalid).</summary>
public readonly record struct ItemId(ushort Value)
{
    public static ItemId None => default;
    public bool IsValid => Value != 0;
}

/// <summary>Value-type stack stored inside pockets, holsters, or backpack grid cells.</summary>
public readonly struct ItemStack
{
    public ItemStack(ItemId itemId, ushort quantity, float condition = 1f)
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(condition);
        ItemId = itemId;
        Quantity = quantity;
        Condition = condition;
    }

    public ItemId ItemId { get; }
    public ushort Quantity { get; }
    public float Condition { get; }
    public bool IsEmpty => !ItemId.IsValid || Quantity == 0;
}
