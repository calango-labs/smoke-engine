using Smoke.Animation;
using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json.Nodes;

namespace Smoke.Assets.Gltf;

/// <summary>Centers a GLB on the ground and scales it uniformly without flattening the scene.</summary>
public static class GlbNormalizer
{
    private const uint GlbMagic = 0x46546C67;
    private const uint JsonChunkType = 0x4E4F534A;

    public static byte[] Normalize(ReadOnlyMemory<byte> source, float targetHeightMeters, out Vector3 dimensions)
    {
        if (!float.IsFinite(targetHeightMeters) || targetHeightMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(targetHeightMeters));
        var scene = GlbMeshImporter.LoadScene(source);
        var (min, max) = ComputeRestBounds(scene);
        var height = max.Y - min.Y;
        if (height <= 0f)
            throw new InvalidDataException("Cannot scale a model with zero height.");
        var scale = targetHeightMeters / height;
        dimensions = (max - min) * scale;
        var center = (min + max) * 0.5f;
        var translation = -new Vector3(center.X, min.Y, center.Z) * scale;
        return WrapGlbSceneRootTransform(source, translation, scale);
    }

    private static (Vector3 Min, Vector3 Max) ComputeRestBounds(ImportedScene scene)
    {
        var nodes = scene.Nodes.Span;
        var meshes = scene.Meshes.Span;
        var worldMatrices = AssetExtractionHelpers.ComputeWorldMatrices(nodes);

        Matrix4x4[][]? skinPalettes = null;
        if (scene.Skins.Length > 0)
        {
            skinPalettes = new Matrix4x4[scene.Skins.Length][];
            for (var s = 0; s < scene.Skins.Length; s++)
            {
                var skeleton = scene.CreateSkeleton(s);
                var model = new Matrix4x4[skeleton.JointCount];
                var palette = new Matrix4x4[skeleton.JointCount];
                SkeletonPose.ComputeModelTransforms(skeleton, skeleton.RestPose, model);
                SkeletonPose.ComputeJointPalette(skeleton, model, palette);
                skinPalettes[s] = palette;
            }
        }

        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (var i = 0; i < nodes.Length; i++)
        {
            var entry = nodes[i];
            if (entry.MeshIndex is not int meshIndex)
                continue;
            var mesh = meshes[meshIndex];
            if (AssetExtractionHelpers.IsColliderName(entry.Name, mesh.Name) ||
                AssetExtractionHelpers.ParseLodName(entry.Name, mesh.Name).LodLevel != AssetLodLevel.Lod0)
                continue;
            var vertices = mesh.Vertices.Span;

            if (entry.SkinIndex is int skinIdx && skinPalettes is not null && mesh.IsSkinned)
            {
                var palette = skinPalettes[skinIdx];
                var weights = mesh.SkinWeights.Span;
                for (var v = 0; v < vertices.Length; v++)
                {
                    var pos = new Vector3(vertices[v].X, vertices[v].Y, vertices[v].Z);
                    var w = weights[v];
                    var skinned =
                        Vector3.Transform(pos, palette[w.Joint0]) * w.Weight0 +
                        Vector3.Transform(pos, palette[w.Joint1]) * w.Weight1 +
                        Vector3.Transform(pos, palette[w.Joint2]) * w.Weight2 +
                        Vector3.Transform(pos, palette[w.Joint3]) * w.Weight3;
                    min = Vector3.Min(min, skinned);
                    max = Vector3.Max(max, skinned);
                }
            }
            else
            {
                var world = worldMatrices[i];
                for (var v = 0; v < vertices.Length; v++)
                {
                    var pos = Vector3.Transform(new Vector3(vertices[v].X, vertices[v].Y, vertices[v].Z), world);
                    min = Vector3.Min(min, pos);
                    max = Vector3.Max(max, pos);
                }
            }
        }

        if (!float.IsFinite(min.X))
            throw new InvalidDataException("The input LOD0 meshes contain no vertices.");

        return (min, max);
    }

    private static byte[] WrapGlbSceneRootTransform(ReadOnlyMemory<byte> sourceGlb, Vector3 translation, float uniformScale)
    {
        if (uniformScale == 1f && translation == Vector3.Zero)
            return sourceGlb.ToArray();

        var data = sourceGlb.Span;
        var jsonChunkLen = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(12, 4));
        var jsonOffset = 20;
        var binChunkHeaderOffset = jsonOffset + jsonChunkLen;
        var remainingChunks = data[binChunkHeaderOffset..];
        var root = JsonNode.Parse(data.Slice(jsonOffset, jsonChunkLen))!.AsObject();
        var nodes = root["nodes"]?.AsArray() ?? new JsonArray();
        if (root["scenes"] is null)
        {
            // Match the importer fallback for a GLB without a scene.
            root["nodes"] ??= nodes;
            root["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(nodes.Count) });
            nodes.Insert(nodes.Count, new JsonObject { ["mesh"] = 0 });
        }
        var activeScene = root["scenes"]![root["scene"]?.GetValue<int>() ?? 0]!;
        var children = activeScene["nodes"];
        activeScene["nodes"] = new JsonArray(nodes.Count);
        nodes.Insert(nodes.Count, new JsonObject
        {
            ["name"] = "SmokeNormalizedRoot",
            ["translation"] = new JsonArray(translation.X, translation.Y, translation.Z),
            ["scale"] = new JsonArray(uniformScale, uniformScale, uniformScale),
            ["children"] = children
        });

        var jsonBytes = System.Text.Encoding.UTF8.GetBytes(root.ToJsonString());
        var paddedJsonLen = (jsonBytes.Length + 3) & ~3;
        var totalLen = checked(20 + paddedJsonLen + remainingChunks.Length);

        var result = new byte[totalLen];
        var span = result.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span[..4], GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), (uint)totalLen);

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), (uint)paddedJsonLen);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), JsonChunkType);
        jsonBytes.CopyTo(span.Slice(20, jsonBytes.Length));
        span.Slice(20 + jsonBytes.Length, paddedJsonLen - jsonBytes.Length).Fill(0x20);

        remainingChunks.CopyTo(span[(20 + paddedJsonLen)..]);
        return result;
    }
}
