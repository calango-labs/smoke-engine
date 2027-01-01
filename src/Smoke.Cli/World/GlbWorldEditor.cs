using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Core;
using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Cli.World;

public sealed record GlbGenerateReport(
    string Status,
    string Generator,
    string GeneratorVersion,
    int Seed,
    string IndexPath,
    string CourtyardPath,
    string RampwayPath,
    string GalleryPath,
    Dictionary<string, string> Sha256,
    string[] ControlIds)
{
    public string ToJson() => JsonSerializer.Serialize(this, WorldEditorJsonContext.Default.GlbGenerateReport);
}

public sealed record GlbEditOperation(
    string Op,
    string? SemanticId = null,
    string? Space = null,
    float[]? Position = null,
    float? RotationYDegrees = null,
    string? Key = null,
    string? StringValue = null,
    double? NumberValue = null,
    bool? BooleanValue = null,
    string? NewSemanticId = null,
    string? NewName = null,
    bool CopyMeshData = false,
    float[]? Size = null,
    string? Scope = null,
    float[]? BaseColor = null,
    float? Roughness = null,
    float? Metallic = null);

public sealed record GlbEditSpec(
    GlbEditOperation[] Operations,
    string? ExpectedBaseSha256 = null)
{
    public static GlbEditSpec Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var text = File.ReadAllText(path);
        return JsonSerializer.Deserialize(text, WorldEditorJsonContext.Default.GlbEditSpec)
            ?? throw new InvalidDataException("GLB edit specification is empty.");
    }
}

public sealed record GlbAppliedEdit(
    string Op,
    string SemanticId,
    string Details);

public sealed record GlbEditReport(
    string Status,
    string InputPath,
    string OutputPath,
    string BaseSha256,
    string OutputSha256,
    int TotalNodes,
    GlbAppliedEdit[] AppliedOperations)
{
    public string ToJson() => JsonSerializer.Serialize(this, WorldEditorJsonContext.Default.GlbEditReport);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(GlbGenerateReport))]
[JsonSerializable(typeof(GlbEditSpec))]
[JsonSerializable(typeof(GlbEditOperation))]
[JsonSerializable(typeof(GlbEditReport))]
[JsonSerializable(typeof(GlbAppliedEdit))]
internal sealed partial class WorldEditorJsonContext : JsonSerializerContext;

/// <summary>
/// Pure-C#, Native AOT-compatible GLB 2.0 world generator and semantic-ID editor.
/// Preserves GLB as the single source of truth without requiring Blender or Python.
/// </summary>
public static class GlbWorldEditor
{
    public const string GeneratorName = "Smoke.WorldTool.GlbWorldEditor";
    public const string GeneratorVersion = "1.0.0";

