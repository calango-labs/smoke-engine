using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Abstractions;

/// <summary>Per-vertex displacement deltas for a single morph target in bind space.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct MorphTargetDelta
{
    public readonly float DX;
    public readonly float DY;
    public readonly float DZ;
    public readonly float DNX;
    public readonly float DNY;
    public readonly float DNZ;
    public readonly float DTX;
    public readonly float DTY;
    public readonly float DTZ;

    public MorphTargetDelta(Vector3 positionDelta, Vector3 normalDelta = default, Vector3 tangentDelta = default)
    {
        DX = positionDelta.X;
        DY = positionDelta.Y;
        DZ = positionDelta.Z;
        DNX = normalDelta.X;
        DNY = normalDelta.Y;
        DNZ = normalDelta.Z;
        DTX = tangentDelta.X;
        DTY = tangentDelta.Y;
        DTZ = tangentDelta.Z;
    }

    public bool IsFinite =>
        float.IsFinite(DX) && float.IsFinite(DY) && float.IsFinite(DZ) &&
        float.IsFinite(DNX) && float.IsFinite(DNY) && float.IsFinite(DNZ) &&
        float.IsFinite(DTX) && float.IsFinite(DTY) && float.IsFinite(DTZ);

    public bool HasNormalDelta => DNX != 0f || DNY != 0f || DNZ != 0f;
    public bool HasTangentDelta => DTX != 0f || DTY != 0f || DTZ != 0f;
}

/// <summary>A single named morph target containing one displacement delta per mesh vertex.</summary>
public sealed class MorphTarget
{
    private readonly MorphTargetDelta[] _deltas;

    public MorphTarget(string name, MorphTargetDelta[] deltas)
        : this(name, deltas, takeOwnership: false)
    {
    }

    /// <summary>Creates a morph target by taking ownership of <paramref name="deltas"/>, avoiding a second copy.</summary>
    public static MorphTarget CreateFromOwnedArray(string name, MorphTargetDelta[] deltas) =>
        new(name, deltas, takeOwnership: true);

    private MorphTarget(string name, MorphTargetDelta[] deltas, bool takeOwnership)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(deltas);
        if (deltas.Length == 0)
            throw new ArgumentException("A morph target must contain at least one vertex delta.", nameof(deltas));

        var hasNormals = false;
        var hasTangents = false;
        for (var i = 0; i < deltas.Length; i++)
        {
            if (!deltas[i].IsFinite)
                throw new ArgumentException($"Morph target '{name}' contains a non-finite delta at vertex {i}.", nameof(deltas));
            hasNormals |= deltas[i].HasNormalDelta;
            hasTangents |= deltas[i].HasTangentDelta;
        }

        Name = name;
        _deltas = takeOwnership ? deltas : (MorphTargetDelta[])deltas.Clone();
        HasNormalDeltas = hasNormals;
        HasTangentDeltas = hasTangents;
    }

    public string Name { get; }
    public ReadOnlyMemory<MorphTargetDelta> Deltas => _deltas;
    public bool HasNormalDeltas { get; }
    public bool HasTangentDeltas { get; }
}

/// <summary>Collection of morph targets and default weights bound to a mesh's vertex count.</summary>
public sealed class MorphTargetSet
{
    /// <summary>Upper bound on morph targets per mesh.</summary>
    public const int MaximumTargets = 64;

    private const float WeightEpsilon = 1e-6f;

    private readonly MorphTarget[] _targets;
    private readonly float[] _defaultWeights;

    public MorphTargetSet(int vertexCount, MorphTarget[] targets, float[]? defaultWeights = null)
        : this(vertexCount, targets, defaultWeights, takeOwnership: false)
    {
    }

    /// <summary>Creates a morph target set by taking ownership of the supplied arrays.</summary>
    public static MorphTargetSet CreateFromOwnedArrays(int vertexCount, MorphTarget[] targets, float[]? defaultWeights = null) =>
        new(vertexCount, targets, defaultWeights, takeOwnership: true);

