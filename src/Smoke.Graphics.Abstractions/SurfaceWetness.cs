using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// How wet the world's surfaces are. Exposed surfaces darken and turn glossy with <see cref="Wetness"/>; flat ground gathers
/// patches of standing water with <see cref="Puddles"/>, rippled by falling drops with <see cref="Rain"/>, 0 to 1. Surfaces
/// under cover stay dry, where a <see cref="RainOcclusionLayout"/> map is set. The default value keeps every surface dry.
/// </summary>
public readonly record struct ViewportSurfaceWetness(float Wetness, float Puddles, float Rain = 0f)
{
    public bool IsActive => Wetness > 0f || Puddles > 0f;
}

/// <summary>
/// Layout of the rain occlusion map: the height in world metres of the highest static surface over each cell of a square
/// window around the camera. A surface below the height of its cell is under cover. Cells are addressed by their world cell
/// coordinates wrapped to the resolution, so the window moves with the camera by rewriting only the cells it uncovers.
/// </summary>
public static class RainOcclusionLayout
{
    public const int Resolution = 256;
    public const float CellSize = 0.5f;
    public const int CellCount = Resolution * Resolution;

    /// <summary>A cell open to the sky down to any depth.</summary>
    public const float Open = -1e30f;

    /// <summary>A cell not measured yet: everything in it counts as covered, so nothing wets before it is known.</summary>
    public const float Unknown = 1e30f;

    /// <summary>The world cell that contains a horizontal position.</summary>
    public static (int X, int Z) CellOf(float x, float z) =>
        ((int)MathF.Floor(x / CellSize), (int)MathF.Floor(z / CellSize));

    /// <summary>The index in the map of a world cell.</summary>
    public static int IndexOf(int cellX, int cellZ) =>
        (cellZ & (Resolution - 1)) * Resolution + (cellX & (Resolution - 1));

    /// <summary>The world cell at the low corner of the window centred on a position.</summary>
    public static (int X, int Z) WindowOrigin(Vector3 center)
    {
        var (x, z) = CellOf(center.X, center.Z);
        return (x - Resolution / 2, z - Resolution / 2);
    }
}
