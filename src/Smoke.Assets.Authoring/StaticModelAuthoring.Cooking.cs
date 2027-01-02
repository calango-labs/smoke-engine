using System.Numerics;

namespace Smoke.Assets;

public static partial class StaticModelAuthoring
{
    /// <summary>Adds simplified meshes for distant views. A model with authored <c>_LOD1</c> or <c>_LOD2</c> meshes keeps them and is returned as is.</summary>
    /// <remarks>A level that would not have fewer triangles than the one before it is left out.</remarks>
    /// <param name="model">The model to simplify.</param>
    /// <param name="targets">One or two levels, with decreasing screen sizes and triangle ratios.</param>
    public static StaticModelAsset AddLods(StaticModelAsset model, params ReadOnlySpan<LodTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(model);
        ValidateLods(targets);
        if (model.Lod1Mesh is not null || model.Lod2Mesh is not null)
            return model;

        var triangles = model.Mesh.Indices.Length / 3;
        var ratios = new float[targets.Length];
        for (var index = 0; index < ratios.Length; index++)
            ratios[index] = targets[index].TriangleRatio;
        var levels = MeshSimplifier.GenerateLodChain(model.Mesh, ratios);
        for (var index = 0; index < ratios.Length; index++)
        {
            var level = levels[index];
            if (level.OutputTriangleCount >= triangles)
                continue;
            triangles = level.OutputTriangleCount;
            model = model.Lod1Mesh is null
                ? model with { Lod1Mesh = level.Mesh, Lod1ScreenSize = targets[index].ScreenSize }
                : model with { Lod2Mesh = level.Mesh, Lod2ScreenSize = targets[index].ScreenSize };
        }
        return model;
    }

    internal static void ValidateLods(ReadOnlySpan<LodTarget> targets)
    {
        if (targets.Length is 0 or > 2)
            throw new ArgumentException("A static model has one or two levels of detail.", nameof(targets));
        for (var index = 0; index < targets.Length; index++)
        {
            var (size, ratio) = targets[index];
            if (!(ratio > 0f && ratio < (index == 0 ? 1f : targets[index - 1].TriangleRatio)))
                throw new ArgumentException("Level of detail ratios must decrease and stay between 0 and 1.", nameof(targets));
            if (!(size > 0f && (index == 0 ? size <= 1f : size < targets[index - 1].ScreenSize)))
                throw new ArgumentException("Each level of detail needs a smaller screen size than the one before it, above 0 and at most 1.", nameof(targets));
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
