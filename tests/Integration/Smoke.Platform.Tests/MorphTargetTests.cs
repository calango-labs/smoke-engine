using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class MorphTargetTests
{
    private static MeshData CreateBaseTriangleMesh()
    {
        MeshVertex[] vertices =
        [
            new(0f, 0f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, -1f),
            new(1f, 0f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 1f, 0f, 1f, 0f, 0f, -1f),
            new(0f, 1f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 0f, 1f, 1f, 0f, 0f, -1f)
        ];
        uint[] indices = [0, 1, 2];
        return new MeshData("Triangle", vertices, indices);
    }

    [Fact]
    public void Evaluate_ZeroWeights_PreservesBaseVerticesExactly()
    {
        var baseMesh = CreateBaseTriangleMesh();
        var deltas = new[]
        {
            new MorphTargetDelta(new Vector3(0f, 2f, 0f), new Vector3(0f, 1f, 0f)),
            new MorphTargetDelta(new Vector3(1f, 0f, 0f)),
            new MorphTargetDelta(new Vector3(0f, 0f, 3f))
        };
        var set = new MorphTargetSet(3, [new MorphTarget("Lift", deltas)]);
        var output = new MeshVertex[3];

        set.Evaluate(baseMesh.Vertices.Span, [0f], output);

        for (var i = 0; i < 3; i++)
            Assert.Equal(baseMesh.Vertices.Span[i], output[i]);
    }

    [Fact]
    public void Evaluate_MultipleTargets_BlendsPositionRenormalizesNormalsAndTangents()
    {
        var baseMesh = CreateBaseTriangleMesh();
        var targetA = new MorphTarget("Raise",
        [
            new MorphTargetDelta(new Vector3(0f, 2f, 0f), new Vector3(1f, 0f, 0f), new Vector3(0f, 1f, 0f)),
            new MorphTargetDelta(new Vector3(0f, 0f, 0f)),
            new MorphTargetDelta(new Vector3(0f, 0f, 0f))
        ]);
        var targetB = new MorphTarget("Push",
        [
            new MorphTargetDelta(new Vector3(0f, 0f, 4f)),
            new MorphTargetDelta(new Vector3(0f, 0f, 0f)),
            new MorphTargetDelta(new Vector3(0f, 0f, 0f))
        ]);
        var set = new MorphTargetSet(3, [targetA, targetB]);

        var morphed = set.ApplyToMesh(baseMesh, [0.5f, 0.25f]);
        var v0 = morphed.Vertices.Span[0];

        Assert.Equal(0f, v0.X, 1e-5f);
        Assert.Equal(1f, v0.Y, 1e-5f);
        Assert.Equal(1f, v0.Z, 1e-5f);

        var expectedNormal = Vector3.Normalize(new Vector3(0.5f, 0f, 1f));
        Assert.Equal(expectedNormal.X, v0.NX, 1e-5f);
        Assert.Equal(expectedNormal.Y, v0.NY, 1e-5f);
        Assert.Equal(expectedNormal.Z, v0.NZ, 1e-5f);

        var expectedTangent = Vector3.Normalize(new Vector3(1f, 0.5f, 0f));
        Assert.Equal(expectedTangent.X, v0.TX, 1e-5f);
        Assert.Equal(expectedTangent.Y, v0.TY, 1e-5f);
        Assert.Equal(expectedTangent.Z, v0.TZ, 1e-5f);
        Assert.Equal(-1f, v0.TW);
        Assert.Same(set, morphed.MorphTargets);
    }

    [Fact]
    public void WithMorphTargets_RejectsMismatchedVertexCount()
    {
        var baseMesh = CreateBaseTriangleMesh();
        var mismatched = new MorphTargetSet(2, [new MorphTarget("Bad", [new(Vector3.UnitY), new(Vector3.Zero)])]);

        Assert.Throws<ArgumentException>(() => baseMesh.WithMorphTargets(mismatched));
    }

    [Fact]
    public void Evaluate_OverlappingSpansWithNormalDeltas_ThrowsArgumentException()
    {
        var vertices = CreateBaseTriangleMesh().Vertices.ToArray();
        var set = new MorphTargetSet(3,
        [
            new MorphTarget("NormalTwist",
            [
                new MorphTargetDelta(Vector3.Zero, new Vector3(0f, 0f, -1f)),
                new MorphTargetDelta(Vector3.Zero),
                new MorphTargetDelta(Vector3.Zero)
            ])
        ]);

        Assert.Throws<ArgumentException>(() => set.Evaluate(vertices, [1f], vertices));
    }

    [Fact]
    public void GlbImport_LoadsMorphTargetsWithWeightsAndTargetNames()
    {
        var glb = BuildGlbWithMorphTargets(
            positionDeltas:
            [
                new(0f, 1f, 0f), new(0f, 0f, 0f), new(0f, 0f, 0f)
            ],
            normalDeltas:
            [
                new(1f, 0f, 0f), new(0f, 0f, 0f), new(0f, 0f, 0f)
            ],
            tangentDeltas:
            [
                new(0f, 1f, 0f), new(0f, 0f, 0f), new(0f, 0f, 0f)
            ],
            weights: [0.4f],
            targetNames: ["Smile"]);

        var scene = GlbMeshImporter.LoadScene(glb, "MorphTriangle");
        var imported = scene.Meshes.Span[0];

        Assert.NotNull(imported.MorphTargets);
        Assert.Equal(1, imported.MorphTargets!.TargetCount);
        Assert.Equal("Smile", imported.MorphTargets.Targets.Span[0].Name);
        Assert.Equal(0.4f, imported.MorphTargets.DefaultWeights.Span[0], 1e-5f);
        Assert.True(imported.MorphTargets.Targets.Span[0].HasNormalDeltas);
        Assert.True(imported.MorphTargets.Targets.Span[0].HasTangentDeltas);

        var preview = scene.CreatePreviewMesh();
        Assert.NotNull(preview.MorphTargets);

        var output = new MeshVertex[preview.Vertices.Length];
        preview.MorphTargets!.Evaluate(preview.Vertices.Span, [1f], output);
        Assert.Equal(1f, output[0].Y, 1e-5f);
    }

    [Fact]
    public void GlbImport_MultiPrimitiveMorphTargets_AssemblesPerPrimitiveDeltas()
    {
        var glb = BuildMultiPrimitiveMorphGlb(secondPrimitiveTargetCount: 1);
        var scene = GlbMeshImporter.LoadScene(glb, "MultiPrimMorph");
        var imported = scene.Meshes.Span[0];

        Assert.NotNull(imported.MorphTargets);
        Assert.Equal(6, imported.MorphTargets!.VertexCount);
        Assert.Equal(1, imported.MorphTargets.TargetCount);
        var deltas = imported.MorphTargets.Targets.Span[0].Deltas.Span;
        Assert.Equal(1f, deltas[0].DY, 1e-5f);
        Assert.Equal(2f, deltas[3].DY, 1e-5f);
    }

    [Fact]
    public void GlbImport_MismatchedPrimitiveTargetCounts_ThrowsInvalidData()
    {
        var glb = BuildMultiPrimitiveMorphGlb(secondPrimitiveTargetCount: 0);
        Assert.Throws<InvalidDataException>(() => GlbMeshImporter.LoadScene(glb, "BadMultiPrim"));
    }

    [Fact]
    public void GlbImport_MismatchedMorphAccessorCount_ThrowsInvalidData()
    {
        var glb = BuildGlbWithMorphTargets(
            positionDeltas: [new(0f, 1f, 0f), new(0f, 0f, 0f)],
            normalDeltas: null,
            tangentDeltas: null,
            weights: [0.5f],
            targetNames: ["Broken"]);

        Assert.Throws<InvalidDataException>(() => GlbMeshImporter.LoadScene(glb, "BadMorphCount"));
    }

    private static byte[] BuildGlbWithMorphTargets(
        Vector3[] positionDeltas,
        Vector3[]? normalDeltas,
        Vector3[]? tangentDeltas,
        float[]? weights,
        string[]? targetNames)
    {
        using var bin = new MemoryStream();
        var bufferViews = new List<object>();
        var accessors = new List<object>();

        int AddVec3(Vector3[] values)
        {
            var offset = (int)bin.Position;
            Span<byte> scratch = stackalloc byte[12];
            foreach (var v in values)
            {
                BinaryPrimitives.WriteSingleLittleEndian(scratch, v.X);
                BinaryPrimitives.WriteSingleLittleEndian(scratch[4..], v.Y);
                BinaryPrimitives.WriteSingleLittleEndian(scratch[8..], v.Z);
                bin.Write(scratch);
            }
            var bvIndex = bufferViews.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = offset, byteLength = values.Length * 12 });
            var accIndex = accessors.Count;
            accessors.Add(new { bufferView = bvIndex, componentType = 5126, count = values.Length, type = "VEC3" });
            return accIndex;
        }

        int AddIndices(ushort[] values)
        {
            var offset = (int)bin.Position;
            Span<byte> scratch = stackalloc byte[2];
            foreach (var i in values)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(scratch, i);
                bin.Write(scratch);
            }
            while ((bin.Position & 3) != 0)
                bin.WriteByte(0);
            var bvIndex = bufferViews.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = offset, byteLength = values.Length * 2 });
            var accIndex = accessors.Count;
            accessors.Add(new { bufferView = bvIndex, componentType = 5123, count = values.Length, type = "SCALAR" });
            return accIndex;
        }

        var posAcc = AddVec3([new(0f, 0f, 0f), new(1f, 0f, 0f), new(0f, 1f, 0f)]);
        var normAcc = AddVec3([new(0f, 0f, 1f), new(0f, 0f, 1f), new(0f, 0f, 1f)]);
        var idxAcc = AddIndices([0, 1, 2]);

        var target = new Dictionary<string, int> { ["POSITION"] = AddVec3(positionDeltas) };
        if (normalDeltas is not null)
            target["NORMAL"] = AddVec3(normalDeltas);
        if (tangentDeltas is not null)
            target["TANGENT"] = AddVec3(tangentDeltas);

        var meshObj = new Dictionary<string, object>
        {
            ["name"] = "MorphMesh",
            ["primitives"] = new[]
            {
                new
                {
                    attributes = new { POSITION = posAcc, NORMAL = normAcc },
                    indices = idxAcc,
                    targets = new[] { target }
                }
            }
        };
        if (weights is not null)
            meshObj["weights"] = weights;
        if (targetNames is not null)
            meshObj["extras"] = new { targetNames };

        var gltf = new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0 } } },
            nodes = new[] { new { name = "Root", mesh = 0 } },
            meshes = new[] { meshObj },
            buffers = new[] { new { byteLength = (int)bin.Length } },
            bufferViews,
            accessors
        };

        return PackGlb(JsonSerializer.SerializeToUtf8Bytes(gltf), bin.ToArray());
    }

    private static byte[] BuildMultiPrimitiveMorphGlb(int secondPrimitiveTargetCount)
    {
        using var bin = new MemoryStream();
        var bufferViews = new List<object>();
        var accessors = new List<object>();

        int AddVec3(Vector3[] values)
        {
            var offset = (int)bin.Position;
            Span<byte> scratch = stackalloc byte[12];
            foreach (var v in values)
            {
                BinaryPrimitives.WriteSingleLittleEndian(scratch, v.X);
                BinaryPrimitives.WriteSingleLittleEndian(scratch[4..], v.Y);
                BinaryPrimitives.WriteSingleLittleEndian(scratch[8..], v.Z);
                bin.Write(scratch);
            }
            var bvIndex = bufferViews.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = offset, byteLength = values.Length * 12 });
            var accIndex = accessors.Count;
            accessors.Add(new { bufferView = bvIndex, componentType = 5126, count = values.Length, type = "VEC3" });
            return accIndex;
        }

        var p0 = AddVec3([new(0f, 0f, 0f), new(1f, 0f, 0f), new(0f, 1f, 0f)]);
        var n0 = AddVec3([new(0f, 0f, 1f), new(0f, 0f, 1f), new(0f, 0f, 1f)]);
        var d0 = AddVec3([new(0f, 1f, 0f), new(0f, 0f, 0f), new(0f, 0f, 0f)]);

        var p1 = AddVec3([new(2f, 0f, 0f), new(3f, 0f, 0f), new(2f, 1f, 0f)]);
        var n1 = AddVec3([new(0f, 0f, 1f), new(0f, 0f, 1f), new(0f, 0f, 1f)]);
        var d1 = AddVec3([new(0f, 2f, 0f), new(0f, 0f, 0f), new(0f, 0f, 0f)]);

        var prim0 = new Dictionary<string, object>
        {
            ["attributes"] = new { POSITION = p0, NORMAL = n0 },
            ["targets"] = new[] { new { POSITION = d0 } }
        };
        var prim1 = new Dictionary<string, object>
        {
            ["attributes"] = new { POSITION = p1, NORMAL = n1 }
        };
        if (secondPrimitiveTargetCount > 0)
            prim1["targets"] = new[] { new { POSITION = d1 } };

        var gltf = new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0 } } },
            nodes = new[] { new { name = "Root", mesh = 0 } },
            meshes = new[] { new { name = "MultiMesh", primitives = new[] { prim0, prim1 } } },
            buffers = new[] { new { byteLength = (int)bin.Length } },
            bufferViews,
            accessors
        };

        return PackGlb(JsonSerializer.SerializeToUtf8Bytes(gltf), bin.ToArray());
    }

    private static byte[] PackGlb(byte[] json, byte[] bin)
    {
        var jsonPad = (4 - (json.Length & 3)) & 3;
        var binPad = (4 - (bin.Length & 3)) & 3;
        var total = 12 + 8 + json.Length + jsonPad + 8 + bin.Length + binPad;
        var result = new byte[total];
        var span = result.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, 0x46546C67u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], (uint)total);
        var offset = 12;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], (uint)(json.Length + jsonPad));
        BinaryPrimitives.WriteUInt32LittleEndian(span[(offset + 4)..], 0x4E4F534Au);
        offset += 8;
        json.CopyTo(span[offset..]);
        offset += json.Length;
        span.Slice(offset, jsonPad).Fill((byte)' ');
        offset += jsonPad;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], (uint)(bin.Length + binPad));
        BinaryPrimitives.WriteUInt32LittleEndian(span[(offset + 4)..], 0x004E4942u);
        offset += 8;
        bin.CopyTo(span[offset..]);
        return result;
    }
}
