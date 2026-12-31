using Smoke.Animation;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>Value kind for a bounded, AOT-safe glTF <c>extras</c> property.</summary>
public enum ImportedExtraValueKind : byte
{
    Null = 0,
    Boolean = 1,
    Number = 2,
    String = 3,
    Vector3 = 4
}

/// <summary>A bounded, immutable metadata entry extracted from glTF <c>extras</c> without retaining <c>JsonElement</c>.</summary>
public readonly record struct ImportedExtraProperty(
    string Key,
    ImportedExtraValueKind Kind,
    string? StringValue = null,
    double NumberValue = 0,
    bool BooleanValue = false,
    Vector3 Vector3Value = default)
{
    public static ImportedExtraProperty FromString(string key, string value) =>
        new(key, ImportedExtraValueKind.String, StringValue: value);

    public static ImportedExtraProperty FromNumber(string key, double value) =>
        new(key, ImportedExtraValueKind.Number, NumberValue: value);

    public static ImportedExtraProperty FromBoolean(string key, bool value) =>
        new(key, ImportedExtraValueKind.Boolean, BooleanValue: value);

    public static ImportedExtraProperty FromVector3(string key, Vector3 value) =>
        new(key, ImportedExtraValueKind.Vector3, Vector3Value: value);
}

/// <summary>An imported node. Indices refer to the owning scene's node, mesh and skin collections.</summary>
public readonly record struct ImportedSceneNode(string Name, int? ParentIndex, int? MeshIndex, Matrix4x4 LocalTransform)
{
    /// <summary>The skin that deforms this node's mesh, if any.</summary>
    public int? SkinIndex { get; init; }

    /// <summary>Original node index in the source glTF document, or -1 when synthesized.</summary>
    public int SourceNodeIndex { get; init; } = -1;

    /// <summary>Bounded typed metadata extracted from the glTF node <c>extras</c> object.</summary>
    public ReadOnlyMemory<ImportedExtraProperty> Extras { get; init; }

    /// <summary>Finds a string property in <see cref="Extras"/> by exact key.</summary>
    public bool TryGetExtraString(string key, out string value)
    {
        var span = Extras.Span;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i].Kind == ImportedExtraValueKind.String &&
                string.Equals(span[i].Key, key, StringComparison.Ordinal) &&
                span[i].StringValue is { } text)
            {
                value = text;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    /// <summary>Finds a boolean property in <see cref="Extras"/> by exact key.</summary>
    public bool TryGetExtraBoolean(string key, out bool value)
    {
        var span = Extras.Span;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i].Kind == ImportedExtraValueKind.Boolean &&
                string.Equals(span[i].Key, key, StringComparison.Ordinal))
            {
                value = span[i].BooleanValue;
                return true;
            }
        }
        value = false;
        return false;
    }

    /// <summary>Finds a numeric property in <see cref="Extras"/> by exact key.</summary>
    public bool TryGetExtraNumber(string key, out double value)
    {
        var span = Extras.Span;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i].Kind == ImportedExtraValueKind.Number &&
                string.Equals(span[i].Key, key, StringComparison.Ordinal))
            {
                value = span[i].NumberValue;
                return true;
            }
        }
        value = 0;
        return false;
    }

    /// <summary>Finds a Vector3 property in <see cref="Extras"/> by exact key.</summary>
    public bool TryGetExtraVector3(string key, out Vector3 value)
    {
        var span = Extras.Span;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i].Kind == ImportedExtraValueKind.Vector3 &&
                string.Equals(span[i].Key, key, StringComparison.Ordinal))
            {
                value = span[i].Vector3Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}

public enum ImportedImageFormat { Png, Jpeg }

/// <summary>Encoded pixels from an embedded image in the source file.</summary>
public readonly record struct ImportedImage(string Name, ImportedImageFormat Format, ReadOnlyMemory<byte> Bytes)
{
    public TextureColorSpace ColorSpace { get; init; } = TextureColorSpace.Srgb;
}

