using Smoke.Graphics.Abstractions;

namespace Smoke.Characters;

/// <summary>
/// Prunes triangles from a skinned body mesh whose vertices fall inside a garment's opaque UV body mask,
/// eliminating hidden overdraw and sleeve/collar poke-through (Mutable-style body masking).
/// </summary>
public static class SkinnedMeshBodyMasker
{
    public static SkinnedMeshData RemoveCoveredTriangles(
        SkinnedMeshData body,
        ReadOnlySpan<byte> uvMask,
        int maskWidth,
        int maskHeight,
        byte threshold = 128)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maskWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maskHeight);
        if (uvMask.Length < maskWidth * maskHeight)
            throw new ArgumentException("Mask buffer is smaller than width * height.", nameof(uvMask));

        var mesh = body.Mesh;
        var vertices = mesh.Vertices.Span;
        var indices = mesh.Indices.Span;
        var primitives = mesh.Primitives.Span;

        var keptIndices = new List<uint>(indices.Length);
        var keptPrimitives = new List<MeshPrimitive>(primitives.Length);
        for (var p = 0; p < primitives.Length; p++)
        {
            var primitive = primitives[p];
            var firstIndex = (uint)keptIndices.Count;
            var end = (int)(primitive.FirstIndex + primitive.IndexCount);
            for (var i = (int)primitive.FirstIndex; i + 2 < end; i += 3)
            {
                var i0 = indices[i];
                var i1 = indices[i + 1];
                var i2 = indices[i + 2];
                if (IsCovered(vertices[(int)i0], uvMask, maskWidth, maskHeight, threshold) &&
                    IsCovered(vertices[(int)i1], uvMask, maskWidth, maskHeight, threshold) &&
                    IsCovered(vertices[(int)i2], uvMask, maskWidth, maskHeight, threshold))
                    continue;

                keptIndices.Add(i0);
                keptIndices.Add(i1);
                keptIndices.Add(i2);
            }

            var indexCount = (uint)keptIndices.Count - firstIndex;
            if (indexCount > 0)
                keptPrimitives.Add(primitive with { FirstIndex = firstIndex, IndexCount = indexCount });
        }

        if (keptIndices.Count == indices.Length)
            return body;

        var filteredMesh = MeshData.CreateFromOwnedArrays(
            mesh.Name,
            mesh.Vertices.ToArray(),
            [.. keptIndices],
            [.. keptPrimitives],
            mesh.Materials.ToArray());
        return SkinnedMeshData.CreateFromOwnedArrays(filteredMesh, body.Weights.ToArray(), body.JointCount);
    }

    private static bool IsCovered(in MeshVertex vertex, ReadOnlySpan<byte> mask, int width, int height, byte threshold)
    {
        var u = vertex.U - MathF.Floor(vertex.U);
        var v = vertex.V - MathF.Floor(vertex.V);
        var x = Math.Clamp((int)(u * width), 0, width - 1);
        var y = Math.Clamp((int)(v * height), 0, height - 1);
        return mask[y * width + x] >= threshold;
    }
}
