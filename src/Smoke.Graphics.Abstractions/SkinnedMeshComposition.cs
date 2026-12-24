namespace Smoke.Graphics.Abstractions;

/// <summary>Combines meshes expressed in the same joint and texture index spaces.</summary>
public static class SkinnedMeshComposition
{
    public static SkinnedMeshData Combine(IReadOnlyList<SkinnedMeshData> parts, string name)
    {
        ArgumentOutOfRangeException.ThrowIfZero(parts.Count, nameof(parts));
        var jointCount = parts[0].JointCount;
        if (parts.Count == 1 && parts[0].Mesh.Materials.Length <= 1 && parts[0].Mesh.Primitives.Length <= 1)
            return parts[0];

        var vertexCount = 0;
        var indexCount = 0;
        checked
        {
            foreach (var part in parts)
            {
                if (part.JointCount != jointCount)
                    throw new ArgumentException("All parts must use the same joint palette.", nameof(parts));

                vertexCount += part.Mesh.Vertices.Length;
                indexCount += part.Mesh.Indices.Length;
            }
        }

        var vertices = new MeshVertex[vertexCount];
        var weights = new MeshSkinWeights[vertexCount];
        var indices = new uint[indexCount];
        var dedupMaterials = new List<MeshMaterial>();
        var buckets = new List<(int MaterialIndex, bool HasVertexNormals, List<uint> Indices)>();
        var vertexOffset = 0;
        foreach (var part in parts)
        {
            var mesh = part.Mesh;
            mesh.Vertices.Span.CopyTo(vertices.AsSpan(vertexOffset));
            part.Weights.Span.CopyTo(weights.AsSpan(vertexOffset));
            var partIndices = mesh.Indices.Span;
            var partMaterials = mesh.Materials.Span;

            foreach (var primitive in mesh.Primitives.Span)
            {
                if (primitive.IndexCount == 0)
                    continue;

                var srcMat = partMaterials[(int)primitive.MaterialIndex];
                var matIdx = FindOrAddMaterial(dedupMaterials, in srcMat);
                var bucketIdx = FindOrAddBucket(buckets, matIdx, primitive.HasVertexNormals, (int)primitive.IndexCount);
                var bucketIndices = buckets[bucketIdx].Indices;
                var end = (int)(primitive.FirstIndex + primitive.IndexCount);
                var vOffset = (uint)vertexOffset;
                for (var i = (int)primitive.FirstIndex; i < end; i++)
                    bucketIndices.Add(partIndices[i] + vOffset);
            }

            vertexOffset += mesh.Vertices.Length;
        }

        var primitives = new MeshPrimitive[buckets.Count];
        var writeOffset = 0;
        for (var i = 0; i < buckets.Count; i++)
        {
            var (matIdx, hasNormals, bucketIndices) = buckets[i];
            var firstIndex = (uint)writeOffset;
            for (var j = 0; j < bucketIndices.Count; j++)
                indices[writeOffset++] = bucketIndices[j];
            primitives[i] = new MeshPrimitive(firstIndex, (uint)bucketIndices.Count, (uint)matIdx, hasNormals);
        }

        var finalIndices = writeOffset == indices.Length ? indices : indices.AsSpan(0, writeOffset).ToArray();
        var materials = dedupMaterials.Count == 0 ? [MeshMaterial.PreviewDefault] : dedupMaterials.ToArray();
        var merged = MeshData.CreateFromOwnedArrays(name, vertices, finalIndices, primitives, materials);
        return SkinnedMeshData.CreateFromOwnedArrays(merged, weights, jointCount);
    }

    private static int FindOrAddMaterial(List<MeshMaterial> materials, in MeshMaterial candidate)
    {
        for (var i = 0; i < materials.Count; i++)
        {
            if (materials[i] == candidate)
                return i;
        }
        materials.Add(candidate);
        return materials.Count - 1;
    }

    private static int FindOrAddBucket(
        List<(int MaterialIndex, bool HasVertexNormals, List<uint> Indices)> buckets,
        int materialIndex,
        bool hasVertexNormals,
        int capacityHint)
    {
        for (var i = 0; i < buckets.Count; i++)
        {
            if (buckets[i].MaterialIndex == materialIndex && buckets[i].HasVertexNormals == hasVertexNormals)
                return i;
        }
        buckets.Add((materialIndex, hasVertexNormals, new List<uint>(capacityHint)));
        return buckets.Count - 1;
    }
}