/// <summary>A glTF skin. Joints are scene node indices in palette order.</summary>
public sealed class ImportedSkin
{
    internal ImportedSkin(string name, int[] joints, Matrix4x4[] inverseBindMatrices, int? skeletonRoot)
    {
        Name = name;
        Joints = joints;
        InverseBindMatrices = inverseBindMatrices;
        SkeletonRoot = skeletonRoot;
    }

    public string Name { get; }
    public ReadOnlyMemory<int> Joints { get; }
    public ReadOnlyMemory<Matrix4x4> InverseBindMatrices { get; }
    public int? SkeletonRoot { get; }
}

/// <summary>Keyframes for one TRS component of one scene node.</summary>
/// <remarks>Rotation values are normalized XYZW quaternions. Translation and scale values store XYZ with W = 0.</remarks>
public sealed class ImportedAnimationChannel
{
    internal ImportedAnimationChannel(int nodeIndex, AnimationPath path, AnimationInterpolation interpolation,
        float[] times, Vector4[] values)
    {
        NodeIndex = nodeIndex;
        Path = path;
        Interpolation = interpolation;
        Times = times;
        Values = values;
    }

    public int NodeIndex { get; }
    public AnimationPath Path { get; }
    public AnimationInterpolation Interpolation { get; }
    public ReadOnlyMemory<float> Times { get; }
    public ReadOnlyMemory<Vector4> Values { get; }
}

public sealed class ImportedAnimation
{
    internal ImportedAnimation(string name, ImportedAnimationChannel[] channels)
    {
        Name = name;
        Channels = channels;
    }

    public string Name { get; }
    public ReadOnlyMemory<ImportedAnimationChannel> Channels { get; }
}

/// <summary>Geometry in mesh-local space. Primitive material indices refer to the owning scene.</summary>
/// <remarks>
/// Vertices in primitives without a NORMAL accessor carry a zero normal. A skinned mesh has one set of joint
/// influences per vertex; joint indices refer to the skin of the node that instantiates the mesh.
/// </remarks>
public sealed class ImportedMesh
{
    internal ImportedMesh(string name, MeshVertex[] vertices, uint[] indices, MeshPrimitive[] primitives,
        MeshSkinWeights[] skinWeights, int maximumJointIndex, MorphTargetSet? morphTargets = null)
    {
        Name = name;
        Vertices = vertices;
        Indices = indices;
        Primitives = primitives;
        SkinWeights = skinWeights;
        MaximumJointIndex = maximumJointIndex;
        MorphTargets = morphTargets;
    }

    public string Name { get; }
    public ReadOnlyMemory<MeshVertex> Vertices { get; }
    public ReadOnlyMemory<uint> Indices { get; }
    public ReadOnlyMemory<MeshPrimitive> Primitives { get; }
    public ReadOnlyMemory<MeshSkinWeights> SkinWeights { get; }
    public MorphTargetSet? MorphTargets { get; }
    public bool IsSkinned => !SkinWeights.IsEmpty;
    internal int MaximumJointIndex { get; }
}

/// <summary>CPU data for one imported scene. Parents precede their children.</summary>
public sealed class ImportedScene
{
    internal const int MaximumVertices = 5_000_000;
    internal const int MaximumIndices = 30_000_000;
    internal const int MaximumAnimationKeys = 1_000_000;

    internal ImportedScene(string name, ImportedSceneNode[] nodes, ImportedMesh[] meshes, MeshMaterial[] materials,
        ImportedImage[] images, MeshTexture[] textures, ImportedSkin[] skins, ImportedAnimation[] animations)
    {
        Name = name;
        Nodes = nodes;
        Meshes = meshes;
        Materials = materials;
        Images = images;
        Textures = textures;
        Skins = skins;
        Animations = animations;
    }

    public string Name { get; }
    public ReadOnlyMemory<ImportedSceneNode> Nodes { get; }
    public ReadOnlyMemory<ImportedMesh> Meshes { get; }
    public ReadOnlyMemory<MeshMaterial> Materials { get; }
    public ReadOnlyMemory<ImportedImage> Images { get; }
    public ReadOnlyMemory<MeshTexture> Textures { get; }
    public ReadOnlyMemory<ImportedSkin> Skins { get; }
    public ReadOnlyMemory<ImportedAnimation> Animations { get; }

