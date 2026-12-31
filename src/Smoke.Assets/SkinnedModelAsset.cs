using Smoke.Animation;
using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>A skinned model with its skeleton, clips and sockets. Immutable, so any number of characters and threads can share one.</summary>
public sealed class SkinnedModelAsset
{
    private const float BoundsSamplesPerSecond = 30f;

    private readonly RgbaTextureImage[] _images;
    private readonly MeshTexture[] _textures;
    private readonly AnimationClip[] _clips;
    private readonly AssetSocketBinding[] _sockets;

    /// <summary>Creates a model and measures <see cref="AnimatedBounds"/> over every clip.</summary>
    /// <param name="mesh">The mesh. Its joint indices follow <paramref name="skeleton"/>.</param>
    /// <param name="skeleton">The joint hierarchy.</param>
    /// <param name="images">The images referenced by <paramref name="textures"/>.</param>
    /// <param name="textures">The textures referenced by the mesh materials.</param>
    /// <param name="clips">The clips authored for <paramref name="skeleton"/>.</param>
    /// <param name="sockets">The named nodes that <see cref="GetSocket"/> can return.</param>
    /// <param name="boundsMargin">See <see cref="BoundsMargin"/>.</param>
    public SkinnedModelAsset(SkinnedMeshData mesh, Skeleton skeleton, ReadOnlySpan<RgbaTextureImage> images,
        ReadOnlySpan<MeshTexture> textures, ReadOnlySpan<AnimationClip> clips, ReadOnlySpan<AssetSocketBinding> sockets,
        float boundsMargin = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(boundsMargin);
        if (mesh.JointCount != skeleton.JointCount)
            throw new ArgumentException($"The mesh uses {mesh.JointCount} joints, but the skeleton has {skeleton.JointCount}.", nameof(mesh));
        foreach (var clip in clips)
        {
            ArgumentNullException.ThrowIfNull(clip, nameof(clips));
            if (clip.JointCount != skeleton.JointCount)
                throw new ArgumentException(
                    $"Clip '{clip.Name}' animates {clip.JointCount} joints, but model '{mesh.Mesh.Name}' has {skeleton.JointCount}. It belongs to another skeleton.",
                    nameof(clips));
        }

        Mesh = mesh;
        Skeleton = skeleton;
        _images = images.ToArray();
        _textures = textures.ToArray();
        _clips = clips.ToArray();
        _sockets = sockets.ToArray();
        BoundsMargin = boundsMargin;
        AnimatedBounds = MeasureBounds();
    }

    /// <summary>The mesh in its bind pose.</summary>
    public SkinnedMeshData Mesh { get; }
    /// <summary>The joint hierarchy shared by the mesh and clips.</summary>
    public Skeleton Skeleton { get; }
    /// <summary>The decoded images referenced by <see cref="Textures"/>.</summary>
    public ReadOnlyMemory<RgbaTextureImage> Images => _images;
    /// <summary>The textures referenced by the mesh materials.</summary>
    public ReadOnlyMemory<MeshTexture> Textures => _textures;
    /// <summary>Every clip of the model.</summary>
    public ReadOnlySpan<AnimationClip> Clips => _clips;

    /// <summary>
    /// The distance added to each side of <see cref="AnimatedBounds"/>, in model units. It covers poses that no clip contains,
    /// such as blends, IK and ragdolls. Raise it when code can move a limb farther than this outside the clips.
    /// </summary>
    public float BoundsMargin { get; }

    /// <summary>
    /// A model-space box around the bind pose and every clip, sampled 30 times per second, plus <see cref="BoundsMargin"/>.
    /// The renderer culls with it. Objects held in a socket have their own bounds and do not need to fit.
    /// </summary>
    public BoundingBox3 AnimatedBounds { get; }

    /// <summary>Finds a clip by its exact, case-sensitive name.</summary>
    /// <exception cref="ArgumentException">No clip, or more than one, has the name. The message lists the available clips.</exception>
    public AnimationClip GetClip(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var index = Array.FindIndex(_clips, clip => clip.Name == name);
        if (index < 0)
            throw NotFound("clip", name, _clips.Select(static clip => clip.Name));
        if (Array.FindLastIndex(_clips, clip => clip.Name == name) != index)
            throw new ArgumentException($"Model '{Mesh.Mesh.Name}' has more than one clip named '{name}'.", nameof(name));
        return _clips[index];
    }

