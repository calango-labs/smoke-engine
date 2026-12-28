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
}
