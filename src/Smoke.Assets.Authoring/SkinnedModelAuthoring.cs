using Smoke.Animation;
using Smoke.Assets.Gltf;
using Smoke.Graphics.Abstractions;

namespace Smoke.Assets;

/// <summary>Imports skinned models from source files. Kept out of the runtime <c>Smoke.Assets</c> assembly.</summary>
public static class SkinnedModelAuthoring
{
    /// <summary>Loads the character in a GLB with its skeleton, textures, clips and named nodes.</summary>
    /// <remarks>
    /// Every mesh bound to the skin becomes part of the model, except <c>_LOD1</c> and <c>_LOD2</c> meshes. Meshes without a skin are ignored.
    /// </remarks>
    /// <param name="path">The GLB file.</param>
    /// <param name="boundsMargin">The space around the clips for IK, ragdolls and blends, in model units. See <see cref="SkinnedModelAsset.BoundsMargin"/>.</param>
    /// <param name="decoder">The image decoder. Reads PNG and JPEG when omitted.</param>
    /// <param name="lods">Simpler versions to generate for distant characters, from the largest screen size to the smallest. None when omitted.</param>
    /// <exception cref="InvalidDataException">The file has no skin or more than one, or is malformed.</exception>
    /// <exception cref="NotSupportedException">The skin has more than 256 joints, or a vertex set has more than four influences.</exception>
    public static SkinnedModelAsset LoadGlb(string path, float boundsMargin = 0.25f, IImageDecoder? decoder = null,
        ReadOnlySpan<SkinnedLodTarget> lods = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var scene = GlbMeshImporter.LoadScene(path);
        var skins = scene.Skins.Span;
        if (skins.IsEmpty)
            throw new InvalidDataException($"'{path}' has no skinned mesh. Load it with {nameof(StaticModelAuthoring)}.{nameof(StaticModelAuthoring.LoadGlb)}.");
        if (skins.Length > 1)
            throw new InvalidDataException(
                $"'{path}' has {skins.Length} skins ({string.Join(", ", skins.ToArray().Select(static s => s.Name))}). A model needs exactly one. Bind every mesh to the same armature.");

        var nodes = scene.Nodes.Span;
        var parts = new List<SkinnedMeshData>();
        for (var node = 0; node < nodes.Length; node++)
        {
            if (nodes[node].SkinIndex is null || nodes[node].MeshIndex is not int mesh ||
                AssetExtractionHelpers.ParseLodName(nodes[node].Name, scene.Meshes.Span[mesh].Name).LodLevel != AssetLodLevel.Lod0)
                continue;
            parts.Add(scene.CreateSkinnedMesh(node));
        }
        if (parts.Count == 0)
            throw new InvalidDataException($"'{path}' has only _LOD1 and _LOD2 skinned meshes. A model needs a full-detail mesh.");

        var clips = new AnimationClip[scene.Animations.Length];
        for (var clip = 0; clip < clips.Length; clip++)
            clips[clip] = scene.CreateAnimationClip(clip, 0);
        var world = AssetExtractionHelpers.ComputeWorldMatrices(nodes);
        var joints = AssetExtractionHelpers.BuildJointLookup(scene, 0);
        var sockets = new AssetSocketBinding[nodes.Length];
        for (var node = 0; node < nodes.Length; node++)
            sockets[node] = AssetExtractionHelpers.CreateSocketBinding(nodes[node].Name, node, nodes, world, joints);

        var merged = parts.Count == 1 ? parts[0] : SkinnedMeshMerge.Merge(parts, scene.Name);
        return new SkinnedModelAsset(
            lods.IsEmpty ? merged : SkinnedMeshSimplifier.AddLods(merged, lods),
            scene.CreateSkeleton(0),
            (decoder ?? SourceImageDecoder.Instance).DecodeAll(scene.Images.Span),
            scene.Textures.Span, clips, sockets, boundsMargin);
    }
}
