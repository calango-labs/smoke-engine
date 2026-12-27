using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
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
