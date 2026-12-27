using Smoke.Assets.Gltf;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class LimbSwayTests
{
    [Fact]
    public void ImportKeepsTheHandednessSignAndCarriesTheLimbCode()
    {
        var path = WriteTriangle([LimbSway.MinimumCode, 64f + 32f * 10f + 7f, LimbSway.MaximumCode]);
        try
        {
            var vertices = GlbMeshImporter.LoadScene(path).Meshes.Span[0].Vertices.Span;
            Assert.Equal([-64f, -391f, -2015f], new[] { vertices[0].TW, vertices[1].TW, vertices[2].TW });
            Assert.Equal(1f, new Vector3(vertices[1].TX, vertices[1].TY, vertices[1].TZ).Length(), 3);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(63f)]
    [InlineData(64.5f)]
    [InlineData(2016f)]
    [InlineData(float.NaN)]
    public void ImportRejectsInvalidLimbCodes(float code)
    {
        var path = WriteTriangle([64f, code, 64f]);
        try
        {
            Assert.Throws<InvalidDataException>(() => GlbMeshImporter.LoadScene(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void EveryCodeSurvivesTheHalfPrecisionOfTheVertexBuffer()
    {
        for (var code = LimbSway.MinimumCode; code <= LimbSway.MaximumCode; code++)
            Assert.Equal(code, (float)(Half)code);
    }

    [Theory]
    [InlineData(0f, -391f, true)] // solid mesh
    [InlineData(391f, -0.5f, true)] // foliage card
    [InlineData(0f, -1f, false)] // plain tangent
    [InlineData(0f, -0.5f, false)] // foliage card without a limb
    [InlineData(100f, -9f, false)] // octahedral impostor, whose tangent is a position
    public void OnlyPlantsWithLimbsGetTheSwayMargin(float tangentZ, float tangentW, bool sways)
    {
        MeshVertex[] vertices =
        [
            new(0, 0, 0, 1, 1, 1, 0, 0, 1, 0, 0, 0, 0, tangentZ, tangentW),
            new(1, 0, 0, 1, 1, 1, 0, 0, 1, 0, 0, 0, 0, tangentZ, tangentW),
            new(0, 1, 0, 1, 1, 1, 0, 0, 1, 0, 0, 0, 0, tangentZ, tangentW)
        ];

        var bounds = VulkanViewportRenderer.GetMeshBounds(new MeshData("Limb", vertices, [0, 1, 2]));

        var margin = sways ? LimbSway.Reach : 0f;
        Assert.Equal(new Vector3(-margin), bounds.Min);
        Assert.Equal(new Vector3(1f + margin, 1f + margin, margin), bounds.Max);
    }

    [Theory]
    [InlineData(-391f, VulkanViewportRenderer.OpaqueShader.Lean)]
    [InlineData(391f, VulkanViewportRenderer.OpaqueShader.Lean)]
    [InlineData(-9f, VulkanViewportRenderer.OpaqueShader.Full)]
    public void SwayingBarkKeepsTheLeanShaderAndImpostorsDoNot(float tangentW, object expected)
    {
        MeshVertex[] vertices = [new(0, 0, 0, 1, 1, 1, 0, 0, 1, 0, 0, 1, 0, 0, tangentW)];

        var shader = VulkanViewportRenderer.ClassifyOpaqueShader(vertices, [new MeshPrimitive(0, 3, 0, true)],
            [new MeshMaterial("Bark", 1f, 1f, 1f, 1f, 0f, 0.9f)]);

        Assert.Equal(expected, shader);
    }

    private static string WriteTriangle(float[] codes)
    {
        float[] values =
        [
            0, 0, 0, 1, 0, 0, 0, 1, 0,
            0, 0, 1, 0, 0, 1, 0, 0, 1,
            1, 0, 0, -1, 1, 0, 0, -1, 1, 0, 0, -1,
            .. codes
        ];
        var binary = new byte[values.Length * sizeof(float)];
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(binary.AsSpan(i * sizeof(float)), values[i]);
        var json = $$"""
            {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"mesh":0}],"materials":[{"name":"Bark"}],
             "meshes":[{"name":"Bark","primitives":[{"attributes":{"POSITION":0,"NORMAL":1,"TANGENT":2,"_SMOKE_SWAY":3},"material":0}]}],
             "buffers":[{"byteLength":{{binary.Length}}}],
             "bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36},{"buffer":0,"byteOffset":36,"byteLength":36},
                            {"buffer":0,"byteOffset":72,"byteLength":48},{"buffer":0,"byteOffset":120,"byteLength":12}],
             "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]},
                          {"bufferView":1,"componentType":5126,"count":3,"type":"VEC3"},
                          {"bufferView":2,"componentType":5126,"count":3,"type":"VEC4"},
                          {"bufferView":3,"componentType":5126,"count":3,"type":"SCALAR"}]}
            """;
        var text = Encoding.UTF8.GetBytes(json);
        var padded = (text.Length + 3) & ~3;
        var path = Path.Combine(Path.GetTempPath(), $"smoke-limb-sway-{Guid.NewGuid():N}.glb");
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("glTF"u8);
        writer.Write(2);
        writer.Write(12 + 8 + padded + 8 + binary.Length);
        writer.Write(padded);
        writer.Write("JSON"u8);
        writer.Write(text);
        for (var i = text.Length; i < padded; i++)
            writer.Write((byte)' ');
        writer.Write(binary.Length);
        writer.Write("BIN\0"u8);
        writer.Write(binary);
        return path;
    }
}
