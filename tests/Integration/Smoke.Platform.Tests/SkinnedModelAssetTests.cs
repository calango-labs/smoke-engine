using Smoke.Animation;
using Smoke.Assets;
using Smoke.Characters;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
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
                    var p = new Vector3(v.X, v.Y, v.Z);
                    Assert.True(Vector3.Distance(p, Vector3.Clamp(p, tight.AnimatedBounds.Min, tight.AnimatedBounds.Max)) < 1e-4f, $"{name} {p}");
                }
        // Not so loose that culling stops working.
        Assert.InRange(tight.AnimatedBounds.Max.X, 1.3f, 1.9f);
        Assert.InRange(tight.AnimatedBounds.Max.Y, SkinnedColumnFixture.Height, 2.4f);

        var margin = LoadColumn(boundsMargin: 1.5f);
        Assert.True(Vector3.Distance(tight.AnimatedBounds.Max + new Vector3(1.5f), margin.AnimatedBounds.Max) < 1e-4f);
        Assert.True(Vector3.Distance(tight.AnimatedBounds.Min - new Vector3(0.25f), LoadColumn().AnimatedBounds.Min) < 1e-4f);
        Assert.Throws<ArgumentOutOfRangeException>(() => LoadColumn(boundsMargin: -1f));
    }

    [Theory]
    [InlineData("spike")]
    [InlineData("arc")]
    [InlineData("step")]
    public void AnimatedBoundsCoverMotionBetweenRegularSamples(string motion)
    {
        const AnimationInterpolation linear = AnimationInterpolation.Linear, step = AnimationInterpolation.Step;
        AnimationTrack[] tracks = motion switch
        {
            // Out and back within 10 ms, away from any multiple of 1/30 s.
            "spike" => [new(2, AnimationPath.Translation, linear, [0f, 0.51f, 0.515f, 0.52f, 1f],
                [new(0f, 0.7f, 0f, 0f), new(0f, 0.7f, 0f, 0f), new(3f, 0.7f, 0f, 0f), new(0f, 0.7f, 0f, 0f), new(0f, 0.7f, 0f, 0f)])],
            // Most of a half turn between two neighboring samples.
            "arc" => [new(1, AnimationPath.Rotation, linear, [0f, 0.03f], [Turn(-85f), Turn(85f)])],
            // The tip stays far out until the last moment, while the root carries it on.
            _ => [new(2, AnimationPath.Translation, step, [0f, 0.03f], [new(4f, 0f, 0f, 0f), Vector4.Zero]),
                new(1, AnimationPath.Translation, linear, [0f, 0.03f], [Vector4.Zero, new(2f, 0f, 0f, 0f)])],
        };
        var clip = new AnimationClip(motion, 3, tracks);
        var model = LoadColumn(boundsMargin: 0f).WithClips(clip);
        var bounds = model.AnimatedBounds;
        var palette = new Matrix4x4[3];
        var reach = 0f;
        for (var i = 0; i <= 400; i++)
        {
            var local = model.Skeleton.RestPose.ToArray();
            clip.Sample(clip.Duration * i / 400f, local);
            SkeletonPose.EvaluatePalette(model.Skeleton, local, new Matrix4x4[3], palette);
            foreach (ref readonly var v in Column.SkinOnCpu(palette).Vertices.Span)
            {
                var p = new Vector3(v.X, v.Y, v.Z);
                reach = MathF.Max(reach, p.Length());
                Assert.True(Vector3.Distance(p, Vector3.Clamp(p, bounds.Min, bounds.Max)) < 1e-4f, $"{motion} at sample {i}: {p} outside {bounds}");
            }
        }
        Assert.True(reach > 2f);
        Assert.True((bounds.Max - bounds.Min).Length() < 5f * reach, $"{bounds} is far larger than the motion.");

        static Vector4 Turn(float degrees)
        {
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, degrees * MathF.PI / 180f);
            return new(q.X, q.Y, q.Z, q.W);
        }
    }

    [Fact]
    public void ClipsAndMasksOfAnotherRigWithTheSameJointCountAreRejected()
    {
        var model = LoadColumn();
        // Another file with the same joints fits, whatever its proportions.
        var twin = LoadColumn(static g => g["nodes"]![4]!["translation"] = new JsonArray(0f, 0.9f, 0f));
        Assert.Equal(model.Skeleton.Layout, twin.Skeleton.Layout);
        Assert.Equal(5, model.WithClips(twin.GetClip("Run").WithMetadata(null)).Clips.Length);

        var renamed = LoadColumn(static g => g["nodes"]![4]!["name"] = "Neck");
        Assert.Equal(3, renamed.Skeleton.JointCount);
        var clip = Assert.Throws<ArgumentException>(() => model.WithClips(renamed.GetClip("Run")));
        Assert.Contains("'Run' was made for joints with other names", clip.Message, StringComparison.Ordinal);
        var locomotion = AnimatedCharacterTests.CreateLocomotion(model);
        var mask = Assert.Throws<ArgumentException>(() => new CharacterAnimationSet(model, locomotion, null,
            [new(model.GetClip("Aim"), Mask: BoneMask.FromSubtree(renamed.Skeleton, 0))]));
        Assert.Contains("mask was made for joints with other names", mask.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => BoneMask.Union(BoneMask.FromSubtree(model.Skeleton, 0), BoneMask.FromSubtree(renamed.Skeleton, 0)));
    }

    [Fact]
    public void ModelsThatShareAMeshAlsoShareTheBatch()
    {
        var plain = LoadColumn();
        var model = new SkinnedModelAsset(plain.Mesh, plain.Skeleton, [new(1, 1, new byte[] { 255, 255, 255, 255 })], [new(0, default)], plain.Clips, []);
        var lift = new AnimationClip("Lift", 3,
            [new AnimationTrack(1, AnimationPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [Vector4.Zero, new(0f, 0f, 3f, 0f)])]);
        var extended = model.WithClips(lift);
        Assert.True(model.Images.Length > 0 && model.Images.Equals(extended.Images) && model.Textures.Equals(extended.Textures));
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        _ = new AnimatedCharacter(scene, new(model, AnimatedCharacterTests.CreateLocomotion(model)));
        _ = new AnimatedCharacter(scene, new(extended, AnimatedCharacterTests.CreateLocomotion(extended)));
        scene.Initialize(renderer);

        var batch = Assert.Single(renderer.SkinnedBatches);
        Assert.Equal(2, batch.Instances.Length);
        Assert.Equal(extended.AnimatedBounds.Max, batch.BoundsMax);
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
