using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>Configuration options for deterministic quadric-error mesh simplification.</summary>
public readonly record struct MeshSimplificationOptions()
{
    /// <summary>Target triangle ratio in (0, 1] relative to the input mesh when <see cref="TargetTriangleCount"/> is null.</summary>
    public float TargetRatio { get; init; } = 0.5f;

    /// <summary>Explicit target triangle count (&gt;= 1). When specified, overrides <see cref="TargetRatio"/>.</summary>
    public int? TargetTriangleCount { get; init; }

    /// <summary>Maximum allowed quadric collapse error (&gt;= 0 or positive infinity).</summary>
    public float MaxError { get; init; } = float.PositiveInfinity;

    /// <summary>Adds strong perpendicular constraint planes along boundary edges to preserve silhouettes.</summary>
    public bool PreserveBoundaries { get; init; } = true;

    /// <summary>Prevents collapsing across UV or normal discontinuities on position-coincident seam vertices.</summary>
    public bool PreserveUvSeams { get; init; } = true;

    /// <summary>Keeps boundary vertices strictly fixed at their original positions.</summary>
    public bool LockBorderVertices { get; init; }

    /// <summary>Runs post-transform vertex cache optimization and sequential compaction on the simplified output.</summary>
    public bool OptimizeVertexCache { get; init; } = true;

    /// <summary>Collapses edges onto one of their ends and returns the input vertices, so the output indices also work with the input mesh.</summary>
    internal bool KeepVertices { get; init; }

    internal void Validate()
    {
        if (!float.IsFinite(TargetRatio) || TargetRatio is <= 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(TargetRatio), "TargetRatio must be finite and in (0, 1].");
        if (TargetTriangleCount is < 1)
            throw new ArgumentOutOfRangeException(nameof(TargetTriangleCount), "TargetTriangleCount must be at least 1.");
        if (float.IsNaN(MaxError) || MaxError < 0f)
            throw new ArgumentOutOfRangeException(nameof(MaxError), "MaxError must be non-negative or positive infinity.");
    }
}

/// <summary>Output of a single mesh simplification pass.</summary>
public readonly record struct MeshSimplificationResult(
    MeshData Mesh,
    int InputTriangleCount,
    int OutputTriangleCount,
    float AchievedError);

/// <summary>
/// Deterministic, pure-C#, Native AOT-compatible Quadric Error Metrics (QEM) mesh simplifier for authoring-time LOD generation.
/// </summary>
public static class MeshSimplifier
{
    private const double BoundaryWeight = 100.0;
    private const double MinNormalDot = 0.2;
    private const double DegenerateAreaSq = 1e-18;

    private struct SymMatrix4
    {
        public double M00, M01, M02, M03;
        public double M11, M12, M13;
        public double M22, M23;
        public double M33;

        public static SymMatrix4 FromPlane(double a, double b, double c, double d, double weight = 1.0) => new()
        {
            M00 = a * a * weight,
            M01 = a * b * weight,
            M02 = a * c * weight,
            M03 = a * d * weight,
            M11 = b * b * weight,
            M12 = b * c * weight,
            M13 = b * d * weight,
            M22 = c * c * weight,
            M23 = c * d * weight,
            M33 = d * d * weight
        };

        public static SymMatrix4 Add(in SymMatrix4 left, in SymMatrix4 right) => new()
        {
            M00 = left.M00 + right.M00,
            M01 = left.M01 + right.M01,
            M02 = left.M02 + right.M02,
            M03 = left.M03 + right.M03,
            M11 = left.M11 + right.M11,
            M12 = left.M12 + right.M12,
            M13 = left.M13 + right.M13,
            M22 = left.M22 + right.M22,
            M23 = left.M23 + right.M23,
            M33 = left.M33 + right.M33
        };

        public readonly double Evaluate(double x, double y, double z) =>
            M00 * x * x + 2.0 * M01 * x * y + 2.0 * M02 * x * z + 2.0 * M03 * x +
            M11 * y * y + 2.0 * M12 * y * z + 2.0 * M13 * y +
            M22 * z * z + 2.0 * M23 * z +
            M33;

