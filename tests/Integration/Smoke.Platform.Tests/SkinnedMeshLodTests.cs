using Smoke.Assets;
using Smoke.Graphics.Abstractions;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SkinnedMeshLodTests
{
    private const int Side = 12;

    /// <summary>A bent sheet whose two halves use different materials and joints.</summary>
    private static SkinnedMeshData CreateSheet()
    {
        var vertices = new List<MeshVertex>();
        var weights = new List<MeshSkinWeights>();
        for (var y = 0; y <= Side; y++)
        {
            for (var x = 0; x <= Side; x++)
            {
                vertices.Add(new MeshVertex(x, y, MathF.Sin(x * 0.5f), 1f, 1f, 1f, 0f, 0f, 1f, x, y));
                weights.Add(new MeshSkinWeights((ushort)(x * 2 > Side ? 1 : 0), 0, 0, 0, 1f, 0f, 0f, 0f));
            }
        }
        uint[][] halves = [[.. Quads(0, Side / 2)], [.. Quads(Side / 2, Side)]];
        var mesh = new MeshData("Sheet", [.. vertices], [.. halves[0], .. halves[1]],
            [new(0, (uint)halves[0].Length, 0, true), new((uint)halves[0].Length, (uint)halves[1].Length, 1, true)],
            [MeshMaterial.PreviewDefault, MeshMaterial.PreviewDefault with { Red = 0.2f }]);
        return new SkinnedMeshData(mesh, [.. weights], 2);

        static IEnumerable<uint> Quads(int from, int to)
        {
            for (var y = 0; y < Side; y++)
            {
                for (var x = from; x < to; x++)
                {
                    var a = (uint)(y * (Side + 1) + x);
                    uint[] quad = [a, a + 1, a + Side + 2, a, a + Side + 2, a + Side + 1];
                    foreach (var index in quad)
                        yield return index;
                }
            }
        }
    }

    [Fact]
    public void GeneratedLevelsReuseTheVerticesAndMaterials()
    {
        var full = CreateSheet();
        var mesh = SkinnedMeshSimplifier.AddLods(full, new(0.3f, 0.5f), new(0.1f, 0.2f));

        Assert.Same(full.Mesh, mesh.Mesh);
        Assert.True(full.Lods.IsEmpty);
        var lods = mesh.Lods.ToArray();
        Assert.Equal([0.3f, 0.1f], lods.Select(static lod => lod.ScreenSize));
        var triangles = full.Mesh.Indices.Length / 3;
        Assert.InRange(lods[0].Indices.Length / 3, 1, triangles * 0.55f);
        Assert.InRange(lods[1].Indices.Length / 3, 1, triangles * 0.3f);
        foreach (var lod in lods)
        {
            var primitives = lod.Primitives.ToArray();
            Assert.Equal([0u, 1u], primitives.Select(static primitive => primitive.MaterialIndex));
            // Each half keeps to its own side, because the input vertices did not move.
            foreach (var primitive in primitives)
            {
                foreach (var index in lod.Indices.Span.Slice((int)primitive.FirstIndex, (int)primitive.IndexCount))
                {
                    var x = full.Mesh.Vertices.Span[(int)index].X;
                    Assert.True(primitive.MaterialIndex == 0 ? x <= Side / 2 : x >= Side / 2);
                }
            }
        }
    }

    [Fact]
    public void LevelsThatSaveNothingAreLeftOut()
    {
        var mesh = SkinnedMeshSimplifier.AddLods(CreateSheet(), new(0.3f, 0.5f), new(0.2f, 0.5f), new(0.1f, 0.25f));
        Assert.Equal([0.3f, 0.1f], mesh.Lods.ToArray().Select(static lod => lod.ScreenSize));
    }

    [Fact]
    public void LevelsMustFitTheMesh()
    {
        var mesh = CreateSheet();
        MeshPrimitive[] one = [new(0, 3, 0)];
        Assert.Throws<ArgumentException>(() => mesh.WithLods(new SkinnedMeshLod(0.1f, [0, 1, 2], one), new SkinnedMeshLod(0.1f, [0, 1, 2], one)));
        Assert.Throws<ArgumentException>(() => mesh.WithLods(new SkinnedMeshLod(0.1f, [0, 1, 9999], one)));
        Assert.Throws<ArgumentException>(() => mesh.WithLods(new SkinnedMeshLod(0.1f, [0, 1, 2], [new(0, 3, 2)])));
        Assert.Throws<ArgumentException>(() => new SkinnedMeshLod(0.1f, [0, 1, 2], [new(0, 6, 0)]));
        Assert.Throws<ArgumentException>(() => new SkinnedMeshLod(0.1f, [0, 1, 2], []));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SkinnedMeshLod(0f, [0, 1, 2], one));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SkinnedMeshLod(float.NaN, [0, 1, 2], one));
    }
}
