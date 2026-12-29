using Smoke.Core;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>Editable entities and their bindings to one imported set of meshes and materials.</summary>
public sealed class StaticScene
{
    private readonly ImportedScene _source;
    private readonly Dictionary<int, int> _meshBindings = [];

    internal StaticScene(ImportedScene source)
    {
        _source = source;
        foreach (var node in source.Nodes.Span)
            AddEntity(node.Name, node.LocalTransform, node.ParentIndex, node.MeshIndex);
    }

    public Scene Entities { get; } = new();
    public int MeshInstanceCount => _meshBindings.Count;

    /// <summary>Removes an entity's mesh from subsequent projections while preserving its hierarchy and transform.</summary>
    public bool RemoveMeshBinding(int entityIndex) => _meshBindings.Remove(entityIndex);

    public int AddEntity(string name, Matrix4x4 localTransform, int? parentIndex = null, int? meshIndex = null)
    {
        if (meshIndex is int mesh && (uint)mesh >= (uint)_source.Meshes.Length)
            throw new ArgumentOutOfRangeException(nameof(meshIndex), "The mesh must belong to the imported scene.");

        var entity = Entities.AddEntity(name, localTransform, parentIndex);
        if (meshIndex is int index)
            _meshBindings.Add(entity, index);
        return entity;
    }

    /// <summary>Bakes instances matching an explicit <paramref name="targetLod"/> suffix, or null if absent.</summary>
    public MeshData? CreateLodMesh(AssetLodLevel targetLod)
    {
        var meshes = _source.Meshes.Span;
        var nodes = _source.Nodes.Span;
        var vertexCount = 0;
        var indexCount = 0;
        var primitiveCount = 0;

        foreach (var (entityIndex, meshIndex) in _meshBindings)
        {
            var nodeName = (uint)entityIndex < (uint)nodes.Length ? nodes[entityIndex].Name : "";
            var meshName = meshes[meshIndex].Name;
            if (AssetExtractionHelpers.IsColliderName(nodeName, meshName))
                continue;
            var (_, lodLevel, hasSuffix) = AssetExtractionHelpers.ParseLodName(nodeName, meshName);
            if (!hasSuffix || lodLevel != targetLod)
                continue;
            var mesh = meshes[meshIndex];
            vertexCount += mesh.Vertices.Length;
            indexCount += mesh.Indices.Length;
            primitiveCount += mesh.Primitives.Length;
            if (vertexCount > ImportedScene.MaximumVertices || indexCount > ImportedScene.MaximumIndices)
                throw new InvalidDataException("The scene exceeds the flattened LOD geometry limit.");
        }

        if (vertexCount == 0 || indexCount == 0)
            return null;

        var vertices = new MeshVertex[vertexCount];
        var indices = new uint[indexCount];
        var primitives = new MeshPrimitive[primitiveCount];
        var worldTransforms = new Matrix4x4[Entities.Count];
        Entities.CopyWorldTransforms(worldTransforms);
        var vertexOffset = 0;
        var indexOffset = 0;
        var primitiveOffset = 0;
        for (var entityIndex = 0; entityIndex < worldTransforms.Length; entityIndex++)
        {
            if (!_meshBindings.TryGetValue(entityIndex, out var meshIndex))
                continue;
            var nodeName = (uint)entityIndex < (uint)nodes.Length ? nodes[entityIndex].Name : "";
            var meshName = meshes[meshIndex].Name;
            if (AssetExtractionHelpers.IsColliderName(nodeName, meshName))
                continue;
            var (_, lodLevel, hasSuffix) = AssetExtractionHelpers.ParseLodName(nodeName, meshName);
            if (!hasSuffix || lodLevel != targetLod)
                continue;

            var mesh = meshes[meshIndex];
            var world = worldTransforms[entityIndex];
            BakeVertices(mesh.Vertices.Span, mesh.Indices.Span, mesh.Primitives.Span, _source.Materials.Span, world,
                vertices.AsSpan(vertexOffset, mesh.Vertices.Length));
            BakeIndices(mesh.Indices.Span, world, (uint)vertexOffset, indices.AsSpan(indexOffset, mesh.Indices.Length));
            foreach (var primitive in mesh.Primitives.Span)
                primitives[primitiveOffset++] = primitive with { FirstIndex = (uint)indexOffset + primitive.FirstIndex };
            vertexOffset += mesh.Vertices.Length;
            indexOffset += mesh.Indices.Length;
        }

        return MeshData.CreateFromOwnedArrays($"{_source.Name}_{targetLod}", vertices, indices, primitives,
            _source.Materials.Length > 0 ? _source.Materials.ToArray() : [MeshMaterial.PreviewDefault]);
    }

