using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Hosting;

/// <summary>Describes a renderable mesh representation with an instance scale and optional textures.</summary>
public readonly struct MeshVisual
{
    /// <summary>The geometry. Reuse the same instance across entities to draw them together.</summary>
    public MeshData Mesh { get; }
    /// <summary>The scale applied to the mesh on each axis.</summary>
    public Vector3 Scale { get; }
    /// <summary>The images referenced by <see cref="Textures"/>. Empty for an untextured mesh.</summary>
    public ReadOnlyMemory<RgbaTextureImage> Images { get; }
    /// <summary>The textures referenced by the mesh materials. Empty for an untextured mesh.</summary>
    public ReadOnlyMemory<MeshTexture> Textures { get; }

    /// <summary>Creates a visual from a mesh.</summary>
    /// <param name="mesh">The geometry to draw.</param>
    /// <param name="scale">A finite, positive scale on each axis. One when omitted.</param>
    /// <param name="images">The images referenced by <paramref name="textures"/>.</param>
    /// <param name="textures">The textures referenced by the mesh materials.</param>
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

    /// <summary>A cube with sides of 1 world unit, centered on the entity position.</summary>
    public static MeshVisual Cube() => new(UnitBoxMesh, Vector3.One);

    /// <summary>A cube with sides of <paramref name="size"/> world units, centered on the entity position.</summary>
    public static MeshVisual Cube(float size)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(size);
        return new(UnitBoxMesh, new Vector3(size));
    }

    /// <summary>A box centered on the entity position. <paramref name="size"/> is its full width, height and depth, not half extents.</summary>
    public static MeshVisual Box(Vector3 size) => new(UnitBoxMesh, size);

    /// <summary>A sphere of the given radius in world units, centered on the entity position.</summary>
    public static MeshVisual Sphere(float radius = 0.5f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radius);
        return new(UnitSphereMesh, new Vector3(radius * 2f));
    }
}
