using System.Runtime.InteropServices;

namespace Smoke.Graphics.Abstractions;

/// <summary>Up to four joint influences for one skinned vertex.</summary>
/// <remarks>
/// Joint indices select entries in the mesh's joint palette. Weights are non-negative and sum to one. A joint with a
/// zero weight must still be a valid palette index; importers write zero for unused influences.
/// </remarks>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct MeshSkinWeights
{
    public readonly ushort Joint0;
    public readonly ushort Joint1;
    public readonly ushort Joint2;
    public readonly ushort Joint3;
    public readonly float Weight0;
    public readonly float Weight1;
    public readonly float Weight2;
    public readonly float Weight3;

    public MeshSkinWeights(ushort joint0, ushort joint1, ushort joint2, ushort joint3,
        float weight0, float weight1, float weight2, float weight3)
    {
        Joint0 = joint0; Joint1 = joint1; Joint2 = joint2; Joint3 = joint3;
        Weight0 = weight0; Weight1 = weight1; Weight2 = weight2; Weight3 = weight3;
    }
}

/// <summary>A triangle-list mesh in bind space with per-vertex joint influences for GPU skinning.</summary>
/// <remarks>
/// A renderer skins each vertex as the weighted sum of <c>position * palette[joint]</c> in <c>System.Numerics</c>
/// row-vector order, then applies the instance pose. Normals use the upper 3×3 of the same blend, so joint palettes
/// should contain rotation, translation and uniform scale only.
/// </remarks>
public sealed class SkinnedMeshData
{
    /// <summary>Upper bound on palette entries per skinned mesh.</summary>
    public const int MaximumJoints = 256;

    private readonly MeshSkinWeights[] _weights;

    public SkinnedMeshData(MeshData mesh, MeshSkinWeights[] weights, int jointCount)
        : this(mesh, weights, jointCount, takeOwnership: false)
    {
    }

    /// <summary>Creates skinned mesh data by taking ownership of <paramref name="weights"/>, avoiding a second copy.</summary>
    public static SkinnedMeshData CreateFromOwnedArrays(MeshData mesh, MeshSkinWeights[] weights, int jointCount) =>
        new(mesh, weights, jointCount, takeOwnership: true);

    private SkinnedMeshData(MeshData mesh, MeshSkinWeights[] weights, int jointCount, bool takeOwnership)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(weights);
        if (jointCount is <= 0 or > MaximumJoints)
            throw new ArgumentOutOfRangeException(nameof(jointCount), $"A skinned mesh requires between 1 and {MaximumJoints} joints.");
        if (weights.Length != mesh.Vertices.Length)
            throw new ArgumentException("A skinned mesh requires one set of joint influences per vertex.", nameof(weights));
        for (var index = 0; index < weights.Length; index++)
        {
            var influence = weights[index];
            var sum = influence.Weight0 + influence.Weight1 + influence.Weight2 + influence.Weight3;
            if (influence.Joint0 >= jointCount || influence.Joint1 >= jointCount ||
                influence.Joint2 >= jointCount || influence.Joint3 >= jointCount ||
                !IsWeight(influence.Weight0) || !IsWeight(influence.Weight1) ||
                !IsWeight(influence.Weight2) || !IsWeight(influence.Weight3) || MathF.Abs(sum - 1f) > 1e-3f)
                throw new ArgumentException($"Vertex {index} has an invalid joint index or weights that do not sum to one.", nameof(weights));
        }

        Mesh = mesh;
        JointCount = jointCount;
        _weights = takeOwnership ? weights : (MeshSkinWeights[])weights.Clone();
    }

    public MeshData Mesh { get; }
    public int JointCount { get; }
    public ReadOnlyMemory<MeshSkinWeights> Weights => _weights;

    private static bool IsWeight(float weight) => float.IsFinite(weight) && weight is >= 0f and <= 1f;
}
