using Smoke.Assets;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class MeshSimplifierTests
{
    private static MeshData CreateSubdividedGrid(int segments, bool bumpCenter = true)
    {
        var side = segments + 1;
        var vertices = new MeshVertex[side * side];
        for (var z = 0; z < side; z++)
        {
            for (var x = 0; x < side; x++)
            {
                var u = (float)x / segments;
                var v = (float)z / segments;
                var px = u * 10f - 5f;
                var pz = v * 10f - 5f;
                var py = bumpCenter ? MathF.Sin(u * MathF.PI) * MathF.Sin(v * MathF.PI) * 1.5f : 0f;
                var normal = Vector3.Normalize(new Vector3(0f, 1f, 0f));
                vertices[z * side + x] = new MeshVertex(px, py, pz, 1f, 1f, 1f, normal.X, normal.Y, normal.Z, u, v, 1f, 0f, 0f, 1f);
            }
        }

        var indices = new uint[segments * segments * 6];
        var cursor = 0;
        for (var z = 0; z < segments; z++)
        {
            for (var x = 0; x < segments; x++)
            {
                var i0 = (uint)(z * side + x);
                var i1 = i0 + 1;
                var i2 = i0 + (uint)side;
                var i3 = i2 + 1;
                indices[cursor++] = i0;
                indices[cursor++] = i2;
                indices[cursor++] = i1;
                indices[cursor++] = i1;
                indices[cursor++] = i2;
                indices[cursor++] = i3;
            }
        }

        return new MeshData("Grid", vertices, indices);
    }

    private static MeshData CreateMultiMaterialGrid(int segments)
    {
        var grid = CreateSubdividedGrid(segments, bumpCenter: true);
        var indices = grid.Indices.ToArray();
        var halfTris = (indices.Length / 3) / 2;
        var splitIndex = (uint)(halfTris * 3);
        MeshPrimitive[] primitives =
        [
            new(0, splitIndex, 0),
            new(splitIndex, (uint)indices.Length - splitIndex, 1)
        ];
        MeshMaterial[] materials =
        [
            new("MatA", 1f, 0f, 0f, 1f, 0f, 0.8f),
            new("MatB", 0f, 1f, 0f, 1f, 0f, 0.8f)
        ];
        return new MeshData("MultiMatGrid", grid.Vertices.ToArray(), indices, primitives, materials);
    }

    [Fact]
    public void Simplify_IsDeterministic()
    {
        var mesh = CreateSubdividedGrid(10);
        var options = new MeshSimplificationOptions { TargetRatio = 0.35f };

        var first = MeshSimplifier.Simplify(mesh, in options);
        var second = MeshSimplifier.Simplify(mesh, in options);

        Assert.Equal(first.OutputTriangleCount, second.OutputTriangleCount);
        Assert.Equal(first.AchievedError, second.AchievedError);
        Assert.True(first.Mesh.Vertices.Span.SequenceEqual(second.Mesh.Vertices.Span));
        Assert.True(first.Mesh.Indices.Span.SequenceEqual(second.Mesh.Indices.Span));
    }

    [Fact]
    public void Simplify_ReducesTriangleCountWithValidTopologyAndNormals()
    {
        var mesh = CreateSubdividedGrid(12);
        var options = new MeshSimplificationOptions { TargetRatio = 0.3f, PreserveBoundaries = true };

        var result = MeshSimplifier.Simplify(mesh, in options);

        Assert.Equal(288, result.InputTriangleCount);
        Assert.True(result.OutputTriangleCount < result.InputTriangleCount);
        Assert.True(result.OutputTriangleCount <= 120);

        var verts = result.Mesh.Vertices.Span;
        var indices = result.Mesh.Indices.Span;
        for (var i = 0; i < indices.Length; i += 3)
        {
            Assert.NotEqual(indices[i], indices[i + 1]);
            Assert.NotEqual(indices[i + 1], indices[i + 2]);
            Assert.NotEqual(indices[i], indices[i + 2]);
        }
        foreach (ref readonly var v in verts)
        {
            var len = MathF.Sqrt(v.NX * v.NX + v.NY * v.NY + v.NZ * v.NZ);
            Assert.True(float.IsFinite(len));
            Assert.InRange(len, 0.99f, 1.01f);
        }
    }

    [Fact]
    public void Simplify_LockBorderVertices_PreservesAllPerimeterCoordinates()
    {
        var mesh = CreateSubdividedGrid(8);
        var options = new MeshSimplificationOptions
        {
            TargetRatio = 0.4f,
            LockBorderVertices = true,
            PreserveBoundaries = true
        };

        var result = MeshSimplifier.Simplify(mesh, in options);
        var simplified = result.Mesh.Vertices.Span;

        foreach (ref readonly var orig in mesh.Vertices.Span)
        {
            var isBorder = MathF.Abs(orig.X - (-5f)) < 1e-4f || MathF.Abs(orig.X - 5f) < 1e-4f ||
                           MathF.Abs(orig.Z - (-5f)) < 1e-4f || MathF.Abs(orig.Z - 5f) < 1e-4f;
            if (!isBorder)
                continue;

            var found = false;
            foreach (ref readonly var v in simplified)
            {
                if (MathF.Abs(v.X - orig.X) < 1e-5f && MathF.Abs(v.Y - orig.Y) < 1e-5f && MathF.Abs(v.Z - orig.Z) < 1e-5f)
                {
                    found = true;
                    break;
                }
            }
            Assert.True(found, $"Missing border vertex ({orig.X}, {orig.Y}, {orig.Z}).");
        }
    }

    [Fact]
    public void Simplify_MultiMaterialMesh_PreservesPrimitivesAndMaterials()
    {
        var mesh = CreateMultiMaterialGrid(8);
        var options = new MeshSimplificationOptions { TargetRatio = 0.5f };

        var result = MeshSimplifier.Simplify(mesh, in options);

        Assert.Equal(2, result.Mesh.Primitives.Length);
        Assert.Equal(2, result.Mesh.Materials.Length);
        Assert.Equal(0u, result.Mesh.Primitives.Span[0].MaterialIndex);
        Assert.Equal(1u, result.Mesh.Primitives.Span[1].MaterialIndex);
        Assert.True(result.OutputTriangleCount < result.InputTriangleCount);
    }

    [Fact]
    public void GenerateLodChain_ProducesMonotonicCountsAndErrors()
    {
        var mesh = CreateSubdividedGrid(10);
        var chain = MeshSimplifier.GenerateLodChain(mesh, [0.75f, 0.5f, 0.25f]);

        Assert.Equal(3, chain.Length);
        Assert.True(chain[0].OutputTriangleCount >= chain[1].OutputTriangleCount);
        Assert.True(chain[1].OutputTriangleCount >= chain[2].OutputTriangleCount);
        Assert.True(chain[0].AchievedError <= chain[1].AchievedError);
        Assert.True(chain[1].AchievedError <= chain[2].AchievedError);
    }

    [Fact]
    public void Simplify_SingleTriangle_ReturnsUnchanged()
    {
        MeshVertex[] verts =
        [
            new(0f, 0f, 0f, 1f, 1f, 1f, 0f, 1f, 0f),
            new(1f, 0f, 0f, 1f, 1f, 1f, 0f, 1f, 0f),
            new(0f, 0f, 1f, 1f, 1f, 1f, 0f, 1f, 0f)
        ];
        var mesh = new MeshData("SingleTri", verts, [0, 1, 2]);
        var options = new MeshSimplificationOptions { TargetRatio = 0.5f };

        var result = MeshSimplifier.Simplify(mesh, in options);

        Assert.Equal(1, result.InputTriangleCount);
        Assert.Equal(1, result.OutputTriangleCount);
        Assert.Equal(0f, result.AchievedError);
    }

    [Fact]
    public void Simplify_InvalidOptions_ThrowsArgumentOutOfRange()
    {
        var mesh = CreateSubdividedGrid(4);
        Assert.Throws<ArgumentOutOfRangeException>(() => MeshSimplifier.Simplify(mesh, new MeshSimplificationOptions { TargetRatio = 0f }));
        Assert.Throws<ArgumentOutOfRangeException>(() => MeshSimplifier.Simplify(mesh, new MeshSimplificationOptions { TargetRatio = 1.5f }));
        Assert.Throws<ArgumentOutOfRangeException>(() => MeshSimplifier.Simplify(mesh, new MeshSimplificationOptions { TargetTriangleCount = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => MeshSimplifier.Simplify(mesh, new MeshSimplificationOptions { MaxError = -1f }));
    }

    [Fact]
    public void Simplify_LargeCoordinates_DoesNotOverflowSeamDetection()
    {
        // Use coordinates > long.MaxValue / 1_000_000 (~9.22e12) with spacing larger than float ULP so vertices remain distinct.
        var baseMesh = CreateSubdividedGrid(4);
        var src = baseMesh.Vertices.Span;
        var shifted = new MeshVertex[src.Length];
        const float offset = 2e13f;
        const float scale = 1e7f;
        for (var i = 0; i < src.Length; i++)
        {
            var v = src[i];
            shifted[i] = new MeshVertex(v.X * scale + offset, v.Y * scale, v.Z * scale + offset, v.R, v.G, v.B, v.NX, v.NY, v.NZ, v.U, v.V, v.TX, v.TY, v.TZ, v.TW);
        }

        var mesh = new MeshData("LargeCoords", shifted, baseMesh.Indices.ToArray());
        var options = new MeshSimplificationOptions { TargetRatio = 0.5f, PreserveUvSeams = true };
        var result = MeshSimplifier.Simplify(mesh, in options);

        Assert.True(result.OutputTriangleCount < result.InputTriangleCount);
    }

    [Fact]
    public void Simplify_LinkCondition_PreventsNonManifoldPinchAcrossHole()
    {
        // Two triangles sharing an edge (0,1) plus an unshared bridge through vertex 3 forming a 3-cycle hole (0,1,3).
        MeshVertex[] verts =
        [
            new(0f, 0f, 0f, 1f, 1f, 1f, 0f, 1f, 0f, 0f, 0f, 1f, 0f, 0f, 1f),
            new(1f, 0f, 0f, 1f, 1f, 1f, 0f, 1f, 0f, 1f, 0f, 1f, 0f, 0f, 1f),
            new(0f, 0f, 1f, 1f, 1f, 1f, 0f, 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f),
            new(0.5f, 0f, -1f, 1f, 1f, 1f, 0f, 1f, 0f, 0.5f, -1f, 1f, 0f, 0f, 1f),
            new(-1f, 0f, -1f, 1f, 1f, 1f, 0f, 1f, 0f, -1f, -1f, 1f, 0f, 0f, 1f),
            new(2f, 0f, -1f, 1f, 1f, 1f, 0f, 1f, 0f, 2f, -1f, 1f, 0f, 0f, 1f)
        ];
        uint[] indices =
        [
            0, 2, 1,
            0, 3, 4,
            1, 5, 3
        ];
        var mesh = new MeshData("HoleTri", verts, indices);
        var options = new MeshSimplificationOptions { TargetTriangleCount = 1, PreserveBoundaries = false, PreserveUvSeams = false };
        var result = MeshSimplifier.Simplify(mesh, in options);

        // Collapsing (0, 3) or (1, 3) is allowed, or the hole prevents pinching; check no edge is shared by >= 3 triangles.
        var edgeCounts = new Dictionary<(uint, uint), int>();
        var outIdx = result.Mesh.Indices.Span;
        for (var i = 0; i < outIdx.Length; i += 3)
        {
            for (var e = 0; e < 3; e++)
            {
                var a = outIdx[i + e];
                var b = outIdx[i + (e + 1) % 3];
                var key = a < b ? (a, b) : (b, a);
                edgeCounts[key] = edgeCounts.GetValueOrDefault(key) + 1;
            }
        }
        Assert.All(edgeCounts.Values, count => Assert.InRange(count, 1, 2));
    }

    [Fact]
    public void Simplify_CoincidentLockedVertex_PreservesLockedAttributes()
    {
        // Vertices 0 and 1 share the exact same position with distinct UVs; vertex 0 is a border vertex (locked).
        MeshVertex[] verts =
        [
            new(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f, 0.1f, 0.2f, 1f, 0f, 0f, 1f),
            new(0f, 0f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0.9f, 0.8f, 1f, 0f, 0f, 1f),
            new(1f, 0f, 0f, 0f, 0f, 1f, 0f, 1f, 0f, 1f, 0f, 1f, 0f, 0f, 1f),
            new(0f, 0f, 1f, 0f, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f),
            new(1f, 0f, 1f, 0f, 0f, 1f, 0f, 1f, 0f, 1f, 1f, 1f, 0f, 0f, 1f)
        ];
        uint[] indices =
        [
            0, 3, 1,
            1, 3, 2,
            2, 3, 4
        ];
        var mesh = new MeshData("CoincidentLocked", verts, indices);
        var options = new MeshSimplificationOptions
        {
            TargetTriangleCount = 1,
            LockBorderVertices = true,
            PreserveUvSeams = false,
            PreserveBoundaries = false
        };
        var result = MeshSimplifier.Simplify(mesh, in options);

        Assert.Contains(result.Mesh.Vertices.ToArray(), v =>
            MathF.Abs(v.U - 0.1f) < 1e-5f && MathF.Abs(v.V - 0.2f) < 1e-5f);
    }
}
