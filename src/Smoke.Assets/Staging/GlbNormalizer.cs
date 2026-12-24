using Smoke.Animation;
using Smoke.Assets.Gltf;
using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Smoke.Assets.Staging;

/// <summary>Normalizes raw GLB assets to engine staging specifications.</summary>
public static class GlbNormalizer
{
    private const uint GlbMagic = 0x46546C67;
    private const uint JsonChunkType = 0x4E4F534A;
    private const uint BinaryChunkType = 0x004E4942;

    public sealed record NormalizationResult(
        string StagingDirectory,
        string GlbPath,
        string ManifestPath,
        StagingAssetManifest Manifest,
        MeshData NormalizedMesh);

    public static NormalizationResult Normalize(
        string inputGlbPath,
        string id,
        ArtStylePreset style = ArtStylePreset.StylizedHandPainted,
        DetailTier detail = DetailTier.StandardProp,
        float targetHeightMeters = 1.0f,
        string? displayName = null,
        string? stagingRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputGlbPath);
        AssetIdNaming.ThrowIfInvalidAssetId(id, nameof(id));
        if (targetHeightMeters <= 0f || !float.IsFinite(targetHeightMeters))
            throw new ArgumentOutOfRangeException(nameof(targetHeightMeters), "Target height must be a positive finite number.");

        if (!File.Exists(inputGlbPath))
            throw new FileNotFoundException($"Input GLB file '{inputGlbPath}' was not found.", inputGlbPath);

        var root = stagingRoot ?? Path.Combine(Directory.GetCurrentDirectory(), "assets", "_staging");
        var stagingDir = Path.Combine(root, id);
        Directory.CreateDirectory(stagingDir);

        var glbPath = Path.Combine(stagingDir, "model.glb");
        var manifestPath = Path.Combine(stagingDir, StagingAssetManifest.FileName);

        var scene = GlbMeshImporter.LoadScene(inputGlbPath);
        if (detail is DetailTier.Character or DetailTier.Weapon ||
            HasStructuredHierarchy(scene))
        {
            return NormalizePreservingHierarchy(
                inputGlbPath,
                id,
                style,
                detail,
                targetHeightMeters,
                displayName,
                stagingDir,
                glbPath,
                manifestPath);
        }

        // Static single-LOD prop tiers without colliders/skins flatten hierarchy into a single preview mesh for lightweight batching.
        var previewMesh = scene.CreatePreviewMesh();

        var vertices = previewMesh.Vertices.Span;
        if (vertices.Length == 0)
            throw new InvalidDataException("The input mesh contains no vertices.");

        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (var i = 0; i < vertices.Length; i++)
        {
            var p = new Vector3(vertices[i].X, vertices[i].Y, vertices[i].Z);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }

        var origWidth = max.X - min.X;
        var origHeight = max.Y - min.Y;
        var origDepth = max.Z - min.Z;

        var scale = origHeight > 1e-6f ? targetHeightMeters / origHeight : 1f;
        var centerX = (min.X + max.X) * 0.5f;
        var centerZ = (min.Z + max.Z) * 0.5f;
        var minY = min.Y;

        var newVertices = new MeshVertex[vertices.Length];
        for (var i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            var newX = (v.X - centerX) * scale;
            var newY = (v.Y - minY) * scale;
            var newZ = (v.Z - centerZ) * scale;

            newVertices[i] = new MeshVertex(
                newX, newY, newZ,
                v.R, v.G, v.B,
                v.NX, v.NY, v.NZ,
                v.U, v.V,
                v.TX, v.TY, v.TZ, v.TW);
        }

        var actualDimensions = new Vector3(origWidth * scale, targetHeightMeters, origDepth * scale);
        var triangleCount = previewMesh.Indices.Length / 3;
        var collider = new SceneBox(
            new SceneVector(0f, actualDimensions.Y * 0.5f, 0f),
            new SceneVector(actualDimensions.X, actualDimensions.Y, actualDimensions.Z));

        var normalizedMesh = MeshData.CreateFromOwnedArrays(
            string.IsNullOrWhiteSpace(previewMesh.Name) ? id : previewMesh.Name,
            newVertices,
            previewMesh.Indices.ToArray(),
            previewMesh.Primitives.ToArray(),
            previewMesh.Materials.ToArray());

        GlbWriter.Write(glbPath, normalizedMesh, scene.Images.Span, scene.Textures.Span);

