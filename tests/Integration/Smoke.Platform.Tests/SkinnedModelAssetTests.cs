using Smoke.Animation;
using Smoke.Assets;
using Smoke.Platform.Tests.VisualTesting;
using System.Numerics;
using System.Text.Json.Nodes;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SkinnedModelAssetTests
{
    private static readonly SkinnedColumnFixture Column = SkinnedColumnFixture.Create();

    /// <summary>Writes the column, optionally edited, and loads it through the public entry point.</summary>
    internal static SkinnedModelAsset LoadColumn(Action<JsonObject>? edit = null, float? boundsMargin = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"smoke-column-{Guid.NewGuid():N}.glb");
        try
        {
            File.WriteAllBytes(path, SkinnedColumnFixture.BuildGlb(edit));
            return boundsMargin is { } margin ? SkinnedModelAuthoring.LoadGlb(path, margin) : SkinnedModelAuthoring.LoadGlb(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LoadsMeshSkeletonClipsAndSockets()
    {
        var model = LoadColumn();
        Assert.Equal(3, model.Mesh.JointCount);
        Assert.Equal(Column.Mesh.Mesh.Primitives.Length, model.Mesh.Mesh.Primitives.Length);
        Assert.Equal(SkinnedColumnFixture.PaletteJointNames, model.Skeleton.Names.ToArray());
        Assert.Equal(SkinnedColumnFixture.ClipSpecs.Select(static c => c.Name), model.Clips.ToArray().Select(static c => c.Name));
        Assert.Equal(0.6f, model.GetClip("Run").Duration, 1e-5f);
        Assert.Equal(Column.Socket, model.GetSocket("Hand_R"));
        // Joints are sockets too.
        Assert.Equal(0, model.GetSocket("Tip").JointIndex);
    }

    [Fact]
    public void AnimatedBoundsHoldEverySkinnedVertexOfEveryClip()
    {
        var tight = LoadColumn(boundsMargin: 0f);
        foreach (var (name, duration) in SkinnedColumnFixture.ClipSpecs)
            for (var step = 0; step < 47; step++)
                foreach (ref readonly var v in Column.SkinOnCpu(Column.SamplePalette(name, duration * step / 47f)).Vertices.Span)
                {
                    // Samples between the measured ones may stand out by the sagitta of a 1/30 s step.
                    var p = new Vector3(v.X, v.Y, v.Z);
                    Assert.True(Vector3.Distance(p, Vector3.Clamp(p, tight.AnimatedBounds.Min, tight.AnimatedBounds.Max)) < 0.01f, $"{name} {p}");
                }
        // Not so loose that culling stops working.
        Assert.InRange(tight.AnimatedBounds.Max.X, 1.3f, 1.9f);
        Assert.InRange(tight.AnimatedBounds.Max.Y, SkinnedColumnFixture.Height, 2.4f);

        var margin = LoadColumn(boundsMargin: 1.5f);
        Assert.True(Vector3.Distance(tight.AnimatedBounds.Max + new Vector3(1.5f), margin.AnimatedBounds.Max) < 1e-4f);
        Assert.True(Vector3.Distance(tight.AnimatedBounds.Min - new Vector3(0.25f), LoadColumn().AnimatedBounds.Min) < 1e-4f);
        Assert.Throws<ArgumentOutOfRangeException>(() => LoadColumn(boundsMargin: -1f));
    }

    [Fact]
    public void WithClipsSharesTheMeshAndGrowsTheBounds()
    {
        var model = LoadColumn();
        var lift = new AnimationClip("Lift", 3,
            [new AnimationTrack(1, AnimationPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [Vector4.Zero, new(0f, 0f, 3f, 0f)])]);
        var extended = model.WithClips(lift);
        Assert.Same(model.Mesh, extended.Mesh);
        Assert.Same(lift, extended.GetClip("Lift"));
        Assert.Equal(4, model.Clips.Length);
        Assert.True(extended.AnimatedBounds.Max.Y > model.AnimatedBounds.Max.Y + 2.5f);

        var foreign = new AnimationClip("Foreign", 5, [new AnimationTrack(4, AnimationPath.Scale, AnimationInterpolation.Step, [0f], [Vector4.One])]);
        var error = Assert.Throws<ArgumentException>(() => model.WithClips(foreign));
        Assert.Contains("'Foreign' animates 5 joints", error.Message, StringComparison.Ordinal);
        Assert.Contains("another skeleton", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownNamesListWhatExists()
    {
        var model = LoadColumn();
        var clip = Assert.Throws<ArgumentException>(() => model.GetClip("run"));
        Assert.Contains("'run'. Available: Idle, Walk, Run, Aim.", clip.Message, StringComparison.Ordinal);
        var node = Assert.Throws<ArgumentException>(() => model.GetSocket("Hand_L"));
        Assert.Contains("'Hand_L'. Available: Column, Armature, Root, Mid, Tip, Hand_R.", node.Message, StringComparison.Ordinal);

        var doubled = LoadColumn(static g => g["nodes"]![5]!["name"] = "Tip");
        Assert.Contains("more than one", Assert.Throws<ArgumentException>(() => doubled.GetSocket("Tip")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsupportedFilesFailWithTheReason()
    {
        AssertFails<InvalidDataException>("no skinned mesh", static g =>
        {
            g["nodes"]![0]!.AsObject().Remove("skin");
            foreach (var primitive in Primitives(g))
            {
                primitive.Remove("JOINTS_0");
                primitive.Remove("WEIGHTS_0");
            }
        });
        AssertFails<InvalidDataException>("2 skins (ColumnSkin, Second)", static g =>
        {
            var second = g["skins"]![0]!.DeepClone();
            second["name"] = "Second";
            g["skins"]!.AsArray().Add(second);
            g["nodes"]!.AsArray().Add(new JsonObject { ["name"] = "Other", ["mesh"] = 0, ["skin"] = 1 });
            g["scenes"]![0]!["nodes"]!.AsArray().Add(6);
        });
        AssertFails<NotSupportedException>("257 joints", static g =>
        {
            var joints = g["skins"]![0]!["joints"]!.AsArray();
            while (joints.Count < 257)
                joints.Add(2);
        });
        AssertFails<NotSupportedException>("at most four influences", static g =>
        {
            foreach (var primitive in Primitives(g))
                primitive["JOINTS_1"] = primitive["JOINTS_0"]!.DeepClone();
        });
        AssertFails<InvalidDataException>("only _LOD1 and _LOD2", static g => g["nodes"]![0]!["name"] = "Column_LOD1");

        static IEnumerable<JsonObject> Primitives(JsonObject gltf) =>
            gltf["meshes"]![0]!["primitives"]!.AsArray().Select(static p => p!["attributes"]!.AsObject());

        static void AssertFails<T>(string expected, Action<JsonObject> edit) where T : Exception =>
            Assert.Contains(expected, Assert.Throws<T>(() => LoadColumn(edit)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MeshesOfOneSkinAreMergedWithoutLods()
    {
        var model = LoadColumn(static g =>
        {
            foreach (var name in (string[])["Coat", "Coat_LOD1"])
                g["nodes"]!.AsArray().Add(new JsonObject { ["name"] = name, ["mesh"] = 0, ["skin"] = 0 });
            var roots = g["scenes"]![0]!["nodes"]!.AsArray();
            roots.Add(6);
            roots.Add(7);
        });
        Assert.Equal(2 * Column.Mesh.Mesh.Vertices.Length, model.Mesh.Mesh.Vertices.Length);
        Assert.Equal(3, model.Mesh.JointCount);
    }
}