    /// <summary>Generates the synthetic 3-region GLB reference world (courtyard, rampway, gallery + world_index.glb).</summary>
    public static GlbGenerateReport GenerateReferenceWorld(string outputDirectory, int seed = 1337)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        var outDir = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outDir);

        var courtyardPath = Path.Combine(outDir, "courtyard.glb");
        var rampwayPath = Path.Combine(outDir, "rampway.glb");
        var galleryPath = Path.Combine(outDir, "gallery.glb");
        var indexPath = Path.Combine(outDir, "world_index.glb");

        GlbSceneWriter.Write(courtyardPath, BuildCourtyardSpec(seed));
        GlbSceneWriter.Write(rampwayPath, BuildRampwaySpec());
        GlbSceneWriter.Write(galleryPath, BuildGallerySpec());
        GlbSceneWriter.Write(indexPath, BuildWorldIndexSpec(seed));

        var hashes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["world_index.glb"] = ComputeSha256File(indexPath),
            ["courtyard.glb"] = ComputeSha256File(courtyardPath),
            ["rampway.glb"] = ComputeSha256File(rampwayPath),
            ["gallery.glb"] = ComputeSha256File(galleryPath)
        };

        return new GlbGenerateReport(
            Status: "ok",
            Generator: GeneratorName,
            GeneratorVersion: GeneratorVersion,
            Seed: seed,
            IndexPath: indexPath,
            CourtyardPath: courtyardPath,
            RampwayPath: rampwayPath,
            GalleryPath: galleryPath,
            Sha256: hashes,
            ControlIds:
            [
                "courtyard.spawn",
                "courtyard.gate",
                "courtyard.pillar_a",
                "courtyard.pillar_b",
                "courtyard.dome_statue",
                "rampway.barrier",
                "rampway.upper_landing",
                "gallery.door",
                "gallery.exit"
            ]);
    }

    /// <summary>
    /// Applies structured semantic-ID-targeted edits to a real GLB file and writes a new revision atomically,
    /// leaving the source GLB untouched.
    /// </summary>
    public static GlbEditReport EditGlb(string inputPath, string outputPath, GlbEditSpec spec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(spec);

        var inAbs = Path.GetFullPath(inputPath);
        var outAbs = Path.GetFullPath(outputPath);
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (pathComparer.Equals(inAbs, outAbs))
            throw new ArgumentException("IMMUTABLE_SOURCE: Output GLB path must differ from input GLB path.", nameof(outputPath));
        if (!File.Exists(inAbs))
            throw new FileNotFoundException("Input GLB file does not exist.", inAbs);

        var baseSha = ComputeSha256File(inAbs);
        if (!string.IsNullOrWhiteSpace(spec.ExpectedBaseSha256) &&
            !string.Equals(spec.ExpectedBaseSha256, baseSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"BASE_VERSION_MISMATCH: expected {spec.ExpectedBaseSha256}, actual {baseSha}.");
        }

        var sourceBytes = File.ReadAllBytes(inAbs);
        var imported = GlbMeshImporter.LoadScene(sourceBytes, Path.GetFileNameWithoutExtension(inAbs), allowEmptyMeshes: true);

        // Convert ImportedScene into mutable working lists preserving hierarchy, transforms, meshes, materials, images, textures, extras
        var nodes = new List<MutableNode>(imported.Nodes.Length);
        foreach (var n in imported.Nodes.Span)
        {
            Matrix4x4.Decompose(n.LocalTransform, out var scale, out var rot, out var pos);
            if (rot.LengthSquared() < 1e-12f) rot = Quaternion.Identity;
            else rot = Quaternion.Normalize(rot);
            nodes.Add(new MutableNode
            {
                Name = n.Name,
                ParentIndex = n.ParentIndex,
                MeshIndex = n.MeshIndex,
                Position = pos,
                Rotation = rot,
                Scale = scale,
                Extras = [.. n.Extras.ToArray()]
            });
        }

        // GlbMeshImporter prepends PreviewDefault at material index 0; preserve all materials/meshes cleanly
        var materials = imported.Materials.ToArray().ToList();
        var images = imported.Images.ToArray().ToList();
        var textures = imported.Textures.ToArray().ToList();
        var meshes = new List<GlbSceneMeshSpec>(imported.Meshes.Length);
        foreach (var m in imported.Meshes.Span)
            meshes.Add(new GlbSceneMeshSpec(m.Name, m.Vertices.ToArray(), m.Indices.ToArray(), m.Primitives.ToArray()));

        var applied = new List<GlbAppliedEdit>();

        foreach (var op in spec.Operations ?? [])
        {
            var kind = op.Op?.ToLowerInvariant() ?? string.Empty;
            switch (kind)
            {
                case "move":
                {
                    var idx = FindUniqueBySemanticId(nodes, op.SemanticId);
                    var node = nodes[idx];
                    var space = string.IsNullOrWhiteSpace(op.Space) ? "world" : op.Space.ToLowerInvariant();
                    var beforeWorld = ComputeWorldMatrix(nodes, idx).Translation;
                    if (op.Position is { Length: 3 } pos)
                    {
                        var targetPos = new Vector3(pos[0], pos[1], pos[2]);
                        if (space == "world" && node.ParentIndex is int parentIdx)
                        {
                            var parentWorld = ComputeWorldMatrix(nodes, parentIdx);
                            if (!Matrix4x4.Invert(parentWorld, out var invParent))
                                throw new InvalidOperationException($"Cannot invert parent transform for '{op.SemanticId}'.");
                            node.Position = Vector3.Transform(targetPos, invParent);
                        }
                        else
                        {
                            node.Position = targetPos;
                        }
                    }
                    if (op.RotationYDegrees is float rotY)
                        node.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, rotY * (MathF.PI / 180f));

                    var afterWorld = ComputeWorldMatrix(nodes, idx).Translation;
                    applied.Add(new GlbAppliedEdit("move", op.SemanticId!,
                        $"space={space}, before=({beforeWorld.X:F2},{beforeWorld.Y:F2},{beforeWorld.Z:F2}), after=({afterWorld.X:F2},{afterWorld.Y:F2},{afterWorld.Z:F2})"));
                    break;
                }

                case "set_extra":
                {
                    var idx = FindUniqueBySemanticId(nodes, op.SemanticId);
                    if (string.IsNullOrWhiteSpace(op.Key))
                        throw new ArgumentException("set_extra requires 'key'.");
                    ImportedExtraProperty prop;
                    if (op.StringValue is not null)
                        prop = ImportedExtraProperty.FromString(op.Key, op.StringValue);
                    else if (op.BooleanValue is bool bv)
                        prop = ImportedExtraProperty.FromBoolean(op.Key, bv);
                    else if (op.NumberValue is double nv)
                        prop = ImportedExtraProperty.FromNumber(op.Key, nv);
                    else
                        throw new ArgumentException("set_extra requires stringValue, booleanValue, or numberValue.");

                    SetOrReplaceExtra(nodes[idx].Extras, prop);
                    applied.Add(new GlbAppliedEdit("set_extra", op.SemanticId!, $"key={op.Key}"));
                    break;
                }

                case "duplicate":
                {
                    var srcIdx = FindUniqueBySemanticId(nodes, op.SemanticId);
                    if (string.IsNullOrWhiteSpace(op.NewSemanticId))
                        throw new ArgumentException("duplicate requires 'newSemanticId'.");
                    EnsureSemanticIdAvailable(nodes, op.NewSemanticId);

                    var src = nodes[srcIdx];
                    var meshIdx = src.MeshIndex;
                    if (op.CopyMeshData && meshIdx is int mIdx)
                    {
                        var m = meshes[mIdx];
                        meshIdx = meshes.Count;
                        meshes.Add(new GlbSceneMeshSpec($"{m.Name}_Copy", [.. m.Vertices], [.. m.Indices], [.. m.Primitives]));
                    }

                    var dupExtras = new List<ImportedExtraProperty>(src.Extras);
                    SetOrReplaceExtra(dupExtras, ImportedExtraProperty.FromString("semanticId", op.NewSemanticId));
                    var dupPos = op.Position is { Length: 3 } p ? new Vector3(p[0], p[1], p[2]) : src.Position;

                    nodes.Add(new MutableNode
                    {
                        Name = string.IsNullOrWhiteSpace(op.NewName) ? $"{src.Name}_Copy" : op.NewName,
                        ParentIndex = src.ParentIndex,
                        MeshIndex = meshIdx,
                        Position = dupPos,
                        Rotation = src.Rotation,
                        Scale = src.Scale,
                        Extras = dupExtras
                    });
                    applied.Add(new GlbAppliedEdit("duplicate", op.NewSemanticId, $"from={op.SemanticId}"));
                    break;
                }

                case "add_box":
                {
                    if (string.IsNullOrWhiteSpace(op.SemanticId))
                        throw new ArgumentException("add_box requires 'semanticId'.");
                    EnsureSemanticIdAvailable(nodes, op.SemanticId);

                    var size = op.Size is { Length: 3 } s ? new Vector3(s[0], s[1], s[2]) : Vector3.One;
                    var pos = op.Position is { Length: 3 } p ? new Vector3(p[0], p[1], p[2]) : Vector3.Zero;
                    var matIdx = (uint)materials.Count;
                    materials.Add(new MeshMaterial($"Mat_{op.SemanticId}", 0.7f, 0.7f, 0.7f, 1f, 0.1f, 0.7f));
                    var meshIdx = meshes.Count;
                    meshes.Add(CreateBoxMesh($"Mesh_{op.SemanticId}", size, matIdx));

                    nodes.Add(new MutableNode
                    {
                        Name = string.IsNullOrWhiteSpace(op.NewName) ? op.SemanticId : op.NewName,
                        ParentIndex = null,
                        MeshIndex = meshIdx,
                        Position = pos,
                        Rotation = Quaternion.Identity,
                        Scale = Vector3.One,
                        Extras =
                        [
                            ImportedExtraProperty.FromString("semanticId", op.SemanticId),
                            ImportedExtraProperty.FromString("role", "prop"),
                            ImportedExtraProperty.FromBoolean("collision", false)
                        ]
                    });
                    applied.Add(new GlbAppliedEdit("add_box", op.SemanticId, $"size=({size.X:F2},{size.Y:F2},{size.Z:F2})"));
                    break;
                }

                case "remove":
                {
                    var idx = FindUniqueBySemanticId(nodes, op.SemanticId);
                    // Re-parent any direct children to the removed node's parent before deleting
                    var removedParent = nodes[idx].ParentIndex;
                    for (var i = 0; i < nodes.Count; i++)
                    {
                        if (nodes[i].ParentIndex == idx)
                            nodes[i].ParentIndex = removedParent;
                    }
                    nodes.RemoveAt(idx);
                    for (var i = 0; i < nodes.Count; i++)
                    {
                        if (nodes[i].ParentIndex is int p && p > idx)
                            nodes[i].ParentIndex = p - 1;
                    }
                    applied.Add(new GlbAppliedEdit("remove", op.SemanticId!, "removed"));
                    break;
                }

                case "edit_material":
                {
                    var idx = FindUniqueBySemanticId(nodes, op.SemanticId);
                    var node = nodes[idx];
                    if (node.MeshIndex is not int mIdx)
                        throw new InvalidOperationException($"NO_MATERIAL: Node '{op.SemanticId}' has no mesh.");

                    var mesh = meshes[mIdx];
                    if (mesh.Primitives.Length == 0)
                        throw new InvalidOperationException($"NO_MATERIAL: Mesh '{mesh.Name}' has no primitives.");

                    var srcMatIdx = (int)mesh.Primitives[0].MaterialIndex;
                    if ((uint)srcMatIdx >= (uint)materials.Count)
                        throw new InvalidOperationException($"NO_MATERIAL: Invalid material index {srcMatIdx}.");

                    var scope = string.IsNullOrWhiteSpace(op.Scope) ? "instance" : op.Scope.ToLowerInvariant();
                    var baseMat = materials[srcMatIdx];
                    var updatedMat = baseMat with
                    {
                        Red = op.BaseColor is { Length: >= 3 } c ? c[0] : baseMat.Red,
                        Green = op.BaseColor is { Length: >= 3 } c2 ? c2[1] : baseMat.Green,
                        Blue = op.BaseColor is { Length: >= 3 } c3 ? c3[2] : baseMat.Blue,
                        Alpha = op.BaseColor is { Length: >= 4 } c4 ? c4[3] : baseMat.Alpha,
                        Roughness = op.Roughness ?? baseMat.Roughness,
                        Metallic = op.Metallic ?? baseMat.Metallic
                    };

                    if (scope == "instance")
                    {
                        var newMatIdx = (uint)materials.Count;
                        updatedMat = updatedMat with { Name = $"{baseMat.Name}_Override_{op.SemanticId}" };
                        materials.Add(updatedMat);

                        // Clone mesh locally for this node so other instances sharing the original mesh remain untouched!
                        var clonedPrims = mesh.Primitives.ToArray();
                        clonedPrims[0] = clonedPrims[0] with { MaterialIndex = newMatIdx };
                        var newMeshIdx = meshes.Count;
                        meshes.Add(new GlbSceneMeshSpec($"{mesh.Name}_Override_{op.SemanticId}", [.. mesh.Vertices], [.. mesh.Indices], clonedPrims));
                        node.MeshIndex = newMeshIdx;
                    }
                    else
                    {
                        materials[srcMatIdx] = updatedMat;
                    }

                    applied.Add(new GlbAppliedEdit("edit_material", op.SemanticId!, $"scope={scope}, material={updatedMat.Name}"));
                    break;
                }

                default:
                    throw new ArgumentException($"UNSUPPORTED_OP: Unknown edit operation '{op.Op}'.");
            }
        }

        // Encode and write atomically so a failed write never corrupts output
        var outNodes = new GlbSceneNodeSpec[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            outNodes[i] = new GlbSceneNodeSpec(
                n.Name,
                n.ParentIndex,
                n.MeshIndex,
                n.Position,
                n.Rotation,
                n.Scale,
                Extras: n.Extras.Count > 0 ? [.. n.Extras] : null);
        }

        var outSpec = new GlbSceneSpec(
            imported.Name,
            outNodes,
            [.. meshes],
            [.. materials],
            images.Count > 0 ? [.. images] : null,
            textures.Count > 0 ? [.. textures] : null);

        var glbBytes = GlbSceneWriter.Encode(outSpec);
        var outDir = Path.GetDirectoryName(outAbs)!;
        Directory.CreateDirectory(outDir);
        var tmpPath = Path.Combine(outDir, $".glb-edit-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tmpPath, glbBytes);
            File.Move(tmpPath, outAbs, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
                File.Delete(tmpPath);
        }

        return new GlbEditReport(
            Status: "ok",
            InputPath: inAbs,
            OutputPath: outAbs,
            BaseSha256: baseSha,
            OutputSha256: ComputeSha256File(outAbs),
            TotalNodes: outNodes.Length,
            AppliedOperations: [.. applied]);
    }

    private sealed class MutableNode
    {
        public required string Name;
        public int? ParentIndex;
        public int? MeshIndex;
        public Vector3 Position;
        public Quaternion Rotation;
        public Vector3 Scale;
        public required List<ImportedExtraProperty> Extras;
    }

    private static int FindUniqueBySemanticId(List<MutableNode> nodes, string? semanticId)
    {
        if (string.IsNullOrWhiteSpace(semanticId))
            throw new ArgumentException("SELECTION_INVALID: semanticId must be non-empty.");
        var match = -1;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (TryGetExtraString(nodes[i].Extras, "semanticId", out var id) &&
                string.Equals(id, semanticId, StringComparison.Ordinal))
            {
                if (match >= 0)
                    throw new InvalidOperationException($"SELECTION_AMBIGUOUS: Multiple nodes share semanticId '{semanticId}'.");
                match = i;
            }
        }
        if (match < 0)
            throw new KeyNotFoundException($"SELECTION_NOT_FOUND: No node with semanticId '{semanticId}'.");
        return match;
    }

    private static void EnsureSemanticIdAvailable(List<MutableNode> nodes, string semanticId)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            if (TryGetExtraString(nodes[i].Extras, "semanticId", out var id) &&
                string.Equals(id, semanticId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"DUPLICATE_TARGET_ID: semanticId '{semanticId}' already exists.");
            }
        }
    }

    private static bool TryGetExtraString(List<ImportedExtraProperty> extras, string key, out string value)
    {
        for (var i = 0; i < extras.Count; i++)
        {
            if (extras[i].Kind == ImportedExtraValueKind.String &&
                string.Equals(extras[i].Key, key, StringComparison.Ordinal) &&
                extras[i].StringValue is { } s)
            {
                value = s;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private static void SetOrReplaceExtra(List<ImportedExtraProperty> extras, ImportedExtraProperty prop)
    {
        for (var i = 0; i < extras.Count; i++)
        {
            if (string.Equals(extras[i].Key, prop.Key, StringComparison.Ordinal))
            {
                extras[i] = prop;
                return;
            }
        }
        extras.Add(prop);
    }

    private static Matrix4x4 ComputeWorldMatrix(List<MutableNode> nodes, int index)
    {
        var n = nodes[index];
        var local = Matrix4x4.CreateScale(n.Scale) * Matrix4x4.CreateFromQuaternion(n.Rotation) * Matrix4x4.CreateTranslation(n.Position);
        return n.ParentIndex is int p ? local * ComputeWorldMatrix(nodes, p) : local;
    }

    private static string ComputeSha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    // --- Reference World Builders (3 regions + index GLB) ---

    private static GlbSceneSpec BuildWorldIndexSpec(int seed) => new(
        "ReferenceWorldIndex",
        [
            new("WorldRoot", Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "world.root"),
                ImportedExtraProperty.FromString("role", "world_index"),
                ImportedExtraProperty.FromNumber("seed", seed),
                ImportedExtraProperty.FromString("generator", GeneratorName),
                ImportedExtraProperty.FromString("generatorVersion", GeneratorVersion)
            ]),
            new("Region_Courtyard", ParentIndex: 0, Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "region.courtyard"),
                ImportedExtraProperty.FromString("role", "region_ref"),
                ImportedExtraProperty.FromString("regionId", "courtyard"),
                ImportedExtraProperty.FromString("sourceFile", "courtyard.glb"),
                ImportedExtraProperty.FromVector3("boundsMin", new Vector3(-9f, -1f, -10f)),
                ImportedExtraProperty.FromVector3("boundsMax", new Vector3(9f, 7f, 10f))
            ]),
            new("Region_Rampway", ParentIndex: 0, Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "region.rampway"),
                ImportedExtraProperty.FromString("role", "region_ref"),
                ImportedExtraProperty.FromString("regionId", "rampway"),
                ImportedExtraProperty.FromString("sourceFile", "rampway.glb"),
                ImportedExtraProperty.FromVector3("boundsMin", new Vector3(-9f, -1f, -30f)),
                ImportedExtraProperty.FromVector3("boundsMax", new Vector3(9f, 8f, -10f))
            ]),
            new("Region_Gallery", ParentIndex: 0, Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "region.gallery"),
                ImportedExtraProperty.FromString("role", "region_ref"),
                ImportedExtraProperty.FromString("regionId", "gallery"),
                ImportedExtraProperty.FromString("sourceFile", "gallery.glb"),
                ImportedExtraProperty.FromVector3("boundsMin", new Vector3(-9f, 1.5f, -50f)),
                ImportedExtraProperty.FromVector3("boundsMax", new Vector3(9f, 10f, -30f))
            ])
        ],
        [],
        []);

    private static GlbSceneSpec BuildCourtyardSpec(int seed)
    {
        var checkerPng = CreateTinyPng(8, 8, (180, 190, 200, 255), (120, 130, 145, 255));
        var images = new ImportedImage[]
        {
            new("StoneAlbedo", ImportedImageFormat.Png, checkerPng),
            new("StoneAlbedoDuplicate", ImportedImageFormat.Png, checkerPng.ToArray())
        };
        var textures = new MeshTexture[] { new(0, default), new(1, default) };
        var materials = new MeshMaterial[]
        {
            new("FloorStone", 0.72f, 0.74f, 0.78f, 1f, 0.05f, 0.85f) { BaseColorTextureIndex = 0 },
            new("WallConcrete", 0.45f, 0.48f, 0.52f, 1f, 0.05f, 0.90f),
            new("PillarTrim", 0.80f, 0.68f, 0.42f, 1f, 0.25f, 0.55f) { BaseColorTextureIndex = 0 },
            new("GateMetal", 0.85f, 0.28f, 0.20f, 1f, 0.65f, 0.35f),
            new("DomeMarble", 0.88f, 0.86f, 0.82f, 1f, 0.10f, 0.40f) { BaseColorTextureIndex = 1 }
        };

        var meshes = new[]
        {
            CreateBoxMesh("CourtyardFloorMesh", new Vector3(16f, 1f, 20f), 0),
            CreateBoxMesh("DividerWallMesh", new Vector3(1.2f, 3.0f, 11.0f), 1),
            CreateSharedPillarMesh(materialIndex: 2),
            CreateBoxMesh("GateMesh", new Vector3(5.6f, 3.0f, 0.8f), 3),
            CreateBoxMesh("HazardBoxMesh", new Vector3(2.0f, 1.8f, 2.0f), 3),
            CreateUvSphereMesh("DomeStatueMesh", radius: 1.0f, latSegments: 20, lonSegments: 32, materialIndex: 4)
        };

        var rng = new Random(seed);
        var jitter = (float)(rng.NextDouble() - 0.5) * 0.01f;

        var nodes = new GlbSceneNodeSpec[]
        {
            new("CourtyardFloor", MeshIndex: 0, Translation: new Vector3(0f, -0.5f, 0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.floor"),
                ImportedExtraProperty.FromString("role", "walkable_surface"),
                ImportedExtraProperty.FromBoolean("navWalkable", true),
                ImportedExtraProperty.FromBoolean("collision", true)
            ]),
            new("DividerWall", MeshIndex: 1, Translation: new Vector3(-2.8f, 1.5f, -1.5f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.divider_wall"),
                ImportedExtraProperty.FromString("role", "obstacle"),
                ImportedExtraProperty.FromBoolean("collision", true)
            ]),
            new("EastWall", MeshIndex: 1, Translation: new Vector3(3.4f, 1.5f, -2.5f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.east_wall"),
                ImportedExtraProperty.FromString("role", "obstacle"),
                ImportedExtraProperty.FromBoolean("collision", true)
            ]),
            new("SpawnMarker", Translation: new Vector3(0f, 0f, 6.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.spawn"),
                ImportedExtraProperty.FromString("role", "spawn"),
                ImportedExtraProperty.FromString("region", "courtyard")
            ]),
            new("DirectGate", MeshIndex: 3, Translation: new Vector3(0.3f, 1.5f, -4.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.gate"),
                ImportedExtraProperty.FromString("role", "gate"),
                ImportedExtraProperty.FromString("interaction", "toggle"),
                ImportedExtraProperty.FromBoolean("collision", false),
                ImportedExtraProperty.FromBoolean("dynamicGate", true)
            ]),
            new("ConsoleMarker", Translation: new Vector3(2.0f, 0f, 2.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.console"),
                ImportedExtraProperty.FromString("role", "interaction"),
                ImportedExtraProperty.FromString("interaction", "open")
            ]),
            new("HazardZone", MeshIndex: 4, Translation: new Vector3(4.5f, 0.9f, 4.5f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.hazard"),
                ImportedExtraProperty.FromString("role", "exclusion_zone"),
                ImportedExtraProperty.FromBoolean("collision", true)
            ]),
            new("RigRoot", Translation: new Vector3(-6.0f, 0f, 5.0f),
                Rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.25f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.rig_root"),
                ImportedExtraProperty.FromString("role", "group")
            ]),
            new("RigPivot", ParentIndex: 7, Translation: new Vector3(0.5f, 0f, 0.25f), Scale: new Vector3(1.1f, 1.1f, 1.1f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.rig_pivot"),
                ImportedExtraProperty.FromString("role", "pivot")
            ]),
            new("PillarInstanceA", ParentIndex: 8, MeshIndex: 2, Translation: new Vector3(0.25f, 0f, 0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.pillar_a"),
                ImportedExtraProperty.FromString("role", "prop"),
                ImportedExtraProperty.FromBoolean("collision", false)
            ]),
            new("PillarInstanceB", MeshIndex: 2, Translation: new Vector3(6.2f + jitter, 0f, -6.5f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.pillar_b"),
                ImportedExtraProperty.FromString("role", "prop"),
                ImportedExtraProperty.FromBoolean("collision", false)
            ]),
            new("DomeStatue", MeshIndex: 5, Translation: new Vector3(6.0f, 1.0f, 0.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "courtyard.dome_statue"),
                ImportedExtraProperty.FromString("role", "decorative"),
                ImportedExtraProperty.FromBoolean("collision", false)
            ]),
            new("PortalToRampway", Translation: new Vector3(0f, 0f, -10.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "portal.courtyard_to_rampway"),
                ImportedExtraProperty.FromString("role", "portal"),
                ImportedExtraProperty.FromString("targetRegion", "rampway"),
                ImportedExtraProperty.FromString("targetPortal", "portal.rampway_from_courtyard")
            ])
        };

        return new GlbSceneSpec("CourtyardScene", nodes, meshes, materials, images, textures);
    }

    private static GlbSceneSpec BuildRampwaySpec()
    {
        var checkerPng = CreateTinyPng(8, 8, (180, 190, 200, 255), (120, 130, 145, 255));
        var images = new[] { new ImportedImage("StoneAlbedo", ImportedImageFormat.Png, checkerPng) };
        var textures = new[] { new MeshTexture(0, default) };
        var materials = new[]
        {
            new MeshMaterial("RampStone", 0.65f, 0.67f, 0.72f, 1f, 0.05f, 0.85f) { BaseColorTextureIndex = 0 },
            new MeshMaterial("PillarTrim", 0.80f, 0.68f, 0.42f, 1f, 0.25f, 0.55f) { BaseColorTextureIndex = 0 },
            new MeshMaterial("BarrierRed", 0.88f, 0.22f, 0.18f, 1f, 0.2f, 0.6f)
        };

        var meshes = new[]
        {
            CreateBoxMesh("LowerDeckMesh", new Vector3(14f, 1f, 8f), 0),
            CreateBoxMesh("UnderChamberMesh", new Vector3(8f, 1f, 12f), 0),
            CreateRampMesh("RampSlopeMesh", width: 6.0f, length: 6.0f, height: 3.0f, materialIndex: 0),
            CreateBoxMesh("UpperLandingMesh", new Vector3(14f, 0.6f, 6f), 0),
            CreateSharedPillarMesh(materialIndex: 1),
            CreateBoxMesh("RampBarrierMesh", new Vector3(6.4f, 2.4f, 1.0f), 2)
        };

        var nodes = new GlbSceneNodeSpec[]
        {
            new("RampLowerDeck", MeshIndex: 0, Translation: new Vector3(0f, -0.5f, -14.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "rampway.lower_deck"),
                ImportedExtraProperty.FromString("role", "walkable_surface"),
                ImportedExtraProperty.FromBoolean("navWalkable", true),
                ImportedExtraProperty.FromBoolean("collision", true)
            ]),
            new("RampUnderChamber", MeshIndex: 1, Translation: new Vector3(0f, -0.5f, -24.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "rampway.under_chamber"),
                ImportedExtraProperty.FromString("role", "walkable_surface"),
                ImportedExtraProperty.FromBoolean("navWalkable", true),
                ImportedExtraProperty.FromBoolean("collision", true)
            ]),
            new("RampSlope", MeshIndex: 2, Translation: new Vector3(0f, 0f, -18.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "rampway.slope"),
                ImportedExtraProperty.FromString("role", "walkable_surface"),
                ImportedExtraProperty.FromBoolean("navWalkable", true),
                ImportedExtraProperty.FromBoolean("collision", true)
            ]),
            new("RampUpperLanding", MeshIndex: 3, Translation: new Vector3(0f, 2.7f, -27.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "rampway.upper_deck"),
                ImportedExtraProperty.FromString("role", "walkable_surface"),
                ImportedExtraProperty.FromBoolean("navWalkable", true),
                ImportedExtraProperty.FromBoolean("collision", true)
            ]),
            new("RampSharedPillar", MeshIndex: 4, Translation: new Vector3(-5.5f, 0f, -14.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "rampway.pillar_shared"),
                ImportedExtraProperty.FromString("role", "prop"),
                ImportedExtraProperty.FromBoolean("collision", false)
            ]),
            new("RampBarrier", MeshIndex: 5, Translation: new Vector3(5.5f, 1.2f, -15.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "rampway.barrier"),
                ImportedExtraProperty.FromString("role", "obstacle"),
                ImportedExtraProperty.FromBoolean("collision", true)
            ]),
            new("RampUnderGoalCheck", Translation: new Vector3(0f, 0f, -27.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "rampway.under_goal"),
                ImportedExtraProperty.FromString("role", "waypoint")
            ]),
            new("RampUpperGoal", Translation: new Vector3(0f, 3.0f, -27.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "rampway.upper_landing"),
                ImportedExtraProperty.FromString("role", "objective")
            ]),
            new("PortalFromCourtyard", Translation: new Vector3(0f, 0f, -10.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "portal.rampway_from_courtyard"),
                ImportedExtraProperty.FromString("role", "portal"),
                ImportedExtraProperty.FromString("targetRegion", "courtyard"),
                ImportedExtraProperty.FromString("targetPortal", "portal.courtyard_to_rampway")
            ]),
            new("PortalToGallery", Translation: new Vector3(0f, 3.0f, -30.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "portal.rampway_to_gallery"),
                ImportedExtraProperty.FromString("role", "portal"),
                ImportedExtraProperty.FromString("targetRegion", "gallery"),
                ImportedExtraProperty.FromString("targetPortal", "portal.gallery_from_rampway")
            ])
        };

        return new GlbSceneSpec("RampwayScene", nodes, meshes, materials, images, textures);
    }

    private static GlbSceneSpec BuildGallerySpec()
    {
        var galleryPng = CreateTinyPng(8, 8, (60, 120, 175, 255), (45, 95, 145, 255));
        var images = new[] { new ImportedImage("GalleryTile", ImportedImageFormat.Png, galleryPng) };
        var textures = new[] { new MeshTexture(0, default) };
        var materials = new[]
        {
            new MeshMaterial("GalleryFloorMat", 0.55f, 0.65f, 0.78f, 1f, 0.1f, 0.65f) { BaseColorTextureIndex = 0 },
            new MeshMaterial("GalleryArchMat", 0.25f, 0.55f, 0.80f, 1f, 0.35f, 0.45f),
            new MeshMaterial("GalleryDoorMat", 0.90f, 0.65f, 0.15f, 1f, 0.5f, 0.4f)
        };

        var meshes = new[]
        {
            CreateBoxMesh("GalleryFloorMesh", new Vector3(16f, 0.6f, 20f), 0),
            CreateBoxMesh("GalleryArchMesh", new Vector3(2.4f, 4.2f, 1.2f), 1),
            CreateBoxMesh("GalleryDoorMesh", new Vector3(3.0f, 2.8f, 0.5f), 2)
        };

        var nodes = new GlbSceneNodeSpec[]
        {
            new("GalleryFloor", MeshIndex: 0, Translation: new Vector3(0f, 2.7f, -40.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "gallery.floor"),
                ImportedExtraProperty.FromString("role", "walkable_surface"),
                ImportedExtraProperty.FromBoolean("navWalkable", true),
                ImportedExtraProperty.FromBoolean("collision", true)
            ]),
            new("GalleryExclusiveArch", MeshIndex: 1, Translation: new Vector3(-5.0f, 5.1f, -40.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "gallery.arch"),
                ImportedExtraProperty.FromString("role", "prop"),
                ImportedExtraProperty.FromBoolean("collision", false)
            ]),
            new("GalleryLogicalDoor", MeshIndex: 2, Translation: new Vector3(4.5f, 4.4f, -38.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "gallery.door"),
                ImportedExtraProperty.FromString("role", "door"),
                ImportedExtraProperty.FromString("interaction", "open"),
                ImportedExtraProperty.FromBoolean("collision", false)
            ]),
            new("GalleryTerminal", Translation: new Vector3(2.5f, 3.0f, -42.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "gallery.terminal"),
                ImportedExtraProperty.FromString("role", "interaction"),
                ImportedExtraProperty.FromString("interaction", "activate")
            ]),
            new("GalleryExitObjective", Translation: new Vector3(0f, 3.0f, -46.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "gallery.exit"),
                ImportedExtraProperty.FromString("role", "objective"),
                ImportedExtraProperty.FromString("interaction", "complete")
            ]),
            new("PortalFromRampway", Translation: new Vector3(0f, 3.0f, -30.0f), Extras:
            [
                ImportedExtraProperty.FromString("semanticId", "portal.gallery_from_rampway"),
                ImportedExtraProperty.FromString("role", "portal"),
                ImportedExtraProperty.FromString("targetRegion", "rampway"),
                ImportedExtraProperty.FromString("targetPortal", "portal.rampway_to_gallery")
            ])
        };

        return new GlbSceneSpec("GalleryScene", nodes, meshes, materials, images, textures);
    }

    private static GlbSceneMeshSpec CreateSharedPillarMesh(uint materialIndex) =>
        CreateBoxMesh("SharedPillarMesh", new Vector3(0.8f, 3.2f, 0.8f), materialIndex, new Vector3(0.15f, 1.6f, 0f));

    private static GlbSceneMeshSpec CreateBoxMesh(string name, Vector3 size, uint materialIndex, Vector3 centerOffset = default)
    {
        var hx = size.X * 0.5f;
        var hy = size.Y * 0.5f;
        var hz = size.Z * 0.5f;
        var c = centerOffset;
        var vertices = new MeshVertex[24];
        var indices = new uint[36];

        void AddFace(int faceIndex, Vector3 n, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3)
        {
            var v = faceIndex * 4;
            var i = faceIndex * 6;
            vertices[v + 0] = new MeshVertex(p0.X + c.X, p0.Y + c.Y, p0.Z + c.Z, 1, 1, 1, n.X, n.Y, n.Z, 0, 0);
            vertices[v + 1] = new MeshVertex(p1.X + c.X, p1.Y + c.Y, p1.Z + c.Z, 1, 1, 1, n.X, n.Y, n.Z, 1, 0);
            vertices[v + 2] = new MeshVertex(p2.X + c.X, p2.Y + c.Y, p2.Z + c.Z, 1, 1, 1, n.X, n.Y, n.Z, 1, 1);
            vertices[v + 3] = new MeshVertex(p3.X + c.X, p3.Y + c.Y, p3.Z + c.Z, 1, 1, 1, n.X, n.Y, n.Z, 0, 1);
            indices[i + 0] = (uint)(v + 0); indices[i + 1] = (uint)(v + 1); indices[i + 2] = (uint)(v + 2);
            indices[i + 3] = (uint)(v + 0); indices[i + 4] = (uint)(v + 2); indices[i + 5] = (uint)(v + 3);
        }

        AddFace(0, Vector3.UnitY, new(-hx, hy, hz), new(hx, hy, hz), new(hx, hy, -hz), new(-hx, hy, -hz));
        AddFace(1, -Vector3.UnitY, new(-hx, -hy, -hz), new(hx, -hy, -hz), new(hx, -hy, hz), new(-hx, -hy, hz));
        AddFace(2, Vector3.UnitZ, new(-hx, -hy, hz), new(hx, -hy, hz), new(hx, hy, hz), new(-hx, hy, hz));
        AddFace(3, -Vector3.UnitZ, new(hx, -hy, -hz), new(-hx, -hy, -hz), new(-hx, hy, -hz), new(hx, hy, -hz));
        AddFace(4, Vector3.UnitX, new(hx, -hy, hz), new(hx, -hy, -hz), new(hx, hy, -hz), new(hx, hy, hz));
        AddFace(5, -Vector3.UnitX, new(-hx, -hy, -hz), new(-hx, -hy, hz), new(-hx, hy, hz), new(-hx, hy, -hz));
        return new GlbSceneMeshSpec(name, vertices, indices, [new MeshPrimitive(0, (uint)indices.Length, materialIndex)]);
    }

    private static GlbSceneMeshSpec CreateRampMesh(string name, float width, float length, float height, uint materialIndex)
    {
        var hw = width * 0.5f;
        var normal = Vector3.Normalize(new Vector3(0f, length, height));
        var vertices = new MeshVertex[]
        {
            new(-hw, 0f, 0f, 1, 1, 1, normal.X, normal.Y, normal.Z, 0, 0),
            new(hw, 0f, 0f, 1, 1, 1, normal.X, normal.Y, normal.Z, 1, 0),
            new(hw, height, -length, 1, 1, 1, normal.X, normal.Y, normal.Z, 1, 1),
            new(-hw, height, -length, 1, 1, 1, normal.X, normal.Y, normal.Z, 0, 1),
            new(hw, 0f, -length, 1, 1, 1, 0, 0, -1, 0, 0),
            new(-hw, 0f, -length, 1, 1, 1, 0, 0, -1, 1, 0),
            new(-hw, height, -length, 1, 1, 1, 0, 0, -1, 1, 1),
            new(hw, height, -length, 1, 1, 1, 0, 0, -1, 0, 1)
        };
        uint[] indices = [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7];
        return new GlbSceneMeshSpec(name, vertices, indices, [new MeshPrimitive(0, (uint)indices.Length, materialIndex)]);
    }

    private static GlbSceneMeshSpec CreateUvSphereMesh(string name, float radius, int latSegments, int lonSegments, uint materialIndex)
    {
        var vertices = new List<MeshVertex>((latSegments + 1) * (lonSegments + 1));
        var indices = new List<uint>(latSegments * lonSegments * 6);
        for (var lat = 0; lat <= latSegments; lat++)
        {
            var v = (float)lat / latSegments;
            var theta = v * MathF.PI;
            var sinTheta = MathF.Sin(theta);
            var cosTheta = MathF.Cos(theta);
            for (var lon = 0; lon <= lonSegments; lon++)
            {
                var u = (float)lon / lonSegments;
                var phi = u * MathF.Tau;
                var nx = MathF.Cos(phi) * sinTheta;
                var ny = cosTheta;
                var nz = MathF.Sin(phi) * sinTheta;
                vertices.Add(new MeshVertex(nx * radius, ny * radius, nz * radius, 1, 1, 1, nx, ny, nz, u, v));
            }
        }
        var stride = lonSegments + 1;
        for (var lat = 0; lat < latSegments; lat++)
        {
            for (var lon = 0; lon < lonSegments; lon++)
            {
                var a = (uint)(lat * stride + lon);
                var b = (uint)((lat + 1) * stride + lon);
                var c = (uint)((lat + 1) * stride + lon + 1);
                var d = (uint)(lat * stride + lon + 1);
                indices.Add(a); indices.Add(b); indices.Add(d);
                indices.Add(b); indices.Add(c); indices.Add(d);
            }
        }
        return new GlbSceneMeshSpec(name, [.. vertices], [.. indices], [new MeshPrimitive(0, (uint)indices.Count, materialIndex)]);
    }

    private static byte[] CreateTinyPng(
        int width, int height,
        (byte R, byte G, byte B, byte A) colorA,
        (byte R, byte G, byte B, byte A) colorB)
    {
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WritePngChunk(ms, "IHDR", ihdr);

        var raw = new byte[height * (1 + width * 4)];
        for (var y = 0; y < height; y++)
        {
            var row = y * (1 + width * 4);
            raw[row] = 0;
            for (var x = 0; x < width; x++)
            {
                var c = ((x + y) & 1) == 0 ? colorA : colorB;
                var o = row + 1 + x * 4;
                raw[o + 0] = c.R; raw[o + 1] = c.G; raw[o + 2] = c.B; raw[o + 3] = c.A;
            }
        }
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(raw);
        WritePngChunk(ms, "IDAT", compressed.ToArray());
        WritePngChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream output, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        var crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, typeBytes);
        crc = UpdateCrc(crc, data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc ^ 0xFFFFFFFFu);
        output.Write(len);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            crc ^= bytes[i];
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return crc;
    }
}