    public StaticScene Instantiate() => new(this);

    /// <summary>Resolves a uniquely named authored attachment in model space and, when specified, in a skin.</summary>
    public AssetSocketBinding FindAttachment(string name, int? skinIndex = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var nodes = Nodes.Span;
        var match = -1;
        for (var i = 0; i < nodes.Length; i++)
        {
            if (!string.Equals(nodes[i].Name, name, StringComparison.Ordinal))
                continue;
            if (match >= 0)
                throw new InvalidDataException($"Duplicate attachment '{name}' in '{Name}'.");
            match = i;
        }

        if (match < 0)
            return AssetSocketBinding.Missing(name);
        var world = AssetExtractionHelpers.ComputeWorldMatrices(nodes);
        var joints = AssetExtractionHelpers.BuildJointLookup(this, skinIndex);
        return AssetExtractionHelpers.CreateSocketBinding(name, match, nodes, world, joints);
    }

    /// <summary>Bakes the imported scene into one mesh for the static viewport renderer.</summary>
    /// <remarks>Skinned meshes appear in their bind pose.</remarks>
    public MeshData CreatePreviewMesh() => Instantiate().CreatePreviewMesh();

    /// <summary>Builds the joint hierarchy of a skin from the scene's node hierarchy and rest transforms.</summary>
    /// <remarks>
    /// A joint's parent is its nearest joint ancestor. Static non-joint ancestors above a root joint fold into its root
    /// parent transform. A non-joint node between two joints is not supported.
    /// </remarks>
    public Skeleton CreateSkeleton(int skinIndex, HumanoidRigProfile? profile = null)
    {
        var skin = GetSkin(skinIndex);
        var nodes = Nodes.Span;
        var joints = skin.Joints.Span;
        var world = new Matrix4x4[nodes.Length];
        for (var node = 0; node < nodes.Length; node++)
            world[node] = nodes[node].ParentIndex is int parent ? nodes[node].LocalTransform * world[parent] : nodes[node].LocalTransform;

        var jointOfNode = CreateJointLookup(skin);
        var names = new string[joints.Length];
        var parents = new int[joints.Length];
        var restPose = new JointTransform[joints.Length];
        var rootParents = new Matrix4x4[joints.Length];
        for (var joint = 0; joint < joints.Length; joint++)
        {
            var node = nodes[joints[joint]];
            names[joint] = node.Name;
            parents[joint] = -1;
            rootParents[joint] = Matrix4x4.Identity;
            if (node.ParentIndex is int parentNode)
            {
                if (jointOfNode.TryGetValue(parentNode, out var parentJoint))
                {
                    parents[joint] = parentJoint;
                }
                else
                {
                    for (var ancestor = nodes[parentNode].ParentIndex; ancestor is int index; ancestor = nodes[index].ParentIndex)
                        if (jointOfNode.ContainsKey(index))
                            throw new NotSupportedException(
                                $"Skin '{skin.Name}' has non-joint node '{nodes[parentNode].Name}' between joints. Add it to the skin's joints.");
                    rootParents[joint] = world[parentNode];
                }
            }
            if (!Matrix4x4.Decompose(node.LocalTransform, out var scale, out var rotation, out var translation))
                throw new NotSupportedException($"Joint '{node.Name}' has a transform that is not translation, rotation and scale.");
            restPose[joint] = new JointTransform(translation, rotation, scale);
        }
        return new Skeleton(names, parents, restPose, skin.InverseBindMatrices.Span, rootParents, profile);
    }