        var manifest = new StagingAssetManifest
        {
            Id = id,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? Humanize(id) : displayName,
            Style = style,
            Detail = detail,
            TargetHeightMeters = targetHeightMeters,
            ActualDimensions = actualDimensions,
            TriangleCount = triangleCount,
            Status = StagingAssetStatus.PendingReview,
            ReviewNotes = null,
            Collider = collider
        };

        manifest.Save(manifestPath);
        return new NormalizationResult(stagingDir, glbPath, manifestPath, manifest, normalizedMesh);
    }

    private static NormalizationResult NormalizePreservingHierarchy(
        string inputGlbPath,
        string id,
        ArtStylePreset style,
        DetailTier detail,
        float targetHeightMeters,
        string? displayName,
        string stagingDir,
        string glbPath,
        string manifestPath)
    {
        var sourceBytes = File.ReadAllBytes(inputGlbPath);
        var scene = GlbMeshImporter.LoadScene(sourceBytes, id);

        var (min, max, lod0Tris) = ComputeLod0RestBounds(scene, detail);
        var origWidth = max.X - min.X;
        var origHeight = max.Y - min.Y;
        var origDepth = max.Z - min.Z;

        var scale = origHeight > 1e-6f ? targetHeightMeters / origHeight : 1f;
        var centerX = (min.X + max.X) * 0.5f;
        var centerZ = (min.Z + max.Z) * 0.5f;
        var translation = new Vector3(-centerX * scale, -min.Y * scale, -centerZ * scale);

        var normalizedBytes = WrapGlbSceneRootTransform(sourceBytes, translation, scale);
        File.WriteAllBytes(glbPath, normalizedBytes);

        // Reload and verify the normalized GLB preserves valid hierarchy/geometry.
        var reloadedScene = GlbMeshImporter.LoadScene(normalizedBytes, id);
        var previewMesh = reloadedScene.CreatePreviewMesh();

        var actualDimensions = new Vector3(origWidth * scale, targetHeightMeters, origDepth * scale);
        var collider = new SceneBox(
            new SceneVector(0f, actualDimensions.Y * 0.5f, 0f),
            new SceneVector(actualDimensions.X, actualDimensions.Y, actualDimensions.Z));

        var manifest = new StagingAssetManifest
        {
            Id = id,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? Humanize(id) : displayName,
            Style = style,
            Detail = detail,
            TargetHeightMeters = targetHeightMeters,
            ActualDimensions = actualDimensions,
            TriangleCount = lod0Tris,
            Status = StagingAssetStatus.PendingReview,
            ReviewNotes = null,
            Collider = collider
        };

        manifest.Save(manifestPath);
        return new NormalizationResult(stagingDir, glbPath, manifestPath, manifest, previewMesh);
    }

    private static (Vector3 Min, Vector3 Max, int Lod0TriangleCount) ComputeLod0RestBounds(ImportedScene scene, DetailTier detail)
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

        ReadOnlySpan<AssetLodMesh> lodMeshes = detail == DetailTier.Weapon
            ? scene.ExtractWeaponDescriptor().LodMeshes.Span
            : scene.ExtractCharacterDescriptor().LodMeshes.Span;

        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        var lod0Tris = 0;

        for (var i = 0; i < lodMeshes.Length; i++)
        {
            ref readonly var entry = ref lodMeshes[i];
            if (entry.LodLevel != AssetLodLevel.Lod0)
                continue;

            lod0Tris += entry.TriangleCount;
            var mesh = meshes[entry.MeshIndex];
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
                var world = worldMatrices[entry.NodeIndex];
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

        return (min, max, lod0Tris);
    }

    private static byte[] WrapGlbSceneRootTransform(byte[] sourceGlb, Vector3 translation, float uniformScale)
    {
        if (MathF.Abs(uniformScale - 1f) <= 1e-5f && translation.LengthSquared() <= 1e-10f)
            return sourceGlb;

        var data = sourceGlb.AsSpan();
        var jsonChunkLen = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(12, 4));
        var jsonOffset = 20;
        var binChunkHeaderOffset = jsonOffset + jsonChunkLen;
        var binChunkLen = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(binChunkHeaderOffset, 4));
        var binData = data.Slice(binChunkHeaderOffset + 8, binChunkLen);

        using var doc = JsonDocument.Parse(sourceGlb.AsMemory(jsonOffset, jsonChunkLen));
        var root = doc.RootElement;

        if (!root.TryGetProperty("scenes", out var scenesProp) || scenesProp.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("nodes", out var nodesProp) || nodesProp.ValueKind != JsonValueKind.Array)
        {
            return sourceGlb;
        }

        var activeSceneIndex = root.TryGetProperty("scene", out var sceneIndexProp) && sceneIndexProp.TryGetInt32(out var sIdx)
            ? sIdx
            : 0;

        var existingRootNodes = new List<int>();
        if ((uint)activeSceneIndex < (uint)scenesProp.GetArrayLength())
        {
            var activeScene = scenesProp[activeSceneIndex];
            if (activeScene.TryGetProperty("nodes", out var rootNodesProp) && rootNodesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var n in rootNodesProp.EnumerateArray())
                    existingRootNodes.Add(n.GetInt32());
            }
        }

        if (existingRootNodes.Count == 0)
            return sourceGlb;

        var newRootNodeIndex = nodesProp.GetArrayLength();

        using var jsonStream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(jsonStream))
        {
            writer.WriteStartObject();

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.NameEquals("nodes"))
                {
                    writer.WriteStartArray("nodes");
                    foreach (var node in nodesProp.EnumerateArray())
                        node.WriteTo(writer);

                    writer.WriteStartObject();
                    writer.WriteString("name", "SmokeNormalizedRoot");
                    writer.WriteStartArray("translation");
                    writer.WriteNumberValue(translation.X);
                    writer.WriteNumberValue(translation.Y);
                    writer.WriteNumberValue(translation.Z);
                    writer.WriteEndArray();
                    writer.WriteStartArray("scale");
                    writer.WriteNumberValue(uniformScale);
                    writer.WriteNumberValue(uniformScale);
                    writer.WriteNumberValue(uniformScale);
                    writer.WriteEndArray();
                    writer.WriteStartArray("children");
                    foreach (var childIdx in existingRootNodes)
                        writer.WriteNumberValue(childIdx);
                    writer.WriteEndArray();
                    writer.WriteEndObject();

                    writer.WriteEndArray();
                }
                else if (prop.NameEquals("scenes"))
                {
                    writer.WriteStartArray("scenes");
                    var sceneIdx = 0;
                    foreach (var sceneObj in scenesProp.EnumerateArray())
                    {
                        if (sceneIdx == activeSceneIndex && sceneObj.ValueKind == JsonValueKind.Object)
                        {
                            writer.WriteStartObject();
                            foreach (var sp in sceneObj.EnumerateObject())
                            {
                                if (sp.NameEquals("nodes"))
                                {
                                    writer.WriteStartArray("nodes");
                                    writer.WriteNumberValue(newRootNodeIndex);
                                    writer.WriteEndArray();
                                }
                                else
                                {
                                    sp.WriteTo(writer);
                                }
                            }
                            writer.WriteEndObject();
                        }
                        else
                        {
                            sceneObj.WriteTo(writer);
                        }
                        sceneIdx++;
                    }
                    writer.WriteEndArray();
                }
                else
                {
                    prop.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        var jsonBytes = jsonStream.ToArray();
        var paddedJsonLen = (jsonBytes.Length + 3) & ~3;
        var paddedBinLen = (binChunkLen + 3) & ~3;
        var totalLen = 12 + 8 + paddedJsonLen + 8 + paddedBinLen;

        var result = new byte[totalLen];
        var span = result.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span[..4], GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), (uint)totalLen);

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), (uint)paddedJsonLen);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), JsonChunkType);
        jsonBytes.CopyTo(span.Slice(20, jsonBytes.Length));
        span.Slice(20 + jsonBytes.Length, paddedJsonLen - jsonBytes.Length).Fill(0x20);

        var outBinOffset = 20 + paddedJsonLen;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(outBinOffset, 4), (uint)paddedBinLen);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(outBinOffset + 4, 4), BinaryChunkType);
        binData.CopyTo(span.Slice(outBinOffset + 8, binChunkLen));

        return result;
    }

    private static bool HasStructuredHierarchy(ImportedScene scene)
    {
        if (scene.Skins.Length > 0 || scene.Animations.Length > 0)
            return true;

        var nodes = scene.Nodes.Span;
        var meshes = scene.Meshes.Span;
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            if (node.Name.StartsWith("Bone_", StringComparison.OrdinalIgnoreCase) ||
                node.Name.StartsWith("Socket_", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (node.MeshIndex is not int meshIndex)
                continue;

            var meshName = meshes[meshIndex].Name;
            if (AssetExtractionHelpers.IsColliderName(node.Name, meshName))
                return true;

            var (_, _, hasExplicitSuffix) = AssetExtractionHelpers.ParseLodName(node.Name, meshName);
            if (hasExplicitSuffix)
                return true;
        }

        return false;
    }

    private static string Humanize(string id)
    {
        var clean = id.Replace('-', ' ').Replace('_', ' ');
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(clean);
    }
}
