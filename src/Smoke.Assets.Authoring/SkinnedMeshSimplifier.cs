using Smoke.Graphics.Abstractions;

namespace Smoke.Assets;


/// <summary>Generates levels of detail for skinned meshes.</summary>
public static class SkinnedMeshSimplifier
{
    /// <summary>Returns the same mesh with simplified triangle lists in place of any it had.</summary>
    /// <remarks>
    /// Vertices on texture or normal seams and between materials stay, so a mesh with many of them may not reach the requested ratio.
    /// A level that would not have fewer triangles than the one before it is left out.
    /// </remarks>
    /// <param name="mesh">The full-detail mesh.</param>
    /// <param name="targets">The levels, from the largest screen size to the smallest.</param>
    public static SkinnedMeshData AddLods(SkinnedMeshData mesh, params ReadOnlySpan<LodTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        var lods = new List<SkinnedMeshLod>(targets.Length);
        var triangles = mesh.Mesh.Indices.Length / 3;
        foreach (ref readonly var target in targets)
        {
            var result = MeshSimplifier.Simplify(mesh.Mesh, new MeshSimplificationOptions { TargetRatio = target.TriangleRatio, KeepVertices = true });
            if (result.OutputTriangleCount >= triangles)
                continue;
            triangles = result.OutputTriangleCount;
            lods.Add(new SkinnedMeshLod(target.ScreenSize, result.Mesh.Indices.Span, result.Mesh.Primitives.Span));
        }
        return mesh.WithLods([.. lods]);
    }
}
