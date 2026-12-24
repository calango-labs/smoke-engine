using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Hosting;

/// <summary>Describes a renderable mesh representation with an instance scale and optional textures.</summary>
public readonly struct MeshVisual
{
    public MeshData Mesh { get; }
    public Vector3 Scale { get; }
    public ReadOnlyMemory<RgbaTextureImage> Images { get; }
    public ReadOnlyMemory<MeshTexture> Textures { get; }

    public MeshVisual(
        MeshData mesh,
        Vector3? scale = null,
        ReadOnlyMemory<RgbaTextureImage> images = default,
        ReadOnlyMemory<MeshTexture> textures = default)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        var resolvedScale = scale ?? Vector3.One;
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(resolvedScale, nameof(scale));

        Mesh = mesh;
        Scale = resolvedScale;
        Images = images;
        Textures = textures;
    }
}

/// <summary>Creates reusable primitive visuals backed by shared unit meshes.</summary>
public static class Primitives
{
    private static readonly MeshData UnitBoxMesh = PrimitiveMeshBuilder.CreateBox();
    private static readonly MeshData UnitSphereMesh = PrimitiveMeshBuilder.CreateSphere();

    public static MeshVisual Cube() => new(UnitBoxMesh, Vector3.One);

    public static MeshVisual Cube(float size)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(size);
        return new(UnitBoxMesh, new Vector3(size));
    }

    public static MeshVisual Box(Vector3 size) => new(UnitBoxMesh, size);

    public static MeshVisual Sphere(float radius = 0.5f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radius);
        return new(UnitSphereMesh, new Vector3(radius * 2f));
    }
}
