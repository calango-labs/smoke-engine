using Smoke.Animation;
using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace Smoke.Assets.Gltf;

public static partial class GlbMeshImporter
{
    private static void ReadSkinInfluences(JsonElement[] accessors, JsonElement[] views, ReadOnlySpan<byte> buffer,
        JsonElement jointsElement, JsonElement weightsElement, int vertexCount, List<MeshSkinWeights> output, ref int maximumJoint)
    {
        var joints = GetAccessor(accessors, views, ReadInt32(jointsElement, "JOINTS_0"), "VEC4", null, buffer, AccessorUse.Joints);
        var weights = GetAccessor(accessors, views, ReadInt32(weightsElement, "WEIGHTS_0"), "VEC4", null, buffer, AccessorUse.Weights);
        if (joints.Count != vertexCount || weights.Count != vertexCount)
            throw new InvalidDataException("JOINTS_0 and WEIGHTS_0 must have the same vertex count as POSITION.");

        Span<ushort> jointValues = stackalloc ushort[4];
        Span<float> weightValues = stackalloc float[4];
        for (var vertex = 0; vertex < vertexCount; vertex++)
        {
            var jointOffset = joints.Offset + vertex * joints.Stride;
            var weightOffset = weights.Offset + vertex * weights.Stride;
            var sum = 0f;
            for (var influence = 0; influence < 4; influence++)
            {
                jointValues[influence] = joints.ComponentType == 5121
                    ? buffer[jointOffset + influence]
                    : BinaryPrimitives.ReadUInt16LittleEndian(buffer[(jointOffset + influence * sizeof(ushort))..]);
                var weight = weights.ComponentType switch
                {
                    5121 => buffer[weightOffset + influence] / 255f,
                    5123 => BinaryPrimitives.ReadUInt16LittleEndian(buffer[(weightOffset + influence * sizeof(ushort))..]) / 65535f,
                    _ => ReadFloat(buffer, weightOffset + influence * sizeof(float))
                };
                if (weight < 0f)
                    throw new InvalidDataException("WEIGHTS_0 contains a negative weight.");
                weightValues[influence] = weight;
                sum += weight;
            }
            if (!(sum > 1e-6f) || !float.IsFinite(sum))
                throw new InvalidDataException($"WEIGHTS_0 vertex {vertex} has no positive weight.");
            for (var influence = 0; influence < 4; influence++)
            {
                weightValues[influence] /= sum;
                // Unused influences select joint zero so the GPU never reads past the palette.
                if (weightValues[influence] == 0f)
                    jointValues[influence] = 0;
                else
                    maximumJoint = Math.Max(maximumJoint, jointValues[influence]);
            }
            output.Add(new MeshSkinWeights(jointValues[0], jointValues[1], jointValues[2], jointValues[3],
                weightValues[0], weightValues[1], weightValues[2], weightValues[3]));
        }
    }

    private static ImportedSkin[] ReadSkins(JsonElement root, List<ImportedSceneNode> nodes, Dictionary<int, int> sourceNodeIndices,
        ImportedMesh[] meshes, JsonElement[] views, JsonElement[] accessors, ReadOnlySpan<byte> buffer)
    {
        var skins = new List<ImportedSkin>();
        var importedSkins = new Dictionary<int, int>();
        JsonElement[]? sourceSkins = null;
        for (var nodeIndex = 0; nodeIndex < nodes.Count; nodeIndex++)
        {
            var node = nodes[nodeIndex];
            var mesh = node.MeshIndex is int meshIndex ? meshes[meshIndex] : null;
            if (node.SkinIndex is not int sourceSkin)
            {
                if (mesh is { IsSkinned: true })
                    throw new InvalidDataException($"Node '{node.Name}' instantiates skinned mesh '{mesh.Name}' without a skin.");
                continue;
            }
            if (mesh is not { IsSkinned: true })
                throw new InvalidDataException($"Node '{node.Name}' references a skin, but mesh '{mesh?.Name}' has no JOINTS_0 and WEIGHTS_0.");

            if (!importedSkins.TryGetValue(sourceSkin, out var skinIndex))
            {
                sourceSkins ??= ToElementArray(RequiredArray(root, "skins"));
                if (sourceSkin >= sourceSkins.Length)
                    throw new InvalidDataException($"Skin index {sourceSkin} is out of range.");
                skinIndex = skins.Count;
                skins.Add(ReadSkin(sourceSkins[sourceSkin], sourceSkin, sourceNodeIndices, views, accessors, buffer));
                importedSkins.Add(sourceSkin, skinIndex);
            }
            if (mesh.MaximumJointIndex >= skins[skinIndex].Joints.Length)
                throw new InvalidDataException(
                    $"Mesh '{mesh.Name}' references joint {mesh.MaximumJointIndex}, but skin '{skins[skinIndex].Name}' has {skins[skinIndex].Joints.Length} joints.");
            nodes[nodeIndex] = node with { SkinIndex = skinIndex };
        }
        return skins.ToArray();
    }

