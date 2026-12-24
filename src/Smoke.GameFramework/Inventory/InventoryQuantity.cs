namespace Smoke.Inventory;

/// <summary>Computes the amount a destination can accept from a source.</summary>
public static class InventoryQuantity
{
    public static float Fit(float available, float stored, float capacity) =>
        MathF.Min(available, MathF.Max(0f, capacity - stored));
}