    /// <summary>Builds a clip from the channels of an animation that target the joints of a skin.</summary>
    /// <remarks>Channels for nodes outside the skin do not contribute. Joint indices follow the skin's palette order.</remarks>
    public AnimationClip CreateAnimationClip(int animationIndex, int skinIndex)
    {
        if ((uint)animationIndex >= (uint)Animations.Length)
            throw new ArgumentOutOfRangeException(nameof(animationIndex));
        var animation = Animations.Span[animationIndex];
        var skin = GetSkin(skinIndex);
        var jointOfNode = CreateJointLookup(skin);
        var tracks = new List<AnimationTrack>();
        foreach (var channel in animation.Channels.Span)
        {
            if (jointOfNode.TryGetValue(channel.NodeIndex, out var joint))
                tracks.Add(new AnimationTrack(joint, channel.Path, channel.Interpolation, channel.Times.Span, channel.Values.Span));
        }
        var joints = skin.Joints.Span;
        var names = new string[joints.Length];
        var parents = new int[joints.Length];
        for (var joint = 0; joint < joints.Length; joint++)
        {
            var node = Nodes.Span[joints[joint]];
            names[joint] = node.Name;
            parents[joint] = node.ParentIndex is int parent && jointOfNode.TryGetValue(parent, out var parentJoint) ? parentJoint : -1;
        }
        return new AnimationClip(animation.Name, joints.Length, tracks.ToArray()) { SkeletonLayout = Skeleton.ComputeLayout(names, parents) };
    }

    /// <summary>Creates GPU skinning input for the skinned mesh instantiated by a node.</summary>
    /// <remarks>
    /// Positions stay in the mesh's bind space. glTF ignores the transform of a skinned mesh's node; the joint palette
    /// places the result in scene space. Missing normals become +Y and are flagged by the primitive for flat shading.
    /// </remarks>
    public SkinnedMeshData CreateSkinnedMesh(int nodeIndex)
    {
        if ((uint)nodeIndex >= (uint)Nodes.Length)
            throw new ArgumentOutOfRangeException(nameof(nodeIndex));
        var node = Nodes.Span[nodeIndex];
        if (node.SkinIndex is not int skinIndex || node.MeshIndex is not int meshIndex)
            throw new ArgumentException($"Node '{node.Name}' does not instantiate a skinned mesh.", nameof(nodeIndex));
        var mesh = Meshes.Span[meshIndex];
        var source = mesh.Vertices.Span;
        var vertices = new MeshVertex[source.Length];
        for (var index = 0; index < source.Length; index++)
        {
            var vertex = source[index];
            var normal = new Vector3(vertex.NX, vertex.NY, vertex.NZ);
            normal = normal == Vector3.Zero ? Vector3.UnitY : Vector3.Normalize(normal);
            var tangent = new Vector3(vertex.TX, vertex.TY, vertex.TZ);
            if (tangent != Vector3.Zero)
                tangent = Vector3.Normalize(tangent);
            vertices[index] = new MeshVertex(vertex.X, vertex.Y, vertex.Z, vertex.R, vertex.G, vertex.B,
                normal.X, normal.Y, normal.Z, vertex.U, vertex.V, tangent.X, tangent.Y, tangent.Z, vertex.TW);
        }
        var meshData = MeshData.CreateFromOwnedArrays(mesh.Name, vertices, mesh.Indices.ToArray(), mesh.Primitives.ToArray(),
            Materials.ToArray()).WithMorphTargets(mesh.MorphTargets);
        return SkinnedMeshData.CreateFromOwnedArrays(meshData, mesh.SkinWeights.ToArray(), Skins.Span[skinIndex].Joints.Length);
    }

    private ImportedSkin GetSkin(int skinIndex)
    {
        if ((uint)skinIndex >= (uint)Skins.Length)
            throw new ArgumentOutOfRangeException(nameof(skinIndex));
        return Skins.Span[skinIndex];
    }

    private static Dictionary<int, int> CreateJointLookup(ImportedSkin skin)
    {
        var lookup = new Dictionary<int, int>(skin.Joints.Length);
        var joints = skin.Joints.Span;
        for (var joint = 0; joint < joints.Length; joint++)
            lookup.Add(joints[joint], joint);
        return lookup;
    }
}