    private MorphTargetSet(int vertexCount, MorphTarget[] targets, float[]? defaultWeights, bool takeOwnership)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(vertexCount, 0);
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Length is <= 0 or > MaximumTargets)
            throw new ArgumentOutOfRangeException(nameof(targets), $"A morph target set requires between 1 and {MaximumTargets} targets.");

        for (var i = 0; i < targets.Length; i++)
        {
            var target = targets[i] ?? throw new ArgumentException($"Morph target {i} must not be null.", nameof(targets));
            if (target.Deltas.Length != vertexCount)
                throw new ArgumentException($"Morph target '{target.Name}' has {target.Deltas.Length} deltas, expected {vertexCount}.", nameof(targets));
        }

        float[] resolvedWeights;
        if (defaultWeights is null)
        {
            resolvedWeights = new float[targets.Length];
        }
        else
        {
            if (defaultWeights.Length > targets.Length)
                throw new ArgumentException($"Default weights length ({defaultWeights.Length}) exceeds target count ({targets.Length}).", nameof(defaultWeights));
            for (var i = 0; i < defaultWeights.Length; i++)
            {
                if (!float.IsFinite(defaultWeights[i]))
                    throw new ArgumentException($"Default weight {i} must be finite.", nameof(defaultWeights));
            }
            if (takeOwnership && defaultWeights.Length == targets.Length)
            {
                resolvedWeights = defaultWeights;
            }
            else
            {
                resolvedWeights = new float[targets.Length];
                defaultWeights.CopyTo(resolvedWeights, 0);
            }
        }

        VertexCount = vertexCount;
        _targets = takeOwnership ? targets : (MorphTarget[])targets.Clone();
        _defaultWeights = resolvedWeights;
    }

    public int VertexCount { get; }
    public int TargetCount => _targets.Length;
    public ReadOnlyMemory<MorphTarget> Targets => _targets;
    public ReadOnlyMemory<float> DefaultWeights => _defaultWeights;

    /// <summary>Evaluates blended vertices into <paramref name="destination"/> with zero heap allocations.</summary>
    public void Evaluate(ReadOnlySpan<MeshVertex> baseVertices, ReadOnlySpan<float> weights, Span<MeshVertex> destination)
    {
        if (baseVertices.Length != VertexCount)
            throw new ArgumentException($"Expected {VertexCount} base vertices, got {baseVertices.Length}.", nameof(baseVertices));
        if (destination.Length < VertexCount)
            throw new ArgumentException($"Destination span must hold at least {VertexCount} vertices.", nameof(destination));

        var weightCount = Math.Min(weights.Length, _targets.Length);
        var hasActiveTarget = false;
        var renormalizeNormals = false;
        var renormalizeTangents = false;
        for (var t = 0; t < weightCount; t++)
        {
            var weight = weights[t];
            if (!float.IsFinite(weight))
                throw new ArgumentException($"Morph weight {t} must be finite.", nameof(weights));
            if (MathF.Abs(weight) <= WeightEpsilon)
                continue;
            hasActiveTarget = true;
            renormalizeNormals |= _targets[t].HasNormalDeltas;
            renormalizeTangents |= _targets[t].HasTangentDeltas;
        }

        if (!hasActiveTarget)
        {
            baseVertices.CopyTo(destination);
            return;
        }
        if ((renormalizeNormals || renormalizeTangents) && baseVertices.Overlaps(destination))
            throw new ArgumentException("Base vertices and destination spans must not overlap when renormalizing morph target normals or tangents.", nameof(destination));

        baseVertices.CopyTo(destination);

        for (var t = 0; t < weightCount; t++)
        {
            var weight = weights[t];
            if (MathF.Abs(weight) <= WeightEpsilon)
                continue;

            var deltas = _targets[t].Deltas.Span;
            var hasNormals = _targets[t].HasNormalDeltas;
            var hasTangents = _targets[t].HasTangentDeltas;
            for (var v = 0; v < VertexCount; v++)
            {
                ref readonly var delta = ref deltas[v];
                var current = destination[v];
                var x = current.X + delta.DX * weight;
                var y = current.Y + delta.DY * weight;
                var z = current.Z + delta.DZ * weight;
                var nx = hasNormals ? current.NX + delta.DNX * weight : current.NX;
                var ny = hasNormals ? current.NY + delta.DNY * weight : current.NY;
                var nz = hasNormals ? current.NZ + delta.DNZ * weight : current.NZ;
                var tx = hasTangents ? current.TX + delta.DTX * weight : current.TX;
                var ty = hasTangents ? current.TY + delta.DTY * weight : current.TY;
                var tz = hasTangents ? current.TZ + delta.DTZ * weight : current.TZ;
                destination[v] = new MeshVertex(x, y, z, current.R, current.G, current.B,
                    nx, ny, nz, current.U, current.V, tx, ty, tz, current.TW);
            }
        }

        if (!renormalizeNormals && !renormalizeTangents)
            return;

        for (var v = 0; v < VertexCount; v++)
        {
            var current = destination[v];
            var nx = current.NX;
            var ny = current.NY;
            var nz = current.NZ;
            if (renormalizeNormals)
            {
                var nLenSq = nx * nx + ny * ny + nz * nz;
                if (nLenSq >= 1e-12f && float.IsFinite(nLenSq))
                {
                    var inv = 1f / MathF.Sqrt(nLenSq);
                    nx *= inv;
                    ny *= inv;
                    nz *= inv;
                }
                else
                {
                    nx = baseVertices[v].NX;
                    ny = baseVertices[v].NY;
                    nz = baseVertices[v].NZ;
                }
            }

            var tx = current.TX;
            var ty = current.TY;
            var tz = current.TZ;
            if (renormalizeTangents)
            {
                var tLenSq = tx * tx + ty * ty + tz * tz;
                if (tLenSq >= 1e-12f && float.IsFinite(tLenSq))
                {
                    var inv = 1f / MathF.Sqrt(tLenSq);
                    tx *= inv;
                    ty *= inv;
                    tz *= inv;
                }
                else
                {
                    tx = baseVertices[v].TX;
                    ty = baseVertices[v].TY;
                    tz = baseVertices[v].TZ;
                }
            }

            destination[v] = new MeshVertex(current.X, current.Y, current.Z, current.R, current.G, current.B,
                nx, ny, nz, current.U, current.V, tx, ty, tz, current.TW);
        }
    }

    /// <summary>Returns a new <see cref="MeshData"/> with evaluated vertices, preserving indices, primitives and materials.</summary>
    public MeshData ApplyToMesh(MeshData baseMesh, ReadOnlySpan<float> weights)
    {
        ArgumentNullException.ThrowIfNull(baseMesh);
        var vertices = new MeshVertex[VertexCount];
        Evaluate(baseMesh.Vertices.Span, weights, vertices);
        return MeshData.CreateFromOwnedArrays(
            baseMesh.Name,
            vertices,
            baseMesh.Indices.ToArray(),
            baseMesh.Primitives.ToArray(),
            baseMesh.Materials.ToArray(),
            baseMesh.MemoryCategory).WithMorphTargets(this);
    }
}
