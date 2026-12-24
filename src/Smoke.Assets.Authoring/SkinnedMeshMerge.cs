using Smoke.Graphics.Abstractions;

namespace Smoke.Assets;

/// <summary>Joins skinned meshes that share one skin into one mesh, one primitive and material per source primitive.</summary>
public static class SkinnedMeshMerge
{
    public static SkinnedMeshData Merge(IReadOnlyList<SkinnedMeshData> parts, string name) =>
        SkinnedMeshComposition.Combine(parts, name);
}
