using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Builds ultra-low-poly cross-quad billboard impostor meshes and distance-banded GPU instance ranges
/// for open-world 5 km vegetation rendering with <see cref="MaterialShaderPreset.FoliageWind"/>.
/// </summary>
public static class FoliageImpostorBuilder
{
    /// <summary>
    /// Creates a 2-plane crossed quad (4 triangles, 8 vertices) grounded at <c>Y = 0</c> for distant tree/shrub impostors.
    /// </summary>
    public static MeshData CreateCrossQuadImpostor(
        string name,
        float widthMeters,
        float heightMeters,
        Vector3 canopyTint,
        MaterialShaderPreset preset = MaterialShaderPreset.FoliageWind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!float.IsFinite(widthMeters) || widthMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(widthMeters));
        if (!float.IsFinite(heightMeters) || heightMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(heightMeters));

        var hw = widthMeters * 0.5f;
        var r = Math.Clamp(canopyTint.X, 0f, 1f);
        var g = Math.Clamp(canopyTint.Y, 0f, 1f);
        var b = Math.Clamp(canopyTint.Z, 0f, 1f);
        var rBase = r * 0.72f;
        var gBase = g * 0.72f;
        var bBase = b * 0.72f;

        MeshVertex[] vertices =
        [
            // Plane A (XY)
            new(-hw, 0f, 0f, rBase, gBase, bBase, 0f, 0.35f, 0.936f, 0f, 1f),
            new( hw, 0f, 0f, rBase, gBase, bBase, 0f, 0.35f, 0.936f, 1f, 1f),
            new( hw, heightMeters, 0f, r, g, b, 0f, 0.35f, 0.936f, 1f, 0f),
            new(-hw, heightMeters, 0f, r, g, b, 0f, 0.35f, 0.936f, 0f, 0f),
            // Plane B (ZY, rotated 90 degrees)
            new(0f, 0f, -hw, rBase, gBase, bBase, 0.936f, 0.35f, 0f, 0f, 1f),
            new(0f, 0f,  hw, rBase, gBase, bBase, 0.936f, 0.35f, 0f, 1f, 1f),
            new(0f, heightMeters,  hw, r, g, b, 0.936f, 0.35f, 0f, 1f, 0f),
            new(0f, heightMeters, -hw, r, g, b, 0.936f, 0.35f, 0f, 0f, 0f)
        ];

        uint[] indices =
        [
            0, 1, 2, 0, 2, 3,
            4, 5, 6, 4, 6, 7
        ];

        var material = new MeshMaterial(name, 1f, 1f, 1f, 1f, 0f, 0.90f)
        {
            ShaderPreset = preset,
            DoubleSided = true
        };

