using System.Numerics;

namespace Smoke.Assets;

public static partial class StaticModelAuthoring
{
    /// <summary>Adds simplified meshes for distant views. A model with authored <c>_LOD1</c> or <c>_LOD2</c> meshes keeps them and is returned as is.</summary>
    /// <remarks>A level that would not have fewer triangles than the one before it is left out.</remarks>
    /// <param name="model">The model to simplify.</param>
    /// <param name="triangleRatios">One or two decreasing shares of the full triangle count, each in (0, 1).</param>
    public static StaticModelAsset AddLods(StaticModelAsset model, params ReadOnlySpan<float> triangleRatios)
    {
        ArgumentNullException.ThrowIfNull(model);
        ValidateLodRatios(triangleRatios);
        if (model.Lod1Mesh is not null || model.Lod2Mesh is not null)
            return model;

        var triangles = model.Mesh.Indices.Length / 3;
        foreach (var level in MeshSimplifier.GenerateLodChain(model.Mesh, triangleRatios))
        {
            if (level.OutputTriangleCount >= triangles)
                continue;
            triangles = level.OutputTriangleCount;
            model = model.Lod1Mesh is null ? model with { Lod1Mesh = level.Mesh } : model with { Lod2Mesh = level.Mesh };
        }
        return model;
    }

    internal static void ValidateLodRatios(ReadOnlySpan<float> triangleRatios)
    {
        if (triangleRatios.Length is 0 or > 2)
            throw new ArgumentException("A static model has one or two levels of detail.", nameof(triangleRatios));
        for (var index = 0; index < triangleRatios.Length; index++)
        {
            if (!(triangleRatios[index] > 0f && triangleRatios[index] < (index == 0 ? 1f : triangleRatios[index - 1])))
                throw new ArgumentException("Level of detail ratios must decrease and stay between 0 and 1.", nameof(triangleRatios));
        }
    }

    /// <summary>Adds one box collider around the mesh. A model with authored <c>COL_*</c> boxes keeps them and is returned as is.</summary>
    public static StaticModelAsset AddBoxCollider(StaticModelAsset model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!model.Colliders.IsEmpty)
            return model;
        var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        foreach (ref readonly var vertex in model.Mesh.Vertices.Span)
        {
            var position = new Vector3(vertex.X, vertex.Y, vertex.Z);
            min = Vector3.Min(min, position);
            max = Vector3.Max(max, position);
        }
        return model with { Colliders = new StaticModelCollider[] { new((min + max) / 2f, max - min, Quaternion.Identity) } };
    }
}
