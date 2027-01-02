using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Hosting;

/// <summary>A simpler mesh that replaces the one of a <see cref="MeshVisual"/> while it is small on screen.</summary>
/// <param name="Mesh">The geometry. It uses the same material slots and textures as the full mesh.</param>
/// <param name="ScreenSize">
/// The level is used below this size, in (0, 1]: the diameter of the sphere around the mesh bounds as a fraction of the view height.
/// It follows the field of view of the camera, so a scope brings the detail back.
/// </param>
public readonly record struct MeshLod(MeshData Mesh, float ScreenSize);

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

    /// <summary>
    /// Simpler meshes for distant entities, from the largest screen size to the smallest. Empty by default. Shadows use the level
    /// that the camera sees. Reuse the same memory across entities to draw them together.
    /// </summary>
    /// <exception cref="ArgumentException">A level has no mesh, other material slots or a screen size that does not decrease.</exception>
    public ReadOnlyMemory<MeshLod> Lods
    {
        get;
        init
        {
            var previous = 1f;
            for (int i = 0; i < value.Length; i++)
            {
                var (mesh, screenSize) = value.Span[i];
                if (mesh is null || mesh.Materials.Length != Mesh.Materials.Length)
                    throw new ArgumentException($"Level of detail {i} needs a mesh with the material slots of the full mesh.", nameof(Lods));
                if (!(screenSize > 0f && (i == 0 ? screenSize <= 1f : screenSize < previous)))
                    throw new ArgumentException("Level of detail screen sizes must decrease, above 0 and at most 1.", nameof(Lods));
                previous = screenSize;
            }
            field = value;
            LodDistances = default;
            LodBatchFactory = value.IsEmpty ? null : GameScene.CreateLodBatch;
        }
    }

    /// <summary>
    /// The camera distance in world units at which each of the <see cref="Lods"/> begins, instead of its
    /// <see cref="MeshLod.ScreenSize"/>. It applies to a vertical field of view of 60 degrees, whatever the scale of the entity, and
    /// follows the field of view as the screen size does. Empty by default. Set it after <see cref="Lods"/>, which clears it.
    /// Entities with other distances are drawn in another batch.
    /// </summary>
    /// <exception cref="ArgumentException">There is not one increasing, positive and finite distance per level.</exception>
    public ReadOnlyMemory<float> LodDistances
    {
        get;
        init
        {
            if (!value.IsEmpty && value.Length != Lods.Length)
                throw new ArgumentException($"Expected {Lods.Length} distances, one per level of detail, but got {value.Length}.", nameof(LodDistances));
            var previous = 0f;
            foreach (var distance in value.Span)
            {
                if (!float.IsFinite(distance) || distance <= previous)
                    throw new ArgumentException("Level of detail distances must be finite, positive and increasing.", nameof(LodDistances));
                previous = distance;
            }
            field = value;
        }
    }

    /// <summary>Whether the entity casts shadows. True by default.</summary>
    public bool CastsShadow { get; init; } = true;

    /// <summary>Null without <see cref="Lods"/>.</summary>
    internal GameScene.BatchFactory? LodBatchFactory { get; private init; }

    /// <summary>
    /// The distance in world units between the camera and the origin of the mesh at which its color and shadow stop being drawn.
    /// Zero, the default, draws it at any distance.
    /// </summary>
    public float MaxDrawDistance
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(value, nameof(MaxDrawDistance));
            field = value;
        }
    }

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