        return MeshData.CreateFromOwnedArrays(name, vertices, indices, [new MeshPrimitive(0, 12, 0)], [material]);
    }

    /// <summary>
    /// Creates a textureless crown-silhouette impostor: <paramref name="planeCount"/> vertical planes crossed around the Y axis,
    /// each a triangle fan whose outline is a lobed dome narrowing to a stem at the ground. Without a cutout texture a plain
    /// quad reads as a solid board at distance; the outline carries the shape in geometry instead
    /// (<c>planeCount × outlineVertices</c> triangles). Vertex normals lean toward the sky so every plane lights like a canopy
    /// from both sides, and the base is darker than the crown.
    /// </summary>
    public static MeshData CreateCrownSilhouetteImpostor(
        string name,
        float widthMeters,
        float heightMeters,
        Vector3 crownColor,
        Vector3 baseColor,
        int planeCount = 3,
        int outlineVertices = 14,
        int seed = 17)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!float.IsFinite(widthMeters) || widthMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(widthMeters));
        if (!float.IsFinite(heightMeters) || heightMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(heightMeters));
        ArgumentOutOfRangeException.ThrowIfLessThan(planeCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(outlineVertices, 6);

        var perPlane = outlineVertices + 1;
        var vertices = new MeshVertex[planeCount * perPlane];
        var indices = new uint[planeCount * outlineVertices * 3];
        var random = new Random(seed);
        var halfWidth = widthMeters * 0.5f;
        // The fan centre sits in the crown so the outline stays star-shaped around it.
        var centreY = heightMeters * 0.55f;
        var radiusUp = heightMeters - centreY;
        var radiusDown = centreY;
        var vCursor = 0;
        var iCursor = 0;

        for (var plane = 0; plane < planeCount; plane++)
        {
            var yaw = plane * MathF.PI / planeCount + (random.NextSingle() - 0.5f) * 0.2f;
            var axis = new Vector3(MathF.Cos(yaw), 0f, MathF.Sin(yaw));
            var facing = new Vector3(-axis.Z, 0f, axis.X);
            var first = (uint)vCursor;

            vertices[vCursor++] = Vertex(new Vector3(0f, centreY, 0f), Vector3.Lerp(baseColor, crownColor, 0.55f), facing, 0f);
            for (var k = 0; k < outlineVertices; k++)
            {
                // Start at the ground and walk around; odd vertices are pulled in to cut lobes into the crown.
                var angle = -MathF.PI * 0.5f + k * MathF.Tau / outlineVertices;
                var sin = MathF.Sin(angle);
                var cos = MathF.Cos(angle);
                var lobe = k % 2 == 1 ? 0.70f + 0.15f * random.NextSingle() : 0.92f + 0.08f * random.NextSingle();
                // Below the centre the outline pinches toward a narrow stem where the shrub meets the ground.
                var pinch = sin < 0f ? float.Lerp(1f, 0.18f, sin * sin) : 1f;
                var x = cos * halfWidth * lobe * pinch;
                var y = centreY + sin * (sin >= 0f ? radiusUp : radiusDown) * (k == 0 ? 1f : lobe);
                var height01 = Math.Clamp(y / heightMeters, 0f, 1f);
                vertices[vCursor++] = Vertex(axis * x + new Vector3(0f, MathF.Max(y, 0f), 0f),
                    Vector3.Lerp(baseColor, crownColor, height01 * height01 * (3f - 2f * height01)),
                    facing, x / halfWidth);
            }

            for (var k = 0; k < outlineVertices; k++)
            {
                indices[iCursor++] = first;
                indices[iCursor++] = first + 1 + (uint)k;
                indices[iCursor++] = first + 1 + (uint)((k + 1) % outlineVertices);
            }
        }

        var material = new MeshMaterial(name, 1f, 1f, 1f, 1f, 0f, 0.90f)
        {
            ShaderPreset = MaterialShaderPreset.FoliageWind,
            DoubleSided = true,
            FoliageCard = true
        };

        return MeshData.CreateFromOwnedArrays(name, vertices, indices,
            [new MeshPrimitive(0, (uint)indices.Length, 0, HasVertexNormals: true)], [material]);

        static MeshVertex Vertex(Vector3 p, Vector3 c, Vector3 facing, float side)
        {
            // Mostly up, tilted outward along the plane and slightly toward its face, like a rounded crown.
            var normal = Vector3.Normalize(new Vector3(0f, 0.85f, 0f) + facing * 0.25f + new Vector3(-facing.Z, 0f, facing.X) * side * 0.35f);
            return new MeshVertex(p.X, p.Y, p.Z, c.X, c.Y, c.Z, normal.X, normal.Y, normal.Z);
        }
    }

    /// <summary>
    /// Writes near detailed and far impostor <see cref="ViewportMeshInstance"/> spans with non-overlapping
    /// <see cref="MeshDistanceRange"/> cutoffs without allocating.
    /// </summary>
    public static int BuildDistanceBandedInstances(
        ReadOnlySpan<ViewportMeshInstance> source,
        float lodSwitchMeters,
        float impostorMaxMeters,
        Span<ViewportMeshInstance> nearDetailedOut,
        Span<ViewportMeshInstance> farImpostorOut)
    {
        if (!float.IsFinite(lodSwitchMeters) || lodSwitchMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(lodSwitchMeters));
        if (!float.IsFinite(impostorMaxMeters) || impostorMaxMeters <= lodSwitchMeters)
            throw new ArgumentOutOfRangeException(nameof(impostorMaxMeters));

        var count = Math.Min(source.Length, Math.Min(nearDetailedOut.Length, farImpostorOut.Length));
        var nearRange = new MeshDistanceRange(0f, lodSwitchMeters);
        var farRange = new MeshDistanceRange(lodSwitchMeters, impostorMaxMeters);

        for (var i = 0; i < count; i++)
        {
            var inst = source[i];
            nearDetailedOut[i] = inst with { DrawDistance = nearRange, CastsShadow = true };
            farImpostorOut[i] = inst with { DrawDistance = farRange, CastsShadow = false };
        }
        return count;
    }
}
