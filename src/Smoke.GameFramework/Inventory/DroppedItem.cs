using System.Numerics;

namespace Smoke.Inventory;

/// <summary>A stable item stack placed in the world until pickup.</summary>
public readonly record struct DroppedItem(uint EntityId, ItemStack Stack, Vector3 WorldPosition, float YawRadians, uint DroppedAtTick)
{
    public bool IsValid => EntityId != 0 && !Stack.IsEmpty;
}