    /// <summary>Reads the clips and the joints they move. Exporters drop the skins when they write an armature without its mesh.</summary>
    private static (ImportedSkin[] Skins, ImportedAnimation[] Animations) ReadSkeletonWithoutMeshes(JsonElement root, List<ImportedSceneNode> nodes,
        Dictionary<int, int> sourceNodeIndices, ReadOnlySpan<byte> buffer)
    {
        var views = ToElementArray(RequiredArray(root, "bufferViews"));
        var accessors = ToElementArray(RequiredArray(root, "accessors"));
        var animations = ReadAnimations(root, sourceNodeIndices, views, accessors, buffer);
        if (root.TryGetProperty("skins", out _))
        {
            var sourceSkins = ToElementArray(RequiredArray(root, "skins"));
            var skins = new ImportedSkin[sourceSkins.Length];
            for (var skin = 0; skin < skins.Length; skin++)
                skins[skin] = ReadSkin(sourceSkins[skin], skin, sourceNodeIndices, views, accessors, buffer);
            if (skins.Length != 0)
                return (skins, animations);
        }

        // The joints are the animated nodes and those between them. Parents come before their children.
        var isJoint = new bool[nodes.Count];
        foreach (var animation in animations)
            foreach (var channel in animation.Channels.Span)
                isJoint[channel.NodeIndex] = true;
        var hasJointAbove = new bool[nodes.Count];
        for (var node = 0; node < nodes.Count; node++)
            hasJointAbove[node] = nodes[node].ParentIndex is int parent && (isJoint[parent] || hasJointAbove[parent]);
        for (var node = nodes.Count - 1; node >= 0; node--)
        {
            if (isJoint[node] && nodes[node].ParentIndex is int parent && hasJointAbove[parent])
                isJoint[parent] = true;
        }

        var joints = new List<int>();
        var world = new Matrix4x4[nodes.Count];
        var inverseBind = new List<Matrix4x4>();
        for (var node = 0; node < nodes.Count; node++)
        {
            world[node] = nodes[node].ParentIndex is int parent ? nodes[node].LocalTransform * world[parent] : nodes[node].LocalTransform;
            if (!isJoint[node])
                continue;
            if (!Matrix4x4.Invert(world[node], out var inverse))
                throw new InvalidDataException($"Animated node '{nodes[node].Name}' has a transform that cannot be inverted.");
            joints.Add(node);
            inverseBind.Add(inverse);
        }
        if (joints.Count == 0)
            return ([], animations);
        if (joints.Count > Skeleton.MaximumJoints)
            throw new NotSupportedException($"The file animates {joints.Count} joints. Skinning supports at most {Skeleton.MaximumJoints}.");
        return ([new ImportedSkin("Skeleton", [.. joints], [.. inverseBind], null)], animations);
    }