    /// <summary>Finds a joint or another named node, such as a hand socket, by its exact, case-sensitive name.</summary>
    /// <exception cref="ArgumentException">No node, or more than one, has the name. The message lists the available nodes.</exception>
    public AssetSocketBinding GetSocket(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var index = Array.FindIndex(_sockets, socket => socket.Name == name);
        if (index < 0)
            throw NotFound("node", name, _sockets.Select(static socket => socket.Name));
        if (Array.FindLastIndex(_sockets, socket => socket.Name == name) != index)
            throw new ArgumentException($"Model '{Mesh.Mesh.Name}' has more than one node named '{name}'.", nameof(name));
        return _sockets[index];
    }

    /// <summary>
    /// Returns a model that also contains <paramref name="clips"/>, for example from a separate animation pack or a mirrored clip.
    /// The mesh and textures are shared and <see cref="AnimatedBounds"/> is measured again.
    /// </summary>
    /// <exception cref="ArgumentException">A clip has a different joint count, so it belongs to another skeleton.</exception>
    public SkinnedModelAsset WithClips(params ReadOnlySpan<AnimationClip> clips) =>
        new(Mesh, Skeleton, _images, _textures, [.. _clips, .. clips], _sockets, BoundsMargin);

    private ArgumentException NotFound(string kind, string name, IEnumerable<string> available)
    {
        var names = string.Join(", ", available);
        return new ArgumentException(
            $"Model '{Mesh.Mesh.Name}' has no {kind} named '{name}'. Available: {(names.Length == 0 ? "none" : names)}.", nameof(name));
    }

    private BoundingBox3 MeasureBounds()
    {
        var joints = Skeleton.JointCount;
        // A skinned vertex is a weighted average of its position under each influencing joint, so the box around the moved
        // per-joint boxes always contains it.
        var jointMin = new Vector3[joints];
        var jointMax = new Vector3[joints];
        Array.Fill(jointMin, new Vector3(float.MaxValue));
        Array.Fill(jointMax, new Vector3(float.MinValue));
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var vertices = Mesh.Mesh.Vertices.Span;
        var weights = Mesh.Weights.Span;
        for (var i = 0; i < vertices.Length; i++)
        {
            var position = new Vector3(vertices[i].X, vertices[i].Y, vertices[i].Z);
            min = Vector3.Min(min, position);
            max = Vector3.Max(max, position);
            ref readonly var weight = ref weights[i];
            Include(weight.Joint0, weight.Weight0, position);
            Include(weight.Joint1, weight.Weight1, position);
            Include(weight.Joint2, weight.Weight2, position);
            Include(weight.Joint3, weight.Weight3, position);
        }
        if (vertices.IsEmpty)
            min = max = Vector3.Zero;

        var local = new JointTransform[joints];
        var model = new Matrix4x4[joints];
        var palette = new Matrix4x4[joints];
        SkeletonPose.CopyRestPose(Skeleton, local);
        IncludePose(ref min, ref max);
        foreach (var clip in _clips)
        {
            var steps = Math.Max(1, (int)MathF.Ceiling(clip.Duration * BoundsSamplesPerSecond));
            for (var step = 0; step <= steps; step++)
            {
                SkeletonPose.CopyRestPose(Skeleton, local);
                clip.Sample(clip.Duration * step / steps, local);
                IncludePose(ref min, ref max);
            }
        }
        return new BoundingBox3(min - new Vector3(BoundsMargin), max + new Vector3(BoundsMargin));

        void Include(int joint, float weight, Vector3 position)
        {
            if (weight <= 0f)
                return;
            jointMin[joint] = Vector3.Min(jointMin[joint], position);
            jointMax[joint] = Vector3.Max(jointMax[joint], position);
        }

        void IncludePose(ref Vector3 poseMin, ref Vector3 poseMax)
        {
            SkeletonPose.EvaluatePalette(Skeleton, local, model, palette);
            for (var joint = 0; joint < joints; joint++)
            {
                if (jointMin[joint].X > jointMax[joint].X)
                    continue;
                for (var corner = 0; corner < 8; corner++)
                {
                    var point = Vector3.Transform(new Vector3(
                        (corner & 1) == 0 ? jointMin[joint].X : jointMax[joint].X,
                        (corner & 2) == 0 ? jointMin[joint].Y : jointMax[joint].Y,
                        (corner & 4) == 0 ? jointMin[joint].Z : jointMax[joint].Z), palette[joint]);
                    poseMin = Vector3.Min(poseMin, point);
                    poseMax = Vector3.Max(poseMax, point);
                }
            }
        }
    }
}
