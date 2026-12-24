using Smoke.Graphics.Abstractions;
using Smoke.Physics;

namespace Smoke.World;

/// <summary>Supplies CPU-side terrain data and its world map projection.</summary>
public interface IWorldTerrainSource
{
    ushort[] CreateHeightmap(out WorldHeightmapDescriptor heightmap);

    /// <summary>Warms assets before renderer access is available.</summary>
    void PrepareAssets(in WorldHeightmapDescriptor heightmap, ushort[] heightSamples, string? terrainDumpDirectory) { }

    RgbaTextureImage CreateMapImage(in WorldHeightmapDescriptor heightmap, ushort[] heightSamples);
}
