using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using System.Numerics;
using System.Runtime.CompilerServices;
using Xunit;
using static Smoke.Graphics.Vulkan.VulkanViewportRenderer;

namespace Smoke.Platform.Tests;

public sealed class ExtendedPbrMaterialProfileTests
{
    private static readonly MeshVertex[] TriangleVertices =
    [
        new(0, 0, 0, 1, 1, 1),
        new(1, 0, 0, 1, 1, 1),
        new(0, 1, 0, 1, 1, 1)
    ];

    private static readonly uint[] TriangleIndices = [0, 1, 2];
    private static readonly MeshPrimitive[] SinglePrimitive = [new(0, 3, 0)];

    [Fact]
    public void StandardPbrDefaultsAreZeroOverhead()
    {
        var mat = MeshMaterial.PreviewDefault;
        Assert.Equal(MaterialProfileFeatures.None, mat.ActiveProfileFeatures);
        Assert.False(mat.HasExtendedPbrProfile);
        Assert.False(mat.IsTransmissive);
        Assert.False(mat.UsesTranslucentPass);
        Assert.Equal(0f, mat.ClearcoatStrength);
        Assert.Equal(ClearcoatProfile.DefaultRoughness, mat.ClearcoatRoughness);
        Assert.Equal(0f, mat.SubsurfaceStrength);
        Assert.Equal(SubsurfaceProfile.DefaultWrap, mat.SubsurfaceWrap);
        Assert.Equal(Vector3.One, mat.SubsurfaceColor);
        Assert.Equal(0f, mat.Transmission);
        Assert.Equal(TransmissionProfile.DefaultIor, mat.Ior);
        Assert.Equal(0f, mat.Thickness);
        Assert.Equal(Vector3.One, mat.AttenuationColor);

        var defaultClearcoat = new ClearcoatProfile();
        var defaultSubsurface = new SubsurfaceProfile();
        var defaultTransmission = new TransmissionProfile();
        defaultClearcoat.Validate();
        defaultSubsurface.Validate();
        defaultTransmission.Validate();
        Assert.False(defaultClearcoat.IsActive);
        Assert.False(defaultSubsurface.IsActive);
        Assert.False(defaultTransmission.IsActive);

        Assert.Equal(OpaqueShader.Lean, ClassifyOpaqueShader([], SinglePrimitive, [mat]));
        Assert.False(HasAnyTransmissiveMaterial(SinglePrimitive, [mat]));
    }

