using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using System.Buffers.Binary;
using System.Numerics;
using Xunit;
using static Smoke.Graphics.Vulkan.VulkanViewportRenderer;

namespace Smoke.Platform.Tests;

public sealed class CustomMaterialShaderTests
{
    private static byte[] CreateMinimalSpirvHeader(int extraWords = 0)
    {
        var bytes = new byte[MaterialShaderDescription.MinSpirvByteLength + extraWords * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, MaterialShaderDescription.SpirvMagic);
        return bytes;
    }

    [Fact]
    public void MaterialShaderDescriptionValidatesSpirvHeaderAndAlignment()
    {
        var valid = new MaterialShaderDescription
        {
            Name = "CustomWater",
            FragmentSpirv = CreateMinimalSpirvHeader(),
            ReadsOpaqueScene = true,
            ModifiesVertexPosition = true
        };
        valid.Validate();

        var withVertex = valid with { VertexSpirv = CreateMinimalSpirvHeader(1) };
        withVertex.Validate();

        Assert.Throws<ArgumentException>(() => (new MaterialShaderDescription()).Validate());
        Assert.Throws<ArgumentException>(() => (new MaterialShaderDescription { Name = " " , FragmentSpirv = CreateMinimalSpirvHeader() }).Validate());
        Assert.Throws<ArgumentException>(() => (new MaterialShaderDescription { FragmentSpirv = new byte[12] }).Validate());
        Assert.Throws<ArgumentException>(() => (new MaterialShaderDescription { FragmentSpirv = new byte[21] }).Validate());

        var badMagic = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(badMagic, 0xDEADBEEFu);
        Assert.Throws<ArgumentException>(() => (new MaterialShaderDescription { FragmentSpirv = badMagic }).Validate());
        Assert.Throws<ArgumentException>(() => (valid with { VertexSpirv = badMagic }).Validate());
    }

    [Fact]
    public void MeshMaterialValidatesCustomParamsAndForcesFullShaderWhenCustomShaderSet()
    {
        MeshVertex[] vertices =
        [
            new(0, 0, 0, 1, 1, 1),
            new(1, 0, 0, 1, 1, 1),
            new(0, 1, 0, 1, 1, 1)
        ];
        uint[] indices = [0, 1, 2];
        MeshPrimitive[] primitives = [new(0, 3, 0)];

        var validMat = MeshMaterial.PreviewDefault with
        {
            CustomShader = new MaterialShaderHandle(7),
            CustomParams0 = new Vector4(1, 2, 3, 4),
            CustomParams3 = new Vector4(-1, 0.5f, 0, 10)
        };
        var mesh = new MeshData("Custom", vertices, indices, primitives, [validMat]);
        Assert.Equal(new Vector4(1, 2, 3, 4), mesh.Materials.Span[0].CustomParams0);
        Assert.Equal(new MaterialShaderHandle(7), mesh.Materials.Span[0].CustomShader);

        Assert.Equal(OpaqueShader.Full, ClassifyOpaqueShader([], primitives, [validMat]));
        Assert.Equal(OpaqueShader.Lean, ClassifyOpaqueShader([], primitives, [MeshMaterial.PreviewDefault]));

        var badMat = MeshMaterial.PreviewDefault with { CustomParams1 = new Vector4(float.NaN, 0, 0, 0) };
        Assert.Throws<ArgumentException>(() => new MeshData("Bad", vertices, indices, primitives, [badMat]));
        var badInf = MeshMaterial.PreviewDefault with { CustomParams2 = new Vector4(0, float.PositiveInfinity, 0, 0) };
        Assert.Throws<ArgumentException>(() => new MeshData("BadInf", vertices, indices, primitives, [badInf]));
    }

    [Fact]
    public void DepthPassConsumesSkippedDisplacedCommandsButNotBlendedPrimitives()
    {
        using var renderer = new VulkanViewportRenderer(0, 0);
        var handle = renderer.RegisterMaterialShader(new MaterialShaderDescription
        {
            FragmentSpirv = CreateMinimalSpirvHeader(),
            ModifiesVertexPosition = true
        });
        var opaque = MeshMaterial.PreviewDefault;
        var slot = 0;
        Assert.False(renderer.ShouldDrawDepth(opaque with { AlphaMode = MaterialAlphaMode.Blend }, ref slot));
        Assert.Equal(0, slot);
        Assert.False(renderer.ShouldDrawDepth(opaque with { CustomShader = handle }, ref slot));
        Assert.True(renderer.ShouldDrawDepth(opaque, ref slot));
        Assert.Equal(1, slot);
    }

    [Fact]
    public void VulkanRendererRegistersAndUnregistersCustomMaterialShadersWithoutDevice()
    {
        using var renderer = new VulkanViewportRenderer(0, 0);
        Assert.False(renderer.UnregisterMaterialShader(MaterialShaderHandle.Invalid));
        Assert.False(renderer.UnregisterMaterialShader(new MaterialShaderHandle(42)));

        var description = new MaterialShaderDescription
        {
            Name = "WaterSurface",
            FragmentSpirv = CreateMinimalSpirvHeader(),
            ReadsOpaqueScene = true,
            ModifiesVertexPosition = true
        };

        var first = renderer.RegisterMaterialShader(in description);
        var second = renderer.RegisterMaterialShader(in description);
        Assert.True(first.IsValid);
        Assert.True(second.IsValid);
        Assert.NotEqual(first, second);

        Assert.True(renderer.UnregisterMaterialShader(first));
        Assert.False(renderer.UnregisterMaterialShader(first));
        Assert.True(renderer.UnregisterMaterialShader(second));
    }
}
