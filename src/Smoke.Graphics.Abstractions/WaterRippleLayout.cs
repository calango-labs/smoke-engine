namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Layout of the water ripple map: a square window of cells, row by row along +Z, that holds how far bodies in the water have
/// moved its surface. Each cell packs the height in metres (low half) and the foam cover from 0 to 1 (high half) as
/// <see cref="System.Half"/>.
/// </summary>
public static class WaterRippleLayout
{
    public const int Resolution = 192;
    public const float CellSize = 0.125f;
    public const int CellCount = Resolution * Resolution;

    public static uint Pack(float height, float foam) =>
        BitConverter.HalfToUInt16Bits((Half)height) | (uint)BitConverter.HalfToUInt16Bits((Half)foam) << 16;
}
