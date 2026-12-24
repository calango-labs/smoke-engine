using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>Detail levels recognized by the mesh suffix parser.</summary>
public enum AssetLodLevel : byte
{
    Lod0 = 0,
    Lod1 = 1,
    Lod2 = 2
}

/// <summary>Convex collider bounding box extracted from a <c>COL_*</c> node in a GLB asset.</summary>
public readonly record struct AssetColliderBox(
    string Name,
    int NodeIndex,
    int MeshIndex,
    Vector3 LocalCenter,
    Vector3 Size,
    Quaternion LocalOrientation,
    int TriangleCount);

/// <summary>Resolved socket or mechanical bone binding extracted from a glTF scene.</summary>
public readonly record struct AssetSocketBinding(
    string Name,
    int NodeIndex,
    int JointIndex,
    int ParentJointIndex,
    Transform3 LocalTransform,
    Transform3 BindModelTransform)
{
    public bool IsPresent => NodeIndex >= 0;

    public static AssetSocketBinding Missing(string name) =>
        new(name, -1, -1, -1, Transform3.Identity, Transform3.Identity);

    /// <summary>Evaluates the socket's model-space matrix given live animated <paramref name="jointModelTransforms"/>.</summary>
    public Matrix4x4 EvaluateModelMatrix(ReadOnlySpan<Matrix4x4> jointModelTransforms)
    {
        if (JointIndex >= 0 && (uint)JointIndex < (uint)jointModelTransforms.Length)
            return jointModelTransforms[JointIndex];
        if (ParentJointIndex >= 0 && (uint)ParentJointIndex < (uint)jointModelTransforms.Length)
            return LocalTransform.ToMatrix() * jointModelTransforms[ParentJointIndex];
        return BindModelTransform.ToMatrix();
    }
}

public static class AssetExtractionHelpers
{
    public static Dictionary<int, int>? BuildJointLookup(ImportedScene scene, int? skinIndex)
    {
        if (skinIndex is not int resolved)
            return null;

        var joints = scene.Skins.Span[resolved].Joints.Span;
        var map = new Dictionary<int, int>(joints.Length);
        for (var i = 0; i < joints.Length; i++)
            map[joints[i]] = i;
        return map;
    }

    public static Matrix4x4[] ComputeWorldMatrices(ReadOnlySpan<ImportedSceneNode> nodes)
    {
        var world = new Matrix4x4[nodes.Length];
        for (var i = 0; i < nodes.Length; i++)
        {
            world[i] = nodes[i].ParentIndex is int parent
                ? nodes[i].LocalTransform * world[parent]
                : nodes[i].LocalTransform;
        }
        return world;
    }

    public static AssetSocketBinding CreateSocketBinding(
        string name,
        int nodeIndex,
        ReadOnlySpan<ImportedSceneNode> nodes,
        ReadOnlySpan<Matrix4x4> worldMatrices,
        Dictionary<int, int>? jointOfNode)
    {
        var jointIndex = -1;
        var parentJointIndex = -1;
        if (jointOfNode is not null)
        {
            if (jointOfNode.TryGetValue(nodeIndex, out var directJoint))
                jointIndex = directJoint;

            var ancestor = nodes[nodeIndex].ParentIndex;
            while (ancestor is int aIdx)
            {
                if (jointOfNode.TryGetValue(aIdx, out var foundParentJoint))
                {
                    parentJointIndex = foundParentJoint;
                    break;
                }
                ancestor = nodes[aIdx].ParentIndex;
            }
        }

        var localTransform = DecomposeOrIdentity(nodes[nodeIndex].LocalTransform);
        if (jointIndex < 0 && parentJointIndex >= 0 && nodes[nodeIndex].ParentIndex is int directParent)
        {
            // Fold any intermediate non-joint nodes between the socket and its nearest joint ancestor.
            var rel = nodes[nodeIndex].LocalTransform;
            var cursor = directParent;
            while (cursor >= 0 && (!jointOfNode!.TryGetValue(cursor, out var j) || j != parentJointIndex))
            {
                rel *= nodes[cursor].LocalTransform;
                cursor = nodes[cursor].ParentIndex ?? -1;
            }
            localTransform = DecomposeOrIdentity(rel);
        }

        var bindModelTransform = DecomposeOrIdentity(worldMatrices[nodeIndex]);
        return new AssetSocketBinding(name, nodeIndex, jointIndex, parentJointIndex, localTransform, bindModelTransform);
    }

    public static bool IsColliderName(string nodeName, string meshName) =>
        nodeName.StartsWith("COL_", StringComparison.OrdinalIgnoreCase) ||
        meshName.StartsWith("COL_", StringComparison.OrdinalIgnoreCase);

    public static (string BaseName, AssetLodLevel LodLevel, bool HasExplicitSuffix) ParseLodName(string nodeName, string meshName)
    {
        var candidate = !string.IsNullOrWhiteSpace(nodeName) ? nodeName : meshName;
        if (candidate.EndsWith("_LOD0", StringComparison.OrdinalIgnoreCase))
            return (candidate[..^5], AssetLodLevel.Lod0, true);
        if (candidate.EndsWith("_LOD1", StringComparison.OrdinalIgnoreCase))
            return (candidate[..^5], AssetLodLevel.Lod1, true);
        if (candidate.EndsWith("_LOD2", StringComparison.OrdinalIgnoreCase))
            return (candidate[..^5], AssetLodLevel.Lod2, true);

        if (meshName.EndsWith("_LOD0", StringComparison.OrdinalIgnoreCase))
            return (meshName[..^5], AssetLodLevel.Lod0, true);
        if (meshName.EndsWith("_LOD1", StringComparison.OrdinalIgnoreCase))
            return (meshName[..^5], AssetLodLevel.Lod1, true);
        if (meshName.EndsWith("_LOD2", StringComparison.OrdinalIgnoreCase))
            return (meshName[..^5], AssetLodLevel.Lod2, true);

        return (candidate, AssetLodLevel.Lod0, false);
    }

    public static AssetColliderBox ExtractColliderBox(
        string nodeName,
        int nodeIndex,
        int meshIndex,
        ImportedMesh mesh,
        in Matrix4x4 worldMatrix)
    {
        var vertices = mesh.Vertices.Span;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (var i = 0; i < vertices.Length; i++)
        {
            var p = new Vector3(vertices[i].X, vertices[i].Y, vertices[i].Z);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }

        if (vertices.Length == 0)
        {
            min = Vector3.Zero;
            max = Vector3.One;
        }

        var localCenter = (min + max) * 0.5f;
        var localSize = Vector3.Max(max - min, new Vector3(0.01f));

        var transform = DecomposeOrIdentity(worldMatrix);
        var modelCenter = Vector3.Transform(localCenter, worldMatrix);
        var modelSize = Vector3.Max(Vector3.Abs(transform.Scale) * localSize, new Vector3(0.01f));
        var triCount = mesh.Indices.Length / 3;

        return new AssetColliderBox(
            nodeName,
            nodeIndex,
            meshIndex,
            modelCenter,
            modelSize,
            transform.Orientation,
            triCount);
    }

    private static Transform3 DecomposeOrIdentity(in Matrix4x4 matrix)
    {
        if (!Matrix4x4.Decompose(matrix, out var scale, out var rotation, out var translation))
            return Transform3.Identity;
        if (rotation.LengthSquared() < 1e-12f)
            rotation = Quaternion.Identity;
        else
            rotation = Quaternion.Normalize(rotation);
        return new Transform3(translation, rotation, scale);
    }
}
