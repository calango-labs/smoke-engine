using System.Numerics;

namespace Smoke.Animation;

/// <summary>An immutable joint hierarchy with rest poses and inverse bind matrices.</summary>
/// <remarks>
/// Joint indices are palette indices: a skinned vertex's joint index selects the same entry in the joint palette.
/// Joints may appear in any order; <see cref="EvaluationOrder"/> lists them parents first. A root joint's model
/// transform is its local transform composed with <see cref="GetRootParentTransform"/>, which carries the static
/// transforms of any non-joint ancestors.
/// </remarks>
public sealed class Skeleton
{
    /// <summary>Upper bound on joints per skeleton. It bounds the per-instance GPU palette.</summary>
    public const int MaximumJoints = 256;

    private readonly string[] _names;
    private readonly int[] _parents;
    private readonly JointTransform[] _restPose;
    private readonly Matrix4x4[] _inverseBindMatrices;
    private readonly Matrix4x4[] _rootParentTransforms;
    private readonly int[] _evaluationOrder;
    private readonly HumanoidRigProfile? _profile;
    private HumanoidRig? _humanoid;

    public Skeleton(ReadOnlySpan<string> names, ReadOnlySpan<int> parents, ReadOnlySpan<JointTransform> restPose,
        ReadOnlySpan<Matrix4x4> inverseBindMatrices, ReadOnlySpan<Matrix4x4> rootParentTransforms = default,
        HumanoidRigProfile? profile = null)
    {
        var count = names.Length;
        if (count is 0 or > MaximumJoints)
            throw new ArgumentException($"A skeleton requires between 1 and {MaximumJoints} joints.", nameof(names));
        if (parents.Length != count || restPose.Length != count || inverseBindMatrices.Length != count ||
            (!rootParentTransforms.IsEmpty && rootParentTransforms.Length != count))
            throw new ArgumentException("Every joint requires a parent, a rest pose and an inverse bind matrix.");

        for (var joint = 0; joint < count; joint++)
        {
            if (string.IsNullOrWhiteSpace(names[joint]))
                throw new ArgumentException($"Joint {joint} requires a name.", nameof(names));
            if (parents[joint] < -1 || parents[joint] >= count || parents[joint] == joint)
                throw new ArgumentException($"Joint {joint} has an invalid parent {parents[joint]}.", nameof(parents));
            if (!IsValid(restPose[joint]))
                throw new ArgumentException($"Joint {joint} requires a finite rest pose with a non-zero rotation.", nameof(restPose));
            if (!IsFinite(inverseBindMatrices[joint]))
                throw new ArgumentException($"Joint {joint} has a non-finite inverse bind matrix.", nameof(inverseBindMatrices));
            if (!rootParentTransforms.IsEmpty && !IsFinite(rootParentTransforms[joint]))
                throw new ArgumentException($"Joint {joint} has a non-finite root parent transform.", nameof(rootParentTransforms));
        }

        _names = names.ToArray();
        _parents = parents.ToArray();
        _restPose = new JointTransform[count];
        for (var joint = 0; joint < count; joint++)
            _restPose[joint] = restPose[joint] with { Rotation = Quaternion.Normalize(restPose[joint].Rotation) };
        _inverseBindMatrices = inverseBindMatrices.ToArray();
        _rootParentTransforms = new Matrix4x4[count];
        for (var joint = 0; joint < count; joint++)
            _rootParentTransforms[joint] = rootParentTransforms.IsEmpty ? Matrix4x4.Identity : rootParentTransforms[joint];
        _evaluationOrder = CreateEvaluationOrder(_parents);
        _profile = profile;
        Layout = ComputeLayout(_names, _parents);
    }

    /// <summary>The <see cref="Layout"/> of a skeleton with these joints. A parent of -1 marks a root.</summary>
    public static ulong ComputeLayout(ReadOnlySpan<string> names, ReadOnlySpan<int> parents)
    {
        if (names.Length != parents.Length)
            throw new ArgumentException("Every joint requires a parent.", nameof(parents));

        // FNV-1a, so the value is the same in every process.
        const ulong prime = 1099511628211;
        var hash = 14695981039346656037;
        for (var joint = 0; joint < names.Length; joint++)
        {
            foreach (var character in names[joint])
                hash = (hash ^ character) * prime;
            // No character has this value, so names cannot run into each other.
            hash = (hash ^ (0x10000u + (uint)(parents[joint] + 1))) * prime;
        }
        return hash;
    }

    /// <summary>Resolves humanoid landmarks on first use without changing authored joint names.</summary>
    public HumanoidRig Humanoid => _humanoid ??
        LazyInitializer.EnsureInitialized(ref _humanoid, () => new HumanoidRig(this, _profile));

    public int JointCount => _names.Length;

    /// <summary>
    /// Identifies the joint names, order and hierarchy. Skeletons loaded from different files with the same joints have the same layout,
    /// even when their rest poses differ.
    /// </summary>
    public ulong Layout { get; }

    public ReadOnlySpan<string> Names => _names;
    public ReadOnlySpan<int> Parents => _parents;
    public ReadOnlySpan<JointTransform> RestPose => _restPose;
    public ReadOnlySpan<Matrix4x4> InverseBindMatrices => _inverseBindMatrices;

    /// <summary>Joint indices ordered so that every parent precedes its children.</summary>
    public ReadOnlySpan<int> EvaluationOrder => _evaluationOrder;

    /// <summary>The static model transform applied above a root joint. Identity for non-root joints.</summary>
    public Matrix4x4 GetRootParentTransform(int joint) => _parents[joint] < 0 ? _rootParentTransforms[joint] : Matrix4x4.Identity;

    public int IndexOf(string name) => Array.IndexOf(_names, name);

    private static int[] CreateEvaluationOrder(int[] parents)
    {
        // 0 = unvisited, 1 = on the current path, 2 = emitted.
        var state = new byte[parents.Length];
        var order = new int[parents.Length];
        var emitted = 0;
        Span<int> path = parents.Length <= 256 ? stackalloc int[parents.Length] : new int[parents.Length];
        for (var start = 0; start < parents.Length; start++)
        {
            var depth = 0;
            var joint = start;
            while (joint >= 0 && state[joint] == 0)
            {
                state[joint] = 1;
                path[depth++] = joint;
                joint = parents[joint];
            }
            if (joint >= 0 && state[joint] == 1)
                throw new ArgumentException($"The joint hierarchy contains a cycle through joint {joint}.", nameof(parents));
            while (depth > 0)
            {
                var next = path[--depth];
                state[next] = 2;
                order[emitted++] = next;
            }
        }
        return order;
    }

    internal static bool IsValid(in JointTransform transform)
    {
        var rotationLength = transform.Rotation.LengthSquared();
        return IsFinite(transform.Translation) && IsFinite(transform.Scale) &&
            float.IsFinite(rotationLength) && rotationLength > 1e-12f;
    }

    private static bool IsFinite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(in Matrix4x4 matrix)
    {
        for (var row = 0; row < 4; row++)
            for (var column = 0; column < 4; column++)
                if (!float.IsFinite(matrix[row, column]))
                    return false;
        return true;
    }
}