    private static ImportedSkin ReadSkin(JsonElement skin, int sourceIndex, Dictionary<int, int> sourceNodeIndices,
        JsonElement[] views, JsonElement[] accessors, ReadOnlySpan<byte> buffer)
    {
        var name = ReadName(skin, $"Skin {sourceIndex}");
        var jointArray = RequiredArray(skin, "joints");
        var jointCount = jointArray.GetArrayLength();
        if (jointCount == 0)
            throw new InvalidDataException($"Skin '{name}' has no joints.");
        if (jointCount > Skeleton.MaximumJoints)
            throw new NotSupportedException($"Skin '{name}' has {jointCount} joints. Skinning supports at most {Skeleton.MaximumJoints}.");

        var joints = new int[jointCount];
        var unique = new HashSet<int>();
        var jointIndex = 0;
        foreach (var jointElement in jointArray.EnumerateArray())
        {
            if (!jointElement.TryGetInt32(out var sourceNode) || sourceNode < 0)
                throw new InvalidDataException($"Skin '{name}' has an invalid joint node index.");
            if (!sourceNodeIndices.TryGetValue(sourceNode, out var sceneNode))
                throw new InvalidDataException($"Skin '{name}' joint node {sourceNode} is not part of the selected scene.");
            if (!unique.Add(sceneNode))
                throw new InvalidDataException($"Skin '{name}' lists node {sourceNode} more than once.");
            joints[jointIndex++] = sceneNode;
        }

        var inverseBind = new Matrix4x4[jointCount];
        if (skin.TryGetProperty("inverseBindMatrices", out var inverseBindElement))
        {
            if (!inverseBindElement.TryGetInt32(out var accessorIndex))
                throw new InvalidDataException($"Skin '{name}' has an invalid inverseBindMatrices accessor.");
            var matrices = GetAccessor(accessors, views, accessorIndex, "MAT4", 5126, buffer);
            if (matrices.Count != jointCount)
                throw new InvalidDataException($"Skin '{name}' needs one inverse bind matrix per joint.");
            Span<float> values = stackalloc float[16];
            for (var joint = 0; joint < jointCount; joint++)
            {
                var offset = matrices.Offset + joint * matrices.Stride;
                for (var component = 0; component < values.Length; component++)
                    values[component] = ReadFloat(buffer, offset + component * sizeof(float));
                // glTF stores column-major matrices; their columns are System.Numerics rows.
                inverseBind[joint] = new Matrix4x4(values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7],
                    values[8], values[9], values[10], values[11], values[12], values[13], values[14], values[15]);
            }
        }
        else
        {
            Array.Fill(inverseBind, Matrix4x4.Identity);
        }