    /// <summary>Bakes instances into one mesh for the static viewport renderer.</summary>
    public MeshData CreatePreviewMesh()
    {
        var meshes = _source.Meshes.Span;
        var nodes = _source.Nodes.Span;
        var hasExplicitLod0 = false;
        foreach (var (entityIndex, meshIndex) in _meshBindings)
        {
            var nodeName = (uint)entityIndex < (uint)nodes.Length ? nodes[entityIndex].Name : "";
            var meshName = meshes[meshIndex].Name;
            if (!AssetExtractionHelpers.IsColliderName(nodeName, meshName))
            {
                var (_, lodLevel, hasSuffix) = AssetExtractionHelpers.ParseLodName(nodeName, meshName);
                if (hasSuffix && lodLevel == AssetLodLevel.Lod0)
                {
                    hasExplicitLod0 = true;
                    break;
                }
            }
        }

        bool ShouldIncludeInPreview(
            int entityIndex,
            int meshIndex,
            ReadOnlySpan<ImportedSceneNode> sceneNodes,
            ReadOnlySpan<ImportedMesh> sceneMeshes)
        {
            if (_meshBindings.Count == 0)
                return false;
            var nodeName = (uint)entityIndex < (uint)sceneNodes.Length ? sceneNodes[entityIndex].Name : "";
            var meshName = sceneMeshes[meshIndex].Name;
            if (_meshBindings.Count > 1 && AssetExtractionHelpers.IsColliderName(nodeName, meshName))
                return false;
            var (_, lodLevel, hasSuffix) = AssetExtractionHelpers.ParseLodName(nodeName, meshName);
            if (hasExplicitLod0 && hasSuffix && lodLevel != AssetLodLevel.Lod0)
                return false;
            return true;
        }

        var vertexCount = 0;
        var indexCount = 0;
        var primitiveCount = 0;
        foreach (var (entityIndex, meshIndex) in _meshBindings)
        {
            if (!ShouldIncludeInPreview(entityIndex, meshIndex, nodes, meshes))
                continue;
            var mesh = meshes[meshIndex];
            vertexCount += mesh.Vertices.Length;
            indexCount += mesh.Indices.Length;
            primitiveCount += mesh.Primitives.Length;
            if (vertexCount > ImportedScene.MaximumVertices || indexCount > ImportedScene.MaximumIndices)
                throw new InvalidDataException("The scene exceeds the flattened preview geometry limit.");
        }

        var includeAllFallback = vertexCount == 0;
        if (includeAllFallback)
        {
            foreach (var meshIndex in _meshBindings.Values)
            {
                var mesh = meshes[meshIndex];
                vertexCount += mesh.Vertices.Length;
                indexCount += mesh.Indices.Length;
                primitiveCount += mesh.Primitives.Length;
            }
        }

        var vertices = new MeshVertex[vertexCount];
        var indices = new uint[indexCount];
        var primitives = new MeshPrimitive[primitiveCount];
        var worldTransforms = new Matrix4x4[Entities.Count];
        Entities.CopyWorldTransforms(worldTransforms);
        var vertexOffset = 0;
        var indexOffset = 0;
        var primitiveOffset = 0;
        var includedCount = 0;
        MorphTargetSet? singleMorphTargets = null;
        for (var entityIndex = 0; entityIndex < worldTransforms.Length; entityIndex++)
        {
            if (!_meshBindings.TryGetValue(entityIndex, out var meshIndex))
                continue;
            if (!includeAllFallback && !ShouldIncludeInPreview(entityIndex, meshIndex, nodes, meshes))
                continue;

            var mesh = meshes[meshIndex];
            var world = worldTransforms[entityIndex];
            BakeVertices(mesh.Vertices.Span, mesh.Indices.Span, mesh.Primitives.Span, _source.Materials.Span, world,
                vertices.AsSpan(vertexOffset, mesh.Vertices.Length));
            BakeIndices(mesh.Indices.Span, world, (uint)vertexOffset, indices.AsSpan(indexOffset, mesh.Indices.Length));
            foreach (var primitive in mesh.Primitives.Span)
                primitives[primitiveOffset++] = primitive with { FirstIndex = (uint)indexOffset + primitive.FirstIndex };

            includedCount++;
            singleMorphTargets = includedCount == 1 && world == Matrix4x4.Identity ? mesh.MorphTargets : null;
            vertexOffset += mesh.Vertices.Length;
            indexOffset += mesh.Indices.Length;
        }

        return MeshData.CreateFromOwnedArrays(meshes[0].Name, vertices, indices, primitives, _source.Materials.ToArray())
            .WithMorphTargets(singleMorphTargets);
    }

