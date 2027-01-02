using Smoke.Animation;
using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>A skinned model with its skeleton, clips and sockets. Immutable, so any number of characters and threads can share one.</summary>
public sealed partial class SkinnedModelAsset
{
    private const float MaximumBoundsStep = 1f / 30f;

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
        : this(boundsMargin, mesh, skeleton, images.ToArray(), textures.ToArray(), clips.ToArray(), sockets.ToArray())
    {
    }

    /// <summary>Takes the arrays without copying them, so models made by <see cref="WithClips"/> share their images. Measures the bounds when omitted.</summary>
    private SkinnedModelAsset(float boundsMargin, SkinnedMeshData mesh, Skeleton skeleton, RgbaTextureImage[] images,
        MeshTexture[] textures, AnimationClip[] clips, AssetSocketBinding[] sockets, BoundingBox3? animatedBounds = null)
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
            if (clip.SkeletonLayout is { } layout && layout != skeleton.Layout)
                throw new ArgumentException(
                    $"Clip '{clip.Name}' was made for joints with other names, order or parents than model '{mesh.Mesh.Name}'. It belongs to another skeleton. Retarget it first.",
                    nameof(clips));
        }

        Mesh = mesh;
        Skeleton = skeleton;
        _images = images;
        _textures = textures;
        _clips = clips;
        _sockets = sockets;
        BoundsMargin = boundsMargin;
        AnimatedBounds = animatedBounds ?? MeasureBounds();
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
    /// <summary>Every joint and named node that <see cref="GetSocket"/> can return.</summary>
    public ReadOnlySpan<AssetSocketBinding> Sockets => _sockets;

    /// <summary>
    /// The distance added to each side of <see cref="AnimatedBounds"/>, in model units. It covers poses that no clip contains,
    /// such as blends, IK and ragdolls. Raise it when code can move a limb farther than this outside the clips.
    /// </summary>
    public float BoundsMargin { get; }

    /// <summary>
    /// A model-space box around the bind pose and every clip, plus <see cref="BoundsMargin"/>. It samples every key and at least
    /// 30 times per second, and covers the arc between two samples. Joints that turn against each other between two samples can
    /// leave that arc by a small distance, which the margin absorbs.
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
    /// The mesh and textures are shared, also on the GPU within one scene, and <see cref="AnimatedBounds"/> is measured again.
    /// </summary>
    /// <exception cref="ArgumentException">A clip belongs to a skeleton with other joints.</exception>
    public SkinnedModelAsset WithClips(params ReadOnlySpan<AnimationClip> clips) =>
        new(BoundsMargin, Mesh, Skeleton, _images, _textures, [.. _clips, .. clips], _sockets);

    private ArgumentException NotFound(string kind, string name, IEnumerable<string> available)
    {
        var names = string.Join(", ", available);
        return new ArgumentException(
            $"Model '{Mesh.Mesh.Name}' has no {kind} named '{name}'. Available: {(names.Length == 0 ? "none" : names)}.", nameof(name));
    }

    /// <summary>Every key time, so that no pose of a key is missed, and enough times between them to stay within the maximum step.</summary>
    private static void CollectSampleTimes(AnimationClip clip, List<float> times)
    {
        var keys = new SortedSet<float> { 0f };
        foreach (var track in clip.Tracks)
        {
            foreach (var time in track.Times)
            {
                keys.Add(time);
                // A stepped joint holds its old value until just before the key, while the other joints keep moving.
                if (track.Interpolation == AnimationInterpolation.Step && time > 0f)
                    keys.Add(MathF.BitDecrement(time));
            }
        }

        times.Clear();
        foreach (var key in keys)
        {
            if (times.Count > 0)
            {
                var start = times[^1];
                var steps = (int)MathF.Ceiling((key - start) / MaximumBoundsStep);
                for (var step = 1; step < steps; step++)
                    times.Add(start + (key - start) * step / steps);
            }
            times.Add(key);
        }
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
        var previous = new Vector3[joints * 8];
        SkeletonPose.CopyRestPose(Skeleton, local);
        IncludePose(ref min, ref max, continues: false);
        var times = new List<float>();
        foreach (var clip in _clips)
        {
            CollectSampleTimes(clip, times);
            for (var i = 0; i < times.Count; i++)
            {
                SkeletonPose.CopyRestPose(Skeleton, local);
                clip.Sample(times[i], local);
                IncludePose(ref min, ref max, continues: i > 0);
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

        void IncludePose(ref Vector3 poseMin, ref Vector3 poseMax, bool continues)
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
                    ref var last = ref previous[joint * 8 + corner];
                    if (continues)
                    {
                        // Up to half a turn, an arc between two samples stays inside the sphere that has them as poles.
                        var middle = (last + point) * 0.5f;
                        var radius = new Vector3(Vector3.Distance(last, point) * 0.5f);
                        poseMin = Vector3.Min(poseMin, middle - radius);
                        poseMax = Vector3.Max(poseMax, middle + radius);
                    }
                    last = point;
                }
            }
        }
    }
}