    [Fact]
    public void ProfilesApplyAndValidateParameters()
    {
        var clearcoat = new ClearcoatProfile(0.85f, 0.06f);
        var subsurface = new SubsurfaceProfile(0.6f, new Vector3(0.95f, 0.35f, 0.2f), 0.7f);
        var glass = new TransmissionProfile(0.92f, 1.52f, 0.08f, new Vector3(0.82f, 0.96f, 0.90f));

        Assert.True(clearcoat.IsActive);
        Assert.True(subsurface.IsActive);
        Assert.True(glass.IsActive);

        var carPaint = MeshMaterial.PreviewDefault.WithClearcoat(in clearcoat);
        Assert.Equal(MaterialProfileFeatures.Clearcoat, carPaint.ActiveProfileFeatures);
        Assert.True(carPaint.HasExtendedPbrProfile);
        Assert.False(carPaint.UsesTranslucentPass);
        Assert.Equal(0.85f, carPaint.ClearcoatStrength);
        Assert.Equal(0.06f, carPaint.ClearcoatRoughness);

        var skin = MeshMaterial.PreviewDefault.WithSubsurface(in subsurface);
        Assert.Equal(MaterialProfileFeatures.Subsurface, skin.ActiveProfileFeatures);
        Assert.Equal(0.6f, skin.SubsurfaceStrength);
        Assert.Equal(new Vector3(0.95f, 0.35f, 0.2f), skin.SubsurfaceColor);
        Assert.Equal(0.7f, skin.SubsurfaceWrap);

        var window = MeshMaterial.PreviewDefault.WithTransmission(in glass);
        Assert.Equal(MaterialProfileFeatures.Transmission, window.ActiveProfileFeatures);
        Assert.True(window.IsTransmissive);
        Assert.True(window.UsesTranslucentPass);
        Assert.Equal(0.92f, window.Transmission);
        Assert.Equal(1.52f, window.Ior);
        Assert.Equal(0.08f, window.Thickness);
        Assert.Equal(new Vector3(0.82f, 0.96f, 0.90f), window.AttenuationColor);

        var combined = carPaint.WithSubsurface(in subsurface).WithTransmission(in glass) with { AnisotropyStrength = 0.4f };
        Assert.Equal(
            MaterialProfileFeatures.Clearcoat | MaterialProfileFeatures.Subsurface |
            MaterialProfileFeatures.Transmission | MaterialProfileFeatures.Anisotropy,
            combined.ActiveProfileFeatures);

        // Valid mesh construction succeeds for all profiles.
        _ = new MeshData("ExtendedProfiles", TriangleVertices, TriangleIndices, SinglePrimitive, [combined]);

        // Invalid profile values throw.
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClearcoatProfile(-0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClearcoatProfile(1.2f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClearcoatProfile(0.5f, float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SubsurfaceProfile(0.5f, new Vector3(1.5f, 0f, 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SubsurfaceProfile(0.5f, Vector3.One, -0.2f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TransmissionProfile(0.5f, ior: 0.9f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TransmissionProfile(0.5f, ior: 3.0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TransmissionProfile(0.5f, thickness: -0.01f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TransmissionProfile(0.5f, attenuationColor: new Vector3(0f, -0.1f, 1f)));

        // MeshData rejects invalid direct-init extended fields too.
        Assert.Throws<ArgumentException>(() => new MeshData("BadCC", TriangleVertices, TriangleIndices, SinglePrimitive,
            [MeshMaterial.PreviewDefault with { ClearcoatStrength = 1.5f }]));
        Assert.Throws<ArgumentException>(() => new MeshData("BadSSS", TriangleVertices, TriangleIndices, SinglePrimitive,
            [MeshMaterial.PreviewDefault with { SubsurfaceColor = new Vector3(float.NaN, 1f, 1f) }]));
        Assert.Throws<ArgumentException>(() => new MeshData("BadIor", TriangleVertices, TriangleIndices, SinglePrimitive,
            [MeshMaterial.PreviewDefault with { Ior = 0.5f }]));
        Assert.Throws<ArgumentException>(() => new MeshData("BadThickness", TriangleVertices, TriangleIndices, SinglePrimitive,
            [MeshMaterial.PreviewDefault with { Thickness = float.PositiveInfinity }]));
        Assert.Throws<ArgumentException>(() => new MeshData("BadAniso", TriangleVertices, TriangleIndices, SinglePrimitive,
            [MeshMaterial.PreviewDefault with { AnisotropyStrength = -1.5f }]));
    }

    [Fact]
    public void GpuPackingPreservesLayoutClampsValuesAndKeepsNonCustomStride()
    {
        // Every lane in MaterialUniforms and GpuBindlessMaterial is 16 bytes (std140/std430).
        Assert.Equal(0, Unsafe.SizeOf<GpuMaterialParams>() % 16);
        Assert.Equal(0, Unsafe.SizeOf<GpuBindlessMaterial>() % 16);
        // Non-custom materials fit in exactly 256 bytes (16 vec4s = 4x64B alignment), adding zero UBO stride overhead.
        Assert.Equal(256UL, MaterialStride(custom: false, alignment: 64));

        var raw = MeshMaterial.PreviewDefault with
        {
            ClearcoatStrength = 1.4f,
            ClearcoatRoughness = 0.01f, // below GPU minimum 0.04
            SubsurfaceStrength = 0.75f,
            SubsurfaceColor = new Vector3(1.5f, -0.2f, 0.4f),
            SubsurfaceWrap = 0.8f,
            Transmission = 0.9f,
            Ior = 3.2f,
            Thickness = -1f,
            AttenuationColor = new Vector3(0.5f, 1.2f, -0.1f),
            AnisotropyStrength = -2f
        };

        var ubo = PackMaterialParams(in raw);
        var bindless = PackBindlessMaterial(in raw, 10, 11, 12, 13, 14);

        var expectedExtended = new Vector4(0.75f, 1f, ClearcoatProfile.MinimumRoughness, -1f);
        var expectedSubsurface = new Vector4(1f, 0f, 0.4f, 0.8f);
        var expectedTransmission = new Vector4(0.5f, 1f, 0f, 0.9f);
        var expectedTransmissionParams = new Vector4(TransmissionProfile.MaximumIor, 0f, 0f, 0f);

        Assert.Equal(expectedExtended, ubo.ExtendedSurface);
        Assert.Equal(expectedSubsurface, ubo.SubsurfaceProfile);
        Assert.Equal(expectedTransmission, ubo.TransmissionProfile);
        Assert.Equal(expectedTransmissionParams, ubo.TransmissionParams);

        Assert.Equal(expectedExtended, bindless.ExtendedSurface);
        Assert.Equal(expectedSubsurface, bindless.SubsurfaceProfile);
        Assert.Equal(expectedTransmission, bindless.TransmissionProfile);
        Assert.Equal(expectedTransmissionParams, bindless.TransmissionParams);
        Assert.Equal(new TextureIndices(10, 11, 12, 13), bindless.Tex0);
        Assert.Equal(new TextureIndices(14, 0, 0, 0), bindless.Tex1);
    }

    [Fact]
    public void ClassifierAndDepthPassRouteExtendedProfilesCorrectly()
    {
        var standard = MeshMaterial.PreviewDefault;
        var clearcoat = standard.WithClearcoat(new ClearcoatProfile(0.5f, 0.08f));
        var subsurface = standard.WithSubsurface(new SubsurfaceProfile(0.4f, new Vector3(0.9f, 0.4f, 0.25f)));
        var customIor = standard with { Ior = 2.0f };
        var glass = standard.WithTransmission(new TransmissionProfile(0.95f, 1.5f, 0.05f, new Vector3(0.9f, 0.98f, 0.95f)));

        Assert.Equal(OpaqueShader.Lean, ClassifyOpaqueShader([], SinglePrimitive, [standard]));
        Assert.Equal(OpaqueShader.Full, ClassifyOpaqueShader([], SinglePrimitive, [clearcoat]));
        Assert.Equal(OpaqueShader.Full, ClassifyOpaqueShader([], SinglePrimitive, [subsurface]));
        Assert.Equal(OpaqueShader.Full, ClassifyOpaqueShader([], SinglePrimitive, [customIor]));

        // A mesh with one standard opaque primitive and one transmissive glass primitive keeps the opaque pass Lean
        // while flagging the mesh as transmissive so the renderer captures the opaque scene snapshot before the glass pass.
        MeshPrimitive[] mixedPrimitives = [new(0, 3, 0), new(0, 3, 1)];
        MeshMaterial[] mixedMaterials = [standard, glass];
        Assert.Equal(OpaqueShader.Lean, ClassifyOpaqueShader([], mixedPrimitives, mixedMaterials));
        Assert.True(HasAnyTransmissiveMaterial(mixedPrimitives, mixedMaterials));

        // Transmissive glass skips the opaque depth pre-pass without consuming an opaque indirect slot.
        using var renderer = new VulkanViewportRenderer(0, 0);
        var slot = 0;
        Assert.False(renderer.ShouldDrawDepth(in glass, ref slot));
        Assert.Equal(0, slot);
        Assert.True(renderer.ShouldDrawDepth(in clearcoat, ref slot));
        Assert.Equal(0, slot);
    }
}
