namespace Smoke.Navigation.Tests;

/// <summary>
/// A synthetic layout source: every column of every region is walkable. With <see cref="Ramp"/> the ground rises one unit per
/// two world columns eastward, <see cref="Deck"/> adds a second level over column (8, 8) and <see cref="Wall"/> closes column (8, 3).
/// </summary>
internal sealed class TestLayout(int layoutKind = 0, bool ramp = false, bool deck = false, bool wall = false) : INavigationLayoutSource
{
    public const int DeckColumn = 8;
    public const int DeckRise = 8;

    public int LayoutKind => layoutKind;

    public void GenerateLayout(NavigationGrid grid, int regionId, Span<ulong> walkable, Span<byte> heights)
    {
        var (gridX, _) = grid.GetCoordinates(regionId);
        for (var y = 0; y < HeightfieldLayout.Size; y++)
        {
            for (var x = 0; x < HeightfieldLayout.Size; x++)
            {
                if (wall && x == 8 && y == 3)
                    continue;
                var index = HeightfieldLayout.Index(x, y);
                HeightfieldLayout.SetBit(walkable, index);
                heights[index] = (byte)(ramp ? (gridX * HeightfieldLayout.Size + x) / 2 : 0);
            }
        }

        if (!deck)
            return;
        var ground = HeightfieldLayout.Index(DeckColumn, DeckColumn);
        var upper = HeightfieldLayout.Index(DeckColumn, DeckColumn, 1);
        HeightfieldLayout.SetBit(walkable, upper);
        heights[upper] = (byte)(heights[ground] + DeckRise);
    }

    public NavigationCell GetLandmark(int regionId) => new(1, 1);

    public static NavigationTile CreateTile(NavigationGrid grid, int regionId, TestLayout layout)
    {
        var walkable = new ulong[HeightfieldLayout.MaskWords];
        var heights = new byte[HeightfieldLayout.CellCount];
        layout.GenerateLayout(grid, regionId, walkable, heights);
        return NavigationTile.FromMasks(regionId, layout.LayoutKind, walkable, heights);
    }
}