        int? skeletonRoot = null;
        if (skin.TryGetProperty("skeleton", out var skeletonElement))
        {
            if (!skeletonElement.TryGetInt32(out var sourceNode) || !sourceNodeIndices.TryGetValue(sourceNode, out var sceneNode))
                throw new InvalidDataException($"Skin '{name}' has a skeleton root outside the selected scene.");
            skeletonRoot = sceneNode;
        }
        return new ImportedSkin(name, joints, inverseBind, skeletonRoot);
    }

    private static ImportedAnimation[] ReadAnimations(JsonElement root, Dictionary<int, int> sourceNodeIndices,
        JsonElement[] views, JsonElement[] accessors, ReadOnlySpan<byte> buffer)
    {
        if (!root.TryGetProperty("animations", out _))
            return [];
        var sourceNodeCount = root.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
            ? nodes.GetArrayLength()
            : 0;
        var animations = new List<ImportedAnimation>();
        var keyCount = 0L;
        var animationIndex = 0;
        foreach (var animation in RequiredArray(root, "animations").EnumerateArray())
        {
            var name = ReadName(animation, $"Animation {animationIndex}");
            var samplers = ToElementArray(RequiredArray(animation, "samplers"));
            var channels = new List<ImportedAnimationChannel>();
            var targets = new HashSet<(int, AnimationPath)>();
            foreach (var channel in RequiredArray(animation, "channels").EnumerateArray())
            {
                var samplerIndex = RequiredInt32(channel, "sampler");
                if ((uint)samplerIndex >= (uint)samplers.Length)
                    throw new InvalidDataException($"Animation '{name}' references sampler {samplerIndex}, which is out of range.");
                if (!channel.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"Animation '{name}' has a channel without a target.");
                var path = target.TryGetProperty("path", out var pathElement) ? pathElement.GetString() : null;
                var animationPath = path switch
                {
                    "translation" => AnimationPath.Translation,
                    "rotation" => AnimationPath.Rotation,
                    "scale" => AnimationPath.Scale,
                    "weights" => throw new NotSupportedException($"Animation '{name}' animates morph target weights. Morph targets are not supported."),
                    _ => throw new InvalidDataException($"Animation '{name}' has an invalid target path '{path}'.")
                };
                // glTF allows a channel without a node only for extensions, which this importer does not support.
                if (!target.TryGetProperty("node", out var nodeElement) || !nodeElement.TryGetInt32(out var sourceNode) ||
                    (uint)sourceNode >= (uint)sourceNodeCount)
                    throw new InvalidDataException($"Animation '{name}' targets a missing or out-of-range node.");
                // Channels for nodes outside the selected scene do not affect it.
                if (!sourceNodeIndices.TryGetValue(sourceNode, out var sceneNode))
                    continue;
                if (!targets.Add((sceneNode, animationPath)))
                    throw new InvalidDataException($"Animation '{name}' has more than one {path} channel for node {sourceNode}.");

                var sampler = samplers[samplerIndex];
                var interpolationName = sampler.TryGetProperty("interpolation", out var interpolationElement)
                    ? interpolationElement.GetString()
                    : "LINEAR";
                var interpolation = interpolationName switch
                {
                    "LINEAR" => AnimationInterpolation.Linear,
                    "STEP" => AnimationInterpolation.Step,
                    "CUBICSPLINE" => throw new NotSupportedException($"Animation '{name}' uses CUBICSPLINE interpolation. Supported interpolations are LINEAR and STEP."),
                    _ => throw new InvalidDataException($"Animation '{name}' uses an invalid interpolation '{interpolationName}'.")
                };

                var input = GetAccessor(accessors, views, RequiredInt32(sampler, "input"), "SCALAR", 5126, buffer);
                var output = GetAccessor(accessors, views, RequiredInt32(sampler, "output"),
                    animationPath == AnimationPath.Rotation ? "VEC4" : "VEC3", null, buffer);
                if (output.ComponentType != 5126)
                    throw new NotSupportedException($"Animation '{name}' uses quantized {path} keys. Animation outputs must be float.");
                if (output.Count != input.Count)
                    throw new InvalidDataException($"Animation '{name}' sampler {samplerIndex} needs one output per input time.");
                keyCount += input.Count;
                if (keyCount > ImportedScene.MaximumAnimationKeys)
                    throw new InvalidDataException("The scene exceeds the imported animation key limit.");

                var times = new float[input.Count];
                var values = new Vector4[input.Count];
                for (var key = 0; key < times.Length; key++)
                {
                    var time = ReadFloat(buffer, input.Offset + key * input.Stride);
                    if (time < 0f || (key > 0 && time <= times[key - 1]))
                        throw new InvalidDataException($"Animation '{name}' sampler {samplerIndex} input times must be non-negative and strictly increasing.");
                    times[key] = time;
                    var offset = output.Offset + key * output.Stride;
                    var value = new Vector4(ReadFloat(buffer, offset), ReadFloat(buffer, offset + 4), ReadFloat(buffer, offset + 8),
                        animationPath == AnimationPath.Rotation ? ReadFloat(buffer, offset + 12) : 0f);
                    if (animationPath == AnimationPath.Rotation)
                    {
                        if (value.LengthSquared() < 1e-12f)
                            throw new InvalidDataException($"Animation '{name}' contains a zero-length rotation.");
                        value = Vector4.Normalize(value);
                    }
                    values[key] = value;
                }
                channels.Add(new ImportedAnimationChannel(sceneNode, animationPath, interpolation, times, values));
            }
            if (channels.Count > 0)
                animations.Add(new ImportedAnimation(name, channels.ToArray()));
            animationIndex++;
        }
        return animations.ToArray();
    }
}
