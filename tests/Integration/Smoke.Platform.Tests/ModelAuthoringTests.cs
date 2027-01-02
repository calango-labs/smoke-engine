using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Cli.World;
using Smoke.Graphics.Abstractions;
using Smoke.Platform.Tests.GlbWorld;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ModelAuthoringTests
{
    [Fact]
    public void GlbImportsOnColdCacheAndProjectsAlongsideCookedModels()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "triangle.glb");
            GlbWriter.Write(path, new MeshData("Triangle",
                [
                    new MeshVertex(0, 1, 0, 1, 1, 1, 0, 0, 1),
                    new MeshVertex(-1, -1, 0, 1, 1, 1, 0, 0, 1),
                    new MeshVertex(1, -1, 0, 1, 1, 1, 0, 0, 1)
                ], [0, 1, 2]));

            var asset = StaticModelAuthoring.LoadStaticModelCompressed(path, directory.FullName);
            Assert.Equal(3, asset.Mesh.Indices.Length);
            if (CookedAssetCache.IsEnabled)
            {
                var cached = Assert.Single(directory.GetFiles("*.smasset", SearchOption.AllDirectories));
                Assert.Equal(3, StaticModelAsset.Load(cached.FullName).Mesh.Indices.Length);
            }

            var cooked = Path.Combine(directory.FullName, "triangle.smasset");
            asset.WriteCookedPrecompressed(cooked);
            var scene = new SceneDocument(SceneDocument.CurrentVersion,
                [new ScenePlacement("Cooked") { Model = cooked }]);
            Assert.Equal(1, scene.Project().InstanceCount);
            Assert.Equal(1, SceneBatchProjection.Create(scene).InstanceCount);

            var mixed = scene with { Entities = [.. scene.Entities, new ScenePlacement("Source") { Model = path }] };
            Assert.Equal(2, mixed.Project(StaticModelAuthoring.Load).InstanceCount);
            Assert.Equal(2, SceneBatchProjection.Create(mixed, StaticModelAuthoring.Load).InstanceCount);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void UnlitAndHdrEmissiveExtensionsRoundTripThroughGlbWriterAndImporter()
    {
        var material = new MeshMaterial("BeaconLens", 1f, 1f, 1f, 1f, 0f, 0.5f)
        {
            ShaderPreset = MaterialShaderPreset.UnlitEmissive,
            EmissiveRed = 4.5f,
            EmissiveGreen = 2.25f,
            EmissiveBlue = 0.9f
        };
        var mesh = new MeshData("EmissiveTri",
            [
                new MeshVertex(0, 1, 0, 1, 1, 1, 0, 0, 1),
                new MeshVertex(-1, -1, 0, 1, 1, 1, 0, 0, 1),
                new MeshVertex(1, -1, 0, 1, 1, 1, 0, 0, 1)
            ],
            [0, 1, 2],
            [new MeshPrimitive(0, 3, 0)],
            [material]);

        var glb = GlbWriter.Encode(mesh);
        using (var jsonDoc = JsonDocument.Parse(ExtractJsonChunk(glb)))
        {
            var root = jsonDoc.RootElement;
            var used = root.GetProperty("extensionsUsed").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("KHR_materials_unlit", used);
            Assert.Contains("KHR_materials_emissive_strength", used);

            var matJson = root.GetProperty("materials")[0];
            Assert.Equal("unlit", matJson.GetProperty("extras").GetProperty("smokeShader").GetString());
            foreach (var channel in matJson.GetProperty("emissiveFactor").EnumerateArray())
                Assert.InRange(channel.GetSingle(), 0f, 1f);
            Assert.Equal(4.5f, matJson.GetProperty("extensions").GetProperty("KHR_materials_emissive_strength").GetProperty("emissiveStrength").GetSingle(), 4);
        }

        var loaded = GlbMeshImporter.Load(glb);
        var loadedMat = loaded.Materials.Span[(int)loaded.Primitives.Span[0].MaterialIndex];
        Assert.Equal(MaterialShaderPreset.UnlitEmissive, loadedMat.ShaderPreset);
        Assert.Equal(4.5f, loadedMat.EmissiveRed, 4);
        Assert.Equal(2.25f, loadedMat.EmissiveGreen, 4);
        Assert.Equal(0.9f, loadedMat.EmissiveBlue, 4);
    }

    [Theory]
    [InlineData(MaterialShaderPreset.StandardPbr)]
    [InlineData(MaterialShaderPreset.Water)]
    [InlineData(MaterialShaderPreset.FoliageWind)]
    [InlineData(MaterialShaderPreset.UnlitEmissive)]
    public void SceneWriterKeepsEveryMaterialFieldTheImporterReads(MaterialShaderPreset preset)
    {
        var material = CreateFullMaterial(preset);

        var imported = GlbMeshImporter.LoadScene(GlbSceneWriter.Encode(CreateTexturedScene(material)));

        Assert.Equal(material, ImportedMaterialOf(imported));
    }

    [Theory]
    [InlineData(MaterialAlphaMode.Mask, 0.25f)]
    [InlineData(MaterialAlphaMode.Blend, 0.5f)]
    public void SceneWriterKeepsTheAlphaMode(MaterialAlphaMode mode, float cutoff)
    {
        var material = CreateFullMaterial(MaterialShaderPreset.StandardPbr) with { AlphaMode = mode, AlphaCutoff = cutoff };

        var imported = GlbMeshImporter.LoadScene(GlbSceneWriter.Encode(CreateTexturedScene(material)));

        Assert.Equal(material, ImportedMaterialOf(imported));
    }

    [Fact]
    public void EditingAWorldKeepsItsMaterials()
    {
        var directory = Directory.CreateTempSubdirectory("smoke-world-edit-");
        try
        {
            var material = CreateFullMaterial(MaterialShaderPreset.FoliageWind);
            var source = Path.Combine(directory.FullName, "source.glb");
            var edited = Path.Combine(directory.FullName, "edited.glb");
            GlbSceneWriter.Write(source, CreateTexturedScene(material));

            GlbWorldEditor.EditGlb(source, edited, new GlbEditSpec([new GlbEditOperation("move", "panel", Position: [1f, 2f, 3f])]));
            Assert.Equal(material, ImportedMaterialOf(GlbMeshImporter.LoadScene(File.ReadAllBytes(edited))));

            var recolored = Path.Combine(directory.FullName, "recolored.glb");
            GlbWorldEditor.EditGlb(source, recolored, new GlbEditSpec([new GlbEditOperation("edit_material", "panel", Scope: "shared", Roughness: 0.875f)]));
            Assert.Equal(material with { Roughness = 0.875f }, ImportedMaterialOf(GlbMeshImporter.LoadScene(File.ReadAllBytes(recolored))));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>A material with every field the GLB importer reads away from its default.</summary>
    private static MeshMaterial CreateFullMaterial(MaterialShaderPreset preset) =>
        new("Full", 0.1f, 0.2f, 0.3f, 0.4f, 0.6f, 0.7f)
        {
            // The importer numbers textures in the order it reads the slots.
            BaseColorTextureIndex = 0,
            MetallicRoughnessTextureIndex = 1,
            NormalTextureIndex = 2,
            NormalScale = 0.75f,
            OcclusionTextureIndex = 3,
            OcclusionStrength = 0.35f,
            EmissiveTextureIndex = 4,
            EmissiveRed = 4f,
            EmissiveGreen = 2f,
            EmissiveBlue = 1f,
            AlphaMode = MaterialAlphaMode.Mask,
            AlphaCutoff = 0.25f,
            DoubleSided = true,
            ShaderPreset = preset,
            BreaksUpTiling = true,
            FoliageCard = true,
            FoliageColors = new FoliagePalette(new(0.1f, 0.2f, 0.3f), new(0.4f, 0.5f, 0.6f), new(0.7f, 0.8f, 0.9f), new(0.15f, 0.25f, 0.35f))
            {
                VertexShading = true
            },
            SubsurfaceStrength = 0.45f,
            SubsurfaceColor = new(0.9f, 0.35f, 0.25f),
            SubsurfaceWrap = 0.65f,
            AnisotropyStrength = -0.55f,
        };

    [Fact]
    public void ImagesCanFillALargeFileButNotOverlapToOutgrowIt()
    {
        static byte[] FakePng(int length)
        {
            var bytes = new byte[length];
            ((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]).CopyTo(bytes);
            return bytes;
        }

        var material = CreateFullMaterial(MaterialShaderPreset.StandardPbr);
        const int large = 28 * 1024 * 1024;
        var imported = GlbMeshImporter.LoadScene(GlbSceneWriter.Encode(CreateTexturedScene(material, FakePng(large))));
        Assert.Equal(5, imported.Images.Length);
        Assert.All(imported.Images.ToArray(), static image => Assert.Equal(large, image.Bytes.Length));

        var error = Assert.Throws<NotSupportedException>(() =>
            GlbMeshImporter.LoadScene(GlbSceneWriter.Encode(CreateTexturedScene(material, FakePng(33 * 1024 * 1024)))));
        Assert.Contains("Image 0", error.Message, StringComparison.Ordinal);

        // Each view now reaches over the images after it.
        var file = Encoding.Latin1.GetString(GlbSceneWriter.Encode(CreateTexturedScene(material, FakePng(1000))));
        for (var length = 5000; length > 1000; length -= 1000)
        {
            var at = file.IndexOf("\"byteLength\":1000", StringComparison.Ordinal);
            Assert.True(at > 0);
            file = file[..at] + $"\"byteLength\":{length}" + file[(at + 17)..];
        }
        var overlap = Assert.Throws<InvalidDataException>(() => GlbMeshImporter.LoadScene(Encoding.Latin1.GetBytes(file)));
        Assert.Contains("overlap", overlap.Message, StringComparison.Ordinal);
    }

    private static GlbSceneSpec CreateTexturedScene(MeshMaterial material, byte[]? png = null)
    {
        png ??= GlbReferenceWorldFactory.CreateTinyPng(4, 4, (180, 190, 200, 255), (120, 130, 145, 255));
        return new GlbSceneSpec("Scene",
            [new GlbSceneNodeSpec("Panel", MeshIndex: 0, Extras: [ImportedExtraProperty.FromString("semanticId", "panel")])],
            [new GlbSceneMeshSpec("Panel",
                [
                    new MeshVertex(0, 1, 0, 1, 1, 1, 0, 0, 1, 0.5f, 0),
                    new MeshVertex(-1, -1, 0, 1, 1, 1, 0, 0, 1, 0, 1),
                    new MeshVertex(1, -1, 0, 1, 1, 1, 0, 0, 1, 1, 1)
                ],
                [0, 1, 2], [new MeshPrimitive(0, 3, 0)])],
            [material],
            [.. Enumerable.Range(0, 5).Select(i => new ImportedImage($"Image {i}", ImportedImageFormat.Png, png))],
            [.. Enumerable.Range(0, 5).Select(static i => new MeshTexture(i, default))]);
    }

    private static MeshMaterial ImportedMaterialOf(ImportedScene scene) =>
        scene.Materials.Span[(int)scene.Meshes.Span[0].Primitives.Span[0].MaterialIndex];

    [Theory]
    [InlineData("\"anisotropyStrength\": 0.6", 0.6f)]
    [InlineData("\"anisotropyStrength\": 0.6, \"anisotropyRotation\": 1.5707964", -0.6f)]
    [InlineData("\"anisotropyStrength\": 0.6, \"anisotropyRotation\": 3.1415927", 0.6f)]
    [InlineData("\"anisotropyRotation\": 1", 0f)]
    public void StandardAnisotropyTurnsIntoAStrengthAlongTheTangent(string extension, float expected)
    {
        var material = ImportMinimalMaterial("\"extensions\": { \"KHR_materials_anisotropy\": { " + extension + " } }", "KHR_materials_anisotropy");
        Assert.Equal(expected, material.AnisotropyStrength, 5);
    }

    [Fact]
    public void StandardDiffuseTransmissionTurnsIntoSubsurface()
    {
        const string extension = "\"extensions\": { \"KHR_materials_diffuse_transmission\": " +
            "{ \"diffuseTransmissionFactor\": 0.4, \"diffuseTransmissionColorFactor\": [0.2, 0.6, 0.1] } }";
        var material = ImportMinimalMaterial(extension, "KHR_materials_diffuse_transmission");
        Assert.Equal((0.4f, new Vector3(0.2f, 0.6f, 0.1f), SubsurfaceProfile.DefaultWrap),
            (material.SubsurfaceStrength, material.SubsurfaceColor, material.SubsurfaceWrap));

        // The engine field replaces the whole profile.
        material = ImportMinimalMaterial(extension + ", \"extras\": { \"smokeSubsurface\": { \"strength\": 0.8, \"wrap\": 0.3 } }");
        Assert.Equal((0.8f, Vector3.One, 0.3f), (material.SubsurfaceStrength, material.SubsurfaceColor, material.SubsurfaceWrap));
    }

    [Theory]
    [InlineData("\"extensions\": { \"KHR_materials_anisotropy\": { \"anisotropyStrength\": 1.5 } }")]
    [InlineData("\"extensions\": { \"KHR_materials_diffuse_transmission\": { \"diffuseTransmissionColorFactor\": [1, 1] } }")]
    [InlineData("\"extras\": { \"smokeSubsurface\": 0.5 }")]
    [InlineData("\"extras\": { \"smokeSubsurface\": { \"strength\": -1 } }")]
    [InlineData("\"extras\": { \"smokeSubsurface\": { \"strength\": 1, \"wrap\": 2 } }")]
    public void InvalidSurfaceProfilesAreRejected(string material) =>
        Assert.Throws<InvalidDataException>(() => ImportMinimalMaterial(material));

    private static MeshMaterial ImportMinimalMaterial(string material, string? requiredExtension = null)
    {
        var mesh = GlbMeshImporter.Load(BuildMinimalTriangleGlb(
            requiredExtension is null ? "" : $"\"extensionsRequired\": [\"{requiredExtension}\"],", material));
        return mesh.Materials.Span[(int)mesh.Primitives.Span[0].MaterialIndex];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StandardKhrUnlitMaterialWithoutSmokeExtrasImportsAsUnlit(bool requireExtension)
    {
        var glb = BuildMinimalTriangleGlb(
            requireExtension ? "\"extensionsRequired\": [\"KHR_materials_unlit\"]," : "",
            "\"extensions\": { \"KHR_materials_unlit\": {} }");
        var loaded = GlbMeshImporter.Load(glb);
        Assert.Equal(MaterialShaderPreset.UnlitEmissive, loaded.Materials.Span[(int)loaded.Primitives.Span[0].MaterialIndex].ShaderPreset);
    }

    [Fact]
    public void InvalidEmissiveStrengthAndUnknownRequiredExtensionsFailExplicitly()
    {
        var negativeStrength = BuildMinimalTriangleGlb(
            "",
            "\"emissiveFactor\": [1, 1, 1], \"extensions\": { \"KHR_materials_emissive_strength\": { \"emissiveStrength\": -2.0 } }");
        Assert.Throws<InvalidDataException>(() => GlbMeshImporter.Load(negativeStrength));

        var unknownRequired = BuildMinimalTriangleGlb(
            "\"extensionsRequired\": [\"EXT_unknown_extension\"],",
            "\"name\": \"Plain\"");
        Assert.Throws<NotSupportedException>(() => GlbMeshImporter.Load(unknownRequired));
    }

    private static ReadOnlyMemory<byte> ExtractJsonChunk(byte[] glb)
    {
        var jsonLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12, 4));
        return glb.AsMemory(20, jsonLength);
    }

    private static byte[] BuildMinimalTriangleGlb(string rootPrefix, string materialBody)
    {
        var bin = new byte[3 * 12 + 3 * 2];
        // Positions: (0,0,0), (1,0,0), (0,1,0)
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(12, 4), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(28, 4), 1f);
        // Indices: 0, 1, 2
        BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(36, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(38, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(40, 2), 2);
        var binPad = (4 - (bin.Length & 3)) & 3;
        Array.Resize(ref bin, bin.Length + binPad);

        var json = $$"""
        {
          "asset": { "version": "2.0" },
          {{rootPrefix}}
          "scene": 0,
          "scenes": [{ "nodes": [0] }],
          "nodes": [{ "mesh": 0 }],
          "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1, "material": 0 }] }],
          "materials": [{ {{materialBody}} }],
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
            { "buffer": 0, "byteOffset": 36, "byteLength": 6 }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0, 0, 0], "max": [1, 1, 0] },
            { "bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR" }
          ]
        }
        """;
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var jsonPad = (4 - (jsonBytes.Length & 3)) & 3;
        Array.Resize(ref jsonBytes, jsonBytes.Length + jsonPad);
        for (var i = jsonBytes.Length - jsonPad; i < jsonBytes.Length; i++)
            jsonBytes[i] = (byte)' ';

        var total = 12 + 8 + jsonBytes.Length + 8 + bin.Length;
        var glb = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), 0x46546C67u);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12, 4), (uint)jsonBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16, 4), 0x4E4F534Au);
        jsonBytes.CopyTo(glb.AsSpan(20));
        var binChunkOffset = 20 + jsonBytes.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binChunkOffset, 4), (uint)bin.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binChunkOffset + 4, 4), 0x004E4942u);
        bin.CopyTo(glb.AsSpan(binChunkOffset + 8));
        return glb;
    }
}
