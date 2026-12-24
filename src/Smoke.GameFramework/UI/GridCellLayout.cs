using System.Numerics;

namespace Smoke.UI;

/// <summary>Square-cell grid geometry using an inclusive outer edge for pointer selection.</summary>
public readonly record struct GridCellLayout(Vector2 Origin, int Columns, int Rows, float CellSize)
{
    public static float FitCellSize(float width, float height, int columns, int rows, float maxCellSize) =>
        MathF.Floor(MathF.Min(MathF.Min(width / columns, height / rows), maxCellSize));

    public bool TryHitTest(Vector2 point, out int cellX, out int cellY)
    {
        if (CellSize <= 0f || Columns <= 0 || Rows <= 0 ||
            point.X < Origin.X || point.X > Origin.X + CellSize * Columns ||
            point.Y < Origin.Y || point.Y > Origin.Y + CellSize * Rows)
        {
            cellX = cellY = -1;
            return false;
        }

        cellX = Math.Clamp((int)MathF.Floor((point.X - Origin.X) / CellSize), 0, Columns - 1);
        cellY = Math.Clamp((int)MathF.Floor((point.Y - Origin.Y) / CellSize), 0, Rows - 1);
        return true;
    }
}
