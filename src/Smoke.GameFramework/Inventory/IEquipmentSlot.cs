namespace Smoke.Inventory;

/// <summary>Defines the item acceptance rule for an equipment slot.</summary>
public interface IEquipmentSlot<TSlot, TDefinition> where TSlot : struct, Enum where TDefinition : struct
{
    TSlot SlotKind { get; }
    bool CanAccept(in TDefinition definition);
}