        public readonly bool TrySolveOptimal(out double x, out double y, out double z)
        {
            var c00 = M11 * M22 - M12 * M12;
            var c01 = M02 * M12 - M01 * M22;
            var c02 = M01 * M12 - M02 * M11;
            var det = M00 * c00 + M01 * c01 + M02 * c02;
            if (!double.IsFinite(det) || Math.Abs(det) < 1e-12)
            {
                x = y = z = 0.0;
                return false;
            }

            var c11 = M00 * M22 - M02 * M02;
            var c12 = M01 * M02 - M00 * M12;
            var c22 = M00 * M11 - M01 * M01;

            var invDet = 1.0 / det;
            var rx = -M03;
            var ry = -M13;
            var rz = -M23;

            x = (c00 * rx + c01 * ry + c02 * rz) * invDet;
            y = (c01 * rx + c11 * ry + c12 * rz) * invDet;
            z = (c02 * rx + c12 * ry + c22 * rz) * invDet;
            return double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z);
        }
    }

    private readonly record struct EdgeKey(int A, int B) : IComparable<EdgeKey>
    {
        public static EdgeKey Create(int u, int v) => u < v ? new EdgeKey(u, v) : new EdgeKey(v, u);

        public int CompareTo(EdgeKey other)
        {
            var cmp = A.CompareTo(other.A);
            return cmp != 0 ? cmp : B.CompareTo(other.B);
        }
    }

    private readonly record struct PriorityKey(double Error, int V0, int V1) : IComparable<PriorityKey>
    {
        public int CompareTo(PriorityKey other)
        {
            var cmp = Error.CompareTo(other.Error);
            if (cmp != 0)
                return cmp;
            cmp = V0.CompareTo(other.V0);
            return cmp != 0 ? cmp : V1.CompareTo(other.V1);
        }
    }

    private readonly record struct CollapseCandidate(
        int V0,
        int V1,
        int Rev0,
        int Rev1,
        double TargetX,
        double TargetY,
        double TargetZ,
        double EdgeT,
        double Error);

    private readonly record struct QuantizedPosition(double X, double Y, double Z)
    {
        public static QuantizedPosition From(float x, float y, float z) => new(
            Quantize(x),
            Quantize(y),
            Quantize(z));

        private static double Quantize(float value)
        {
            var rounded = Math.Round((double)value * 1_000_000.0);
            return rounded == 0.0 ? 0.0 : rounded;
        }
    }

    private struct WorkingTriangle
    {
        public int A, B, C;
        public uint MaterialIndex;
        public bool HasVertexNormals;
        public bool Alive;
    }

    /// <summary>Simplifies <paramref name="mesh"/> using quadric error metrics while preserving materials and topology.</summary>
    public static MeshSimplificationResult Simplify(MeshData mesh, in MeshSimplificationOptions options)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        options.Validate();

        var inputIndices = mesh.Indices.Span;
        var inputVertices = mesh.Vertices.Span;
        var inputPrimitives = mesh.Primitives.Span;
        var inputMaterials = mesh.Materials.Span;

        var inputTriangles = inputIndices.Length / 3;
        if (inputTriangles == 0)
            return new MeshSimplificationResult(mesh, 0, 0, 0f);
        var targetTriangles = options.TargetTriangleCount ?? Math.Max(1, (int)MathF.Round(inputTriangles * options.TargetRatio));
        targetTriangles = Math.Clamp(targetTriangles, 1, inputTriangles);

        if (targetTriangles >= inputTriangles)
            return new MeshSimplificationResult(mesh, inputTriangles, inputTriangles, 0f);

        var vertexCount = inputVertices.Length;
        var workVerts = new MeshVertex[vertexCount];
        inputVertices.CopyTo(workVerts);
        var alive = new bool[vertexCount];
        Array.Fill(alive, true);
        var locked = new bool[vertexCount];
        var isSeam = new bool[vertexCount];
        var revision = new int[vertexCount];
        var quadrics = new SymMatrix4[vertexCount];
        var vertexMaterials = new uint[vertexCount];
        var vertexMaterialMask = new byte[vertexCount]; // 0 = unassigned, 1 = single material, 2 = shared across materials
        var vertexTriangles = new List<int>[vertexCount];
        for (var v = 0; v < vertexCount; v++)
            vertexTriangles[v] = [];

        var triangles = new WorkingTriangle[inputTriangles];
        var edgeCounts = new Dictionary<EdgeKey, int>(inputTriangles * 2);
        var edgeFirstTri = new Dictionary<EdgeKey, int>(inputTriangles * 2);

        var triIndex = 0;
        for (var p = 0; p < inputPrimitives.Length; p++)
        {
            var prim = inputPrimitives[p];
            var end = (int)(prim.FirstIndex + prim.IndexCount);
            for (var i = (int)prim.FirstIndex; i + 2 < end; i += 3)
            {
                var a = (int)inputIndices[i];
                var b = (int)inputIndices[i + 1];
                var c = (int)inputIndices[i + 2];
                triangles[triIndex] = new WorkingTriangle
                {
                    A = a,
                    B = b,
                    C = c,
                    MaterialIndex = prim.MaterialIndex,
                    HasVertexNormals = prim.HasVertexNormals,
                    Alive = a != b && b != c && c != a
                };

                if (triangles[triIndex].Alive)
                {
                    MarkVertexMaterial(a, prim.MaterialIndex, vertexMaterials, vertexMaterialMask);
                    MarkVertexMaterial(b, prim.MaterialIndex, vertexMaterials, vertexMaterialMask);
                    MarkVertexMaterial(c, prim.MaterialIndex, vertexMaterials, vertexMaterialMask);

                    vertexTriangles[a].Add(triIndex);
                    vertexTriangles[b].Add(triIndex);
                    vertexTriangles[c].Add(triIndex);

                    AddTriangleQuadric(ref triangles[triIndex], workVerts, quadrics);
                    RecordEdge(EdgeKey.Create(a, b), triIndex, edgeCounts, edgeFirstTri);
                    RecordEdge(EdgeKey.Create(b, c), triIndex, edgeCounts, edgeFirstTri);
                    RecordEdge(EdgeKey.Create(c, a), triIndex, edgeCounts, edgeFirstTri);
                }

                triIndex++;
            }
        }

        // Sort edges once so boundary quadric accumulation and initial queue insertion are strictly deterministic.
        var sortedEdges = new List<EdgeKey>(edgeCounts.Keys);
        sortedEdges.Sort();

        // Detect boundary edges.
        foreach (var edge in sortedEdges)
        {
            if (edgeCounts[edge] != 1)
                continue;

            if (options.LockBorderVertices)
            {
                locked[edge.A] = true;
                locked[edge.B] = true;
            }
            if (options.PreserveBoundaries)
                AddBoundaryQuadric(edge, ref triangles[edgeFirstTri[edge]], workVerts, quadrics, BoundaryWeight);
        }

        // Detect position-coincident UV/normal seam vertices.
        if (options.PreserveUvSeams)
        {
            var positionGroups = new Dictionary<QuantizedPosition, List<int>>(vertexCount);
            for (var v = 0; v < vertexCount; v++)
            {
                ref readonly var vert = ref workVerts[v];
                var key = QuantizedPosition.From(vert.X, vert.Y, vert.Z);
                if (!positionGroups.TryGetValue(key, out var list))
                {
                    list = [];
                    positionGroups.Add(key, list);
                }
                list.Add(v);
            }

            foreach (var list in positionGroups.Values)
            {
                if (list.Count <= 1)
                    continue;
                var first = workVerts[list[0]];
                var hasSplit = false;
                for (var i = 1; i < list.Count; i++)
                {
                    var other = workVerts[list[i]];
                    if (MathF.Abs(other.U - first.U) > 1e-5f || MathF.Abs(other.V - first.V) > 1e-5f ||
                        MathF.Abs(other.NX - first.NX) > 1e-4f || MathF.Abs(other.NY - first.NY) > 1e-4f ||
                        MathF.Abs(other.NZ - first.NZ) > 1e-4f)
                    {
                        hasSplit = true;
                        break;
                    }
                }
                if (hasSplit)
                {
                    foreach (var v in list)
                        isSeam[v] = true;
                }
            }
        }

        var queue = new PriorityQueue<CollapseCandidate, PriorityKey>(edgeCounts.Count);
        foreach (var edge in sortedEdges)
            EnqueueCandidate(edge.A, edge.B, workVerts, quadrics, revision, locked, isSeam, vertexMaterials, vertexMaterialMask, options, queue);

        var liveTriangles = 0;
        for (var t = 0; t < triangles.Length; t++)
        {
            if (triangles[t].Alive)
                liveTriangles++;
        }

        var maxAchievedError = 0.0;
        var neighborScratch = new List<int>(16);

        while (liveTriangles > targetTriangles && queue.TryDequeue(out var candidate, out _))
        {
            var v0 = candidate.V0;
            var v1 = candidate.V1;
            if (!alive[v0] || !alive[v1] || revision[v0] != candidate.Rev0 || revision[v1] != candidate.Rev1)
                continue;
            if (candidate.Error > options.MaxError)
                break;

            if (!CanCollapse(v0, v1, candidate.TargetX, candidate.TargetY, candidate.TargetZ, triangles, vertexTriangles, workVerts))
                continue;

            var kept = v0;
            var removed = v1;
            if (options.KeepVertices && candidate.EdgeT > 0.5)
                (kept, removed) = (removed, kept);

            // Update surviving vertex position and attributes.
            var aVert = workVerts[kept];
            var bVert = workVerts[removed];
            if (!options.KeepVertices)
                workVerts[kept] = InterpolateVertex(aVert, bVert, candidate.TargetX, candidate.TargetY, candidate.TargetZ, (float)candidate.EdgeT);
            quadrics[kept] = SymMatrix4.Add(quadrics[kept], quadrics[removed]);
            locked[kept] |= locked[removed];
            isSeam[kept] |= isSeam[removed];
            if (vertexMaterialMask[removed] == 2 || (vertexMaterialMask[kept] == 1 && vertexMaterialMask[removed] == 1 && vertexMaterials[kept] != vertexMaterials[removed]))
                vertexMaterialMask[kept] = 2;
            alive[removed] = false;
            revision[kept]++;
            if (candidate.Error > maxAchievedError)
                maxAchievedError = candidate.Error;

            // Update triangles incident to removed vertex.
            var removedTris = vertexTriangles[removed];
            var keptTris = vertexTriangles[kept];
            for (var i = 0; i < removedTris.Count; i++)
            {
                var tIdx = removedTris[i];
                ref var tri = ref triangles[tIdx];
                if (!tri.Alive)
                    continue;

                if (ContainsVertex(in tri, kept))
                {
                    tri.Alive = false;
                    liveTriangles--;
                    continue;
                }

                if (tri.A == removed) tri.A = kept;
                else if (tri.B == removed) tri.B = kept;
                else if (tri.C == removed) tri.C = kept;

                if (tri.A == tri.B || tri.B == tri.C || tri.C == tri.A)
                {
                    tri.Alive = false;
                    liveTriangles--;
                    continue;
                }

                keptTris.Add(tIdx);
            }
            removedTris.Clear();

            // Prune dead triangles from kept vertex and gather unique sorted neighbors.
            neighborScratch.Clear();
            var write = 0;
            for (var i = 0; i < keptTris.Count; i++)
            {
                var tIdx = keptTris[i];
                ref readonly var tri = ref triangles[tIdx];
                if (!tri.Alive)
                    continue;
                keptTris[write++] = tIdx;
                if (tri.A != kept) AddUniqueSorted(neighborScratch, tri.A);
                if (tri.B != kept) AddUniqueSorted(neighborScratch, tri.B);
                if (tri.C != kept) AddUniqueSorted(neighborScratch, tri.C);
            }
            if (write < keptTris.Count)
                keptTris.RemoveRange(write, keptTris.Count - write);

            for (var i = 0; i < neighborScratch.Count; i++)
            {
                var neighbor = neighborScratch[i];
                if (alive[neighbor])
                    EnqueueCandidate(kept, neighbor, workVerts, quadrics, revision, locked, isSeam, vertexMaterials, vertexMaterialMask, options, queue);
            }
        }

        // Rebuild primitives grouped by material index (preserving source primitive ordering by material).
        var materialOrder = new List<uint>(inputPrimitives.Length);
        var materialNormals = new Dictionary<uint, bool>(inputPrimitives.Length);
        for (var p = 0; p < inputPrimitives.Length; p++)
        {
            var matIdx = inputPrimitives[p].MaterialIndex;
            if (!materialNormals.ContainsKey(matIdx))
            {
                materialOrder.Add(matIdx);
                materialNormals[matIdx] = inputPrimitives[p].HasVertexNormals;
            }
            else
            {
                materialNormals[matIdx] &= inputPrimitives[p].HasVertexNormals;
            }
        }

        var buckets = new Dictionary<uint, List<uint>>(materialOrder.Count);
        foreach (var matIdx in materialOrder)
            buckets[matIdx] = [];

        var outputTriangles = 0;
        for (var t = 0; t < triangles.Length; t++)
        {
            ref readonly var tri = ref triangles[t];
            if (!tri.Alive || tri.A == tri.B || tri.B == tri.C || tri.C == tri.A)
                continue;
            var bucket = buckets[tri.MaterialIndex];
            bucket.Add((uint)tri.A);
            bucket.Add((uint)tri.B);
            bucket.Add((uint)tri.C);
            outputTriangles++;
        }

        if (outputTriangles == 0)
            return new MeshSimplificationResult(mesh, inputTriangles, inputTriangles, 0f);

        var newIndices = new uint[outputTriangles * 3];
        var newPrimitives = new List<MeshPrimitive>(materialOrder.Count);
        var cursor = 0u;
        foreach (var matIdx in materialOrder)
        {
            var bucket = buckets[matIdx];
            if (bucket.Count == 0)
                continue;
            var slice = newIndices.AsSpan((int)cursor, bucket.Count);
            if (options.OptimizeVertexCache && bucket.Count >= 6)
            {
                var src = bucket.ToArray();
                MeshVertexCacheOptimizer.OptimizeIndices(src, vertexCount, slice);
            }
            else
            {
                bucket.CopyTo(slice);
            }
            newPrimitives.Add(new MeshPrimitive(cursor, (uint)bucket.Count, matIdx, materialNormals[matIdx]));
            cursor += (uint)bucket.Count;
        }

        var outputVertices = workVerts;
        if (!options.KeepVertices)
        {
            outputVertices = new MeshVertex[vertexCount];
            var usedVertexCount = MeshVertexCacheOptimizer.CompactVertices<MeshVertex>(workVerts, newIndices, outputVertices);
            Array.Resize(ref outputVertices, usedVertexCount);
        }

        var resultMesh = MeshData.CreateFromOwnedArrays(
            mesh.Name,
            outputVertices,
            newIndices,
            newPrimitives.ToArray(),
            inputMaterials.ToArray(),
            mesh.MemoryCategory);

        return new MeshSimplificationResult(resultMesh, inputTriangles, outputTriangles, (float)Math.Max(0.0, maxAchievedError));
    }

    /// <summary>Generates a sequence of simplified meshes for each target ratio in <paramref name="targetRatios"/>.</summary>
    public static MeshSimplificationResult[] GenerateLodChain(
        MeshData baseMesh,
        ReadOnlySpan<float> targetRatios,
        MeshSimplificationOptions? baseOptions = null)
    {
        ArgumentNullException.ThrowIfNull(baseMesh);
        if (targetRatios.IsEmpty)
            return [];

        var template = baseOptions ?? new MeshSimplificationOptions();
        var results = new MeshSimplificationResult[targetRatios.Length];
        var current = baseMesh;
        var baseTriangleCount = baseMesh.Indices.Length / 3;
        var previousOutputCount = baseTriangleCount;
        var maxError = 0f;

        for (var i = 0; i < targetRatios.Length; i++)
        {
            var ratio = targetRatios[i];
            if (!float.IsFinite(ratio) || ratio is <= 0f or > 1f)
                throw new ArgumentOutOfRangeException(nameof(targetRatios), $"LOD ratio at index {i} must be finite and in (0, 1].");

            var desiredCount = Math.Max(1, (int)MathF.Round(baseTriangleCount * ratio));
            desiredCount = Math.Min(desiredCount, previousOutputCount);
            var stepOptions = template with
            {
                TargetRatio = ratio,
                TargetTriangleCount = desiredCount
            };
            var step = Simplify(current, in stepOptions);
            maxError = MathF.Max(maxError, step.AchievedError);
            results[i] = new MeshSimplificationResult(
                step.Mesh,
                baseTriangleCount,
                step.OutputTriangleCount,
                maxError);
            current = step.Mesh;
            previousOutputCount = step.OutputTriangleCount;
        }

        return results;
    }

    private static void MarkVertexMaterial(int v, uint materialIndex, uint[] vertexMaterials, byte[] vertexMaterialMask)
    {
        if (vertexMaterialMask[v] == 0)
        {
            vertexMaterials[v] = materialIndex;
            vertexMaterialMask[v] = 1;
        }
        else if (vertexMaterialMask[v] == 1 && vertexMaterials[v] != materialIndex)
        {
            vertexMaterialMask[v] = 2;
        }
    }

    private static void RecordEdge(EdgeKey edge, int triIndex, Dictionary<EdgeKey, int> counts, Dictionary<EdgeKey, int> firstTri)
    {
        if (counts.TryGetValue(edge, out var count))
        {
            counts[edge] = count + 1;
        }
        else
        {
            counts[edge] = 1;
            firstTri[edge] = triIndex;
        }
    }

    private static void AddTriangleQuadric(ref WorkingTriangle tri, MeshVertex[] vertices, SymMatrix4[] quadrics)
    {
        ref readonly var v0 = ref vertices[tri.A];
        ref readonly var v1 = ref vertices[tri.B];
        ref readonly var v2 = ref vertices[tri.C];

        var e1x = (double)v1.X - v0.X;
        var e1y = (double)v1.Y - v0.Y;
        var e1z = (double)v1.Z - v0.Z;
        var e2x = (double)v2.X - v0.X;
        var e2y = (double)v2.Y - v0.Y;
        var e2z = (double)v2.Z - v0.Z;

        var nx = e1y * e2z - e1z * e2y;
        var ny = e1z * e2x - e1x * e2z;
        var nz = e1x * e2y - e1y * e2x;
        var lenSq = nx * nx + ny * ny + nz * nz;
        if (lenSq < DegenerateAreaSq)
            return;

        var invLen = 1.0 / Math.Sqrt(lenSq);
        nx *= invLen;
        ny *= invLen;
        nz *= invLen;
        var d = -(nx * v0.X + ny * v0.Y + nz * v0.Z);
        var q = SymMatrix4.FromPlane(nx, ny, nz, d);

        quadrics[tri.A] = SymMatrix4.Add(quadrics[tri.A], q);
        quadrics[tri.B] = SymMatrix4.Add(quadrics[tri.B], q);
        quadrics[tri.C] = SymMatrix4.Add(quadrics[tri.C], q);
    }

    private static void AddBoundaryQuadric(EdgeKey edge, ref WorkingTriangle tri, MeshVertex[] vertices, SymMatrix4[] quadrics, double weight)
    {
        ref readonly var va = ref vertices[edge.A];
        ref readonly var vb = ref vertices[edge.B];
        var thirdIdx = tri.A != edge.A && tri.A != edge.B ? tri.A : tri.B != edge.A && tri.B != edge.B ? tri.B : tri.C;
        ref readonly var vc = ref vertices[thirdIdx];

        var ex = (double)vb.X - va.X;
        var ey = (double)vb.Y - va.Y;
        var ez = (double)vb.Z - va.Z;
        var fx = (double)vc.X - va.X;
        var fy = (double)vc.Y - va.Y;
        var fz = (double)vc.Z - va.Z;

        var fnx = ey * fz - ez * fy;
        var fny = ez * fx - ex * fz;
        var fnz = ex * fy - ey * fx;

        // Perpendicular plane normal containing the boundary edge.
        var pnx = ey * fnz - ez * fny;
        var pny = ez * fnx - ex * fnz;
        var pnz = ex * fny - ey * fnx;
        var lenSq = pnx * pnx + pny * pny + pnz * pnz;
        if (lenSq < DegenerateAreaSq)
            return;

        var invLen = 1.0 / Math.Sqrt(lenSq);
        pnx *= invLen;
        pny *= invLen;
        pnz *= invLen;
        var d = -(pnx * va.X + pny * va.Y + pnz * va.Z);
        var q = SymMatrix4.FromPlane(pnx, pny, pnz, d, weight);

        quadrics[edge.A] = SymMatrix4.Add(quadrics[edge.A], q);
        quadrics[edge.B] = SymMatrix4.Add(quadrics[edge.B], q);
    }

    private static void EnqueueCandidate(
        int u,
        int v,
        MeshVertex[] vertices,
        SymMatrix4[] quadrics,
        int[] revision,
        bool[] locked,
        bool[] isSeam,
        uint[] vertexMaterials,
        byte[] vertexMaterialMask,
        in MeshSimplificationOptions options,
        PriorityQueue<CollapseCandidate, PriorityKey> queue)
    {
        if (u == v)
            return;

        // Do not collapse across different materials.
        if (vertexMaterialMask[u] == 2 || vertexMaterialMask[v] == 2)
            return;
        if (vertexMaterialMask[u] == 1 && vertexMaterialMask[v] == 1 && vertexMaterials[u] != vertexMaterials[v])
            return;

        // Do not collapse two locked vertices together.
        if (locked[u] && locked[v])
            return;

        // Preserve UV/normal seams: disallow collapsing across seam boundaries unless both are unlocked non-seams.
        if (options.PreserveUvSeams && (isSeam[u] || isSeam[v]))
            return;

        var v0 = Math.Min(u, v);
        var v1 = Math.Max(u, v);
        var q = SymMatrix4.Add(quadrics[v0], quadrics[v1]);
        ref readonly var p0 = ref vertices[v0];
        ref readonly var p1 = ref vertices[v1];

        double tx, ty, tz, error;
        double? forcedEdgeT = null;
        if (locked[v0])
        {
            tx = p0.X; ty = p0.Y; tz = p0.Z;
            error = Math.Max(0.0, q.Evaluate(tx, ty, tz));
            forcedEdgeT = 0.0;
        }
        else if (locked[v1])
        {
            tx = p1.X; ty = p1.Y; tz = p1.Z;
            error = Math.Max(0.0, q.Evaluate(tx, ty, tz));
            forcedEdgeT = 1.0;
        }
        else if (options.KeepVertices)
        {
            var e0 = Math.Max(0.0, q.Evaluate(p0.X, p0.Y, p0.Z));
            var e1 = Math.Max(0.0, q.Evaluate(p1.X, p1.Y, p1.Z));
            forcedEdgeT = e0 <= e1 ? 0.0 : 1.0;
            ref readonly var end = ref e0 <= e1 ? ref p0 : ref p1;
            tx = end.X; ty = end.Y; tz = end.Z;
            error = Math.Min(e0, e1);
        }
        else if (q.TrySolveOptimal(out var ox, out var oy, out var oz))
        {
            tx = ox; ty = oy; tz = oz;
            error = Math.Max(0.0, q.Evaluate(tx, ty, tz));
            // Fallback if the optimal point wanders far beyond the edge segment.
            var edgeLenSq = DistanceSq(p0.X, p0.Y, p0.Z, p1.X, p1.Y, p1.Z);
            var midX = 0.5 * (p0.X + p1.X);
            var midY = 0.5 * (p0.Y + p1.Y);
            var midZ = 0.5 * (p0.Z + p1.Z);
            if (edgeLenSq > 0.0 && DistanceSq(tx, ty, tz, midX, midY, midZ) > edgeLenSq * 4.0)
                ChooseBestEndpointOrMidpoint(in q, in p0, in p1, out tx, out ty, out tz, out error);
        }
        else
        {
            ChooseBestEndpointOrMidpoint(in q, in p0, in p1, out tx, out ty, out tz, out error);
        }

        if (!double.IsFinite(error) || error > options.MaxError)
            return;

        double edgeT;
        if (forcedEdgeT is { } lockedT)
        {
            edgeT = lockedT;
        }
        else
        {
            var dx = (double)p1.X - p0.X;
            var dy = (double)p1.Y - p0.Y;
            var dz = (double)p1.Z - p0.Z;
            var lenSq = dx * dx + dy * dy + dz * dz;
            edgeT = lenSq > 1e-18
                ? Math.Clamp(((tx - p0.X) * dx + (ty - p0.Y) * dy + (tz - p0.Z) * dz) / lenSq, 0.0, 1.0)
                : 0.5;
        }

        queue.Enqueue(
            new CollapseCandidate(v0, v1, revision[v0], revision[v1], tx, ty, tz, edgeT, error),
            new PriorityKey(error, v0, v1));
    }

    private static void ChooseBestEndpointOrMidpoint(
        in SymMatrix4 q,
        in MeshVertex p0,
        in MeshVertex p1,
        out double tx,
        out double ty,
        out double tz,
        out double error)
    {
        var e0 = Math.Max(0.0, q.Evaluate(p0.X, p0.Y, p0.Z));
        var e1 = Math.Max(0.0, q.Evaluate(p1.X, p1.Y, p1.Z));
        var mx = 0.5 * (p0.X + p1.X);
        var my = 0.5 * (p0.Y + p1.Y);
        var mz = 0.5 * (p0.Z + p1.Z);
        var em = Math.Max(0.0, q.Evaluate(mx, my, mz));

        if (e0 <= e1 && e0 <= em)
        {
            tx = p0.X; ty = p0.Y; tz = p0.Z; error = e0;
        }
        else if (e1 <= em)
        {
            tx = p1.X; ty = p1.Y; tz = p1.Z; error = e1;
        }
        else
        {
            tx = mx; ty = my; tz = mz; error = em;
        }
    }

    private static bool CanCollapse(
        int v0,
        int v1,
        double tx,
        double ty,
        double tz,
        WorkingTriangle[] triangles,
        List<int>[] vertexTriangles,
        MeshVertex[] vertices)
    {
        if (!HasValidLinkCondition(v0, v1, triangles, vertexTriangles[v0], vertexTriangles[v1]))
            return false;
        if (!CheckNoFlip(v0, v1, tx, ty, tz, triangles, vertexTriangles[v0], vertices))
            return false;
        if (!CheckNoFlip(v1, v0, tx, ty, tz, triangles, vertexTriangles[v1], vertices))
            return false;
        return true;
    }

    // Ensures every common neighbor w != v0, v1 belongs to a live triangle (v0, v1, w),
    // preventing edge collapses from pinching separate sheets or introducing non-manifold edges.
    private static bool HasValidLinkCondition(
        int v0,
        int v1,
        WorkingTriangle[] triangles,
        List<int> incident0,
        List<int> incident1)
    {
        if (incident0.Count > 32 || incident1.Count > 32)
        {
            var shared = new HashSet<int>();
            var neighbors1 = new HashSet<int>();
            for (var i = 0; i < incident1.Count; i++)
            {
                ref readonly var tri = ref triangles[incident1[i]];
                if (!tri.Alive)
                    continue;
                if (ContainsVertex(in tri, v0))
                {
                    var w = tri.A != v0 && tri.A != v1 ? tri.A : tri.B != v0 && tri.B != v1 ? tri.B : tri.C;
                    shared.Add(w);
                }
                else
                {
                    if (tri.A != v1) neighbors1.Add(tri.A);
                    if (tri.B != v1) neighbors1.Add(tri.B);
                    if (tri.C != v1) neighbors1.Add(tri.C);
                }
            }
            for (var i = 0; i < incident0.Count; i++)
            {
                ref readonly var tri = ref triangles[incident0[i]];
                if (!tri.Alive || ContainsVertex(in tri, v1))
                    continue;
                if (tri.A != v0 && neighbors1.Contains(tri.A) && !shared.Contains(tri.A)) return false;
                if (tri.B != v0 && neighbors1.Contains(tri.B) && !shared.Contains(tri.B)) return false;
                if (tri.C != v0 && neighbors1.Contains(tri.C) && !shared.Contains(tri.C)) return false;
            }
            return true;
        }

        for (var i = 0; i < incident0.Count; i++)
        {
            ref readonly var tri0 = ref triangles[incident0[i]];
            if (!tri0.Alive || ContainsVertex(in tri0, v1))
                continue;

            var u0 = tri0.A == v0 ? tri0.B : tri0.A;
            var u1 = tri0.C == v0 ? tri0.B : tri0.C;
            if (IsUnsharedCommonNeighbor(u0, v0, v1, triangles, incident1) ||
                IsUnsharedCommonNeighbor(u1, v0, v1, triangles, incident1))
                return false;
        }
        return true;
    }

    private static bool IsUnsharedCommonNeighbor(
        int candidate,
        int v0,
        int v1,
        WorkingTriangle[] triangles,
        List<int> incident1)
    {
        var adjacentToV1 = false;
        for (var i = 0; i < incident1.Count; i++)
        {
            ref readonly var tri = ref triangles[incident1[i]];
            if (!tri.Alive || !ContainsVertex(in tri, candidate))
                continue;
            if (ContainsVertex(in tri, v0))
                return false;
            adjacentToV1 = true;
        }
        return adjacentToV1;
    }

    private static bool CheckNoFlip(
        int moving,
        int other,
        double tx,
        double ty,
        double tz,
        WorkingTriangle[] triangles,
        List<int> incident,
        MeshVertex[] vertices)
    {
        for (var i = 0; i < incident.Count; i++)
        {
            ref readonly var tri = ref triangles[incident[i]];
            if (!tri.Alive || ContainsVertex(in tri, other))
                continue;

            GetTrianglePositions(in tri, vertices, out var ax, out var ay, out var az, out var bx, out var by, out var bz, out var cx, out var cy, out var cz);
            ComputeNormal(ax, ay, az, bx, by, bz, cx, cy, cz, out var onx, out var ony, out var onz, out var oldLenSq);

            if (tri.A == moving) { ax = tx; ay = ty; az = tz; }
            else if (tri.B == moving) { bx = tx; by = ty; bz = tz; }
            else if (tri.C == moving) { cx = tx; cy = ty; cz = tz; }

            ComputeNormal(ax, ay, az, bx, by, bz, cx, cy, cz, out var nnx, out var nny, out var nnz, out var newLenSq);
            if (newLenSq < DegenerateAreaSq)
                return false;

            if (oldLenSq >= DegenerateAreaSq)
            {
                var dot = onx * nnx + ony * nny + onz * nnz;
                if (dot <= MinNormalDot)
                    return false;
            }
        }
        return true;
    }

    private static void GetTrianglePositions(
        in WorkingTriangle tri,
        MeshVertex[] vertices,
        out double ax, out double ay, out double az,
        out double bx, out double by, out double bz,
        out double cx, out double cy, out double cz)
    {
        ref readonly var a = ref vertices[tri.A];
        ref readonly var b = ref vertices[tri.B];
        ref readonly var c = ref vertices[tri.C];
        ax = a.X; ay = a.Y; az = a.Z;
        bx = b.X; by = b.Y; bz = b.Z;
        cx = c.X; cy = c.Y; cz = c.Z;
    }

    private static void ComputeNormal(
        double ax, double ay, double az,
        double bx, double by, double bz,
        double cx, double cy, double cz,
        out double nx, out double ny, out double nz,
        out double lenSq)
    {
        var e1x = bx - ax; var e1y = by - ay; var e1z = bz - az;
        var e2x = cx - ax; var e2y = cy - ay; var e2z = cz - az;
        nx = e1y * e2z - e1z * e2y;
        ny = e1z * e2x - e1x * e2z;
        nz = e1x * e2y - e1y * e2x;
        lenSq = nx * nx + ny * ny + nz * nz;
        if (lenSq >= DegenerateAreaSq)
        {
            var inv = 1.0 / Math.Sqrt(lenSq);
            nx *= inv;
            ny *= inv;
            nz *= inv;
        }
    }

    private static MeshVertex InterpolateVertex(in MeshVertex a, in MeshVertex b, double x, double y, double z, float t)
    {
        var inv = 1f - t;
        var r = a.R * inv + b.R * t;
        var g = a.G * inv + b.G * t;
        var bl = a.B * inv + b.B * t;
        var u = a.U * inv + b.U * t;
        var v = a.V * inv + b.V * t;

        var nx = a.NX * inv + b.NX * t;
        var ny = a.NY * inv + b.NY * t;
        var nz = a.NZ * inv + b.NZ * t;
        var nLenSq = nx * nx + ny * ny + nz * nz;
        if (nLenSq >= 1e-12f && float.IsFinite(nLenSq))
        {
            var nInv = 1f / MathF.Sqrt(nLenSq);
            nx *= nInv;
            ny *= nInv;
            nz *= nInv;
        }
        else
        {
            nx = a.NX;
            ny = a.NY;
            nz = a.NZ;
        }

        var tx = a.TX * inv + b.TX * t;
        var ty = a.TY * inv + b.TY * t;
        var tz = a.TZ * inv + b.TZ * t;
        var tLenSq = tx * tx + ty * ty + tz * tz;
        if (tLenSq >= 1e-12f && float.IsFinite(tLenSq))
        {
            var tInv = 1f / MathF.Sqrt(tLenSq);
            tx *= tInv;
            ty *= tInv;
            tz *= tInv;
        }
        else
        {
            tx = a.TX;
            ty = a.TY;
            tz = a.TZ;
        }

        var tw = t <= 0.5f ? a.TW : b.TW;
        return new MeshVertex((float)x, (float)y, (float)z, r, g, bl, nx, ny, nz, u, v, tx, ty, tz, tw);
    }

    private static bool ContainsVertex(in WorkingTriangle tri, int v) =>
        tri.A == v || tri.B == v || tri.C == v;

    private static double DistanceSq(double ax, double ay, double az, double bx, double by, double bz)
    {
        var dx = ax - bx;
        var dy = ay - by;
        var dz = az - bz;
        return dx * dx + dy * dy + dz * dz;
    }

    private static void AddUniqueSorted(List<int> list, int value)
    {
        var idx = list.BinarySearch(value);
        if (idx < 0)
            list.Insert(~idx, value);
    }
}