    internal static MeshData BakeMesh(MeshData mesh, Matrix4x4 world)
    {
        var vertices = new MeshVertex[mesh.Vertices.Length];
        var indices = new uint[mesh.Indices.Length];
        BakeVertices(mesh.Vertices.Span, mesh.Indices.Span, mesh.Primitives.Span, mesh.Materials.Span, world, vertices);
        BakeIndices(mesh.Indices.Span, world, 0, indices);
        return MeshData.CreateFromOwnedArrays(mesh.Name, vertices, indices, mesh.Primitives.ToArray(), mesh.Materials.ToArray());
    }

    private static void BakeIndices(ReadOnlySpan<uint> input, Matrix4x4 world, uint vertexOffset, Span<uint> output)
    {
        var reverseWinding = world.GetDeterminant() < 0;
        for (var index = 0; index < input.Length; index += 3)
        {
            output[index] = vertexOffset + input[index];
            output[index + 1] = vertexOffset + input[index + (reverseWinding ? 2 : 1)];
            output[index + 2] = vertexOffset + input[index + (reverseWinding ? 1 : 2)];
        }
    }

    private static void BakeVertices(ReadOnlySpan<MeshVertex> input, ReadOnlySpan<uint> indices, ReadOnlySpan<MeshPrimitive> primitives,
        ReadOnlySpan<MeshMaterial> materials, Matrix4x4 world, Span<MeshVertex> output)
    {
        var normalMatrix = Matrix4x4.Identity;
        foreach (var primitive in primitives)
        {
            if (!primitive.HasVertexNormals)
                continue;
            if (!Matrix4x4.Invert(world, out var inverse))
                throw new InvalidDataException("A node transform with supplied normals must be invertible.");
            normalMatrix = Matrix4x4.Transpose(inverse);
            break;
        }

        // Foliage uses the tangent slot for fade distances and wind weights, which are independent of the node transform.
        var foliageCount = 0;
        foreach (var primitive in primitives)
            if (materials[(int)primitive.MaterialIndex].FoliageCard)
                foliageCount++;
        var allFoliage = foliageCount > 0 && foliageCount == primitives.Length;
        bool[]? foliageVertices = null;
        if (foliageCount > 0 && !allFoliage)
        {
            foliageVertices = new bool[input.Length];
            foreach (var primitive in primitives)
            {
                if (!materials[(int)primitive.MaterialIndex].FoliageCard)
                    continue;
                foreach (var vertexIndex in indices.Slice((int)primitive.FirstIndex, (int)primitive.IndexCount))
                    foliageVertices[(int)vertexIndex] = true;
            }
        }

        var reverseWinding = world.GetDeterminant() < 0f;
        for (var index = 0; index < input.Length; index++)
        {
            var vertex = input[index];
            var position = Vector3.Transform(new Vector3(vertex.X, vertex.Y, vertex.Z), world);
            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
                throw new InvalidDataException("A node transform produced a non-finite vertex position.");
            var normal = Vector3.UnitY;
            // A zero vector marks vertices from a primitive without a supplied NORMAL accessor.
            if (vertex.NX != 0 || vertex.NY != 0 || vertex.NZ != 0)
            {
                normal = Vector3.TransformNormal(new Vector3(vertex.NX, vertex.NY, vertex.NZ), normalMatrix);
                var lengthSquared = normal.LengthSquared();
                if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-12f)
                    throw new InvalidDataException("NORMAL cannot be normalized after node transformation.");
                normal /= MathF.Sqrt(lengthSquared);
            }
            var tangent = Vector3.Zero;
            var tangentSign = vertex.TW;
            if (allFoliage || foliageVertices?[index] == true)
                tangent = new Vector3(vertex.TX, vertex.TY, vertex.TZ);
            else if (vertex.TX != 0 || vertex.TY != 0 || vertex.TZ != 0)
            {
                tangent = Vector3.TransformNormal(new Vector3(vertex.TX, vertex.TY, vertex.TZ), world);
                tangent -= normal * Vector3.Dot(normal, tangent);
                var tLenSq = tangent.LengthSquared();
                if (float.IsFinite(tLenSq) && tLenSq >= 1e-12f)
                {
                    tangent /= MathF.Sqrt(tLenSq);
                    if (reverseWinding)
                        tangentSign = -tangentSign;
                }
                else
                {
                    tangent = Vector3.Zero;
                    tangentSign = LimbSway.IsCoded(vertex.TW) ? MathF.Abs(vertex.TW) : 1f;
                }
            }
            output[index] = new MeshVertex(position.X, position.Y, position.Z, vertex.R, vertex.G, vertex.B,
                normal.X, normal.Y, normal.Z, vertex.U, vertex.V, tangent.X, tangent.Y, tangent.Z, tangentSign);
        }
    }
}
