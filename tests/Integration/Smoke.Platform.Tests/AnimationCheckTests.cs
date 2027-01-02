using Smoke.Animation;
using Smoke.Assets;
using Smoke.Cli;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class AnimationCheckTests : IDisposable
{
    private const float Speed = 1.2f;
    private readonly string _root = Directory.CreateTempSubdirectory("smoke-anim-check-").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string At(string name) => Path.Combine(_root, name);

    [Fact]
    public void GoodClipsPass()
    {
        var skeleton = BuildHumanoid();
        AssertIssues(AnimationClipChecker.Check(skeleton, BuildIdleClip(skeleton)));
        var walk = BuildInPlaceWalkClip(skeleton, Speed, 1f);
        var result = AnimationClipChecker.Check(skeleton, walk, new() { ExpectedVelocity = new(0f, 0f, Speed) });
        AssertIssues(result);
        Assert.Equal(Speed, result.GroundVelocity!.Value.Z, 2);
        AssertIssues(AnimationClipChecker.Check(skeleton, walk.WithMetadata(new(true, Speed, new(0f, 0f, Speed), [], [], []))));
        AssertIssues(AnimationClipChecker.Check(skeleton, BuildRootMotionWalkClip(skeleton, Speed, 1f), new() { AllowRootMotion = true }));
    }

    [Fact]
    public void ASlidingFootIsFoundWithItsJointAndTime()
    {
        var skeleton = BuildHumanoid();
        var slide = Assert.Single(Issues(AnimationClipChecker.Check(skeleton, BuildSlidingFootClip(skeleton, 0.12f))));
        Assert.Equal(AnimationCheckKind.FootSlide, slide.Kind);
        Assert.True(slide.Joint is "Foot.L" or "Toe.L");
        Assert.Equal(0.12f, slide.Measured, 3);
        Assert.Equal(0.5f, slide.TimeSeconds, 1);

        // The same walk slides when the game moves the character at another speed, and the report says which one fits.
        var walk = BuildInPlaceWalkClip(skeleton, Speed, 1f);
        var wrong = AnimationClipChecker.Check(skeleton, walk, new() { ExpectedVelocity = new(0f, 0f, 2f) });
        AssertIssues(wrong, AnimationCheckKind.FootSlide);
        Assert.Equal(Speed, wrong.GroundVelocity!.Value.Z, 2);
    }

    [Fact]
    public void FeetThatCannotBeMeasuredAreNotReportedAsGood()
    {
        var unknown = BuildHumanoid(mixamoNames: true);
        var result = AnimationClipChecker.Check(unknown, BuildSlidingFootClip(unknown, 0.12f, "mixamorig:LeftFoot"));
        Assert.DoesNotContain(result.Measurements, static m => m.Kind == AnimationCheckKind.FootSlide);
        Assert.Null(result.GroundVelocity);
    }

    [Fact]
    public void AbruptMotionIsFound()
    {
        var skeleton = BuildHumanoid();
        var once = new AnimationCheckOptions { IsLooping = false };
        var snap = AnimationClipChecker.Check(skeleton, BuildAbruptSnapClip(skeleton), once);
        Assert.Contains(Issues(snap), static i => i is { Kind: AnimationCheckKind.AbruptAngularSpeed, Joint: "Head" });
        Assert.Contains(Issues(snap), static i => i is { Kind: AnimationCheckKind.AbruptAngularAcceleration, Joint: "Head" });

        // A jump between two keys is visible long before it is fast.
        var pop = Assert.Single(Issues(AnimationClipChecker.Check(skeleton, BuildNod(skeleton, 60, badKey: 20, jumpDegrees: 9f), once)));
        Assert.Equal((AnimationCheckKind.Pop, "Head"), (pop.Kind, pop.Joint));
        Assert.Equal(20f / 60f, pop.TimeSeconds, 1);

        var jump = new AnimationClip("Jump", skeleton.JointCount, [new(skeleton.IndexOf("Hips"), AnimationPath.Translation, AnimationInterpolation.Linear,
            [0f, 0.5f, 0.52f, 1f], [new(0f, 1f, 0f, 0f), new(0f, 1f, 0f, 0f), new(0f, 1.3f, 0f, 0f), new(0f, 1f, 0f, 0f)])]);
        AssertIssues(AnimationClipChecker.Check(skeleton, jump, once), AnimationCheckKind.AbruptTranslation);
    }

    [Fact]
    public void TheSameMovementMeasuresTheSameAtAnyKeyRate()
    {
        var skeleton = BuildHumanoid();
        var at30 = Acceleration(30);
        Assert.InRange(at30, 1000f, 2000f);
        foreach (var rate in (ReadOnlySpan<int>)[24, 60, 75])
            Assert.InRange(Acceleration(rate) / at30, 0.9f, 1.1f);

        float Acceleration(int rate) => AnimationClipChecker.Check(skeleton, BuildNod(skeleton, rate), new() { IsLooping = false })
            .Measurements.Single(static m => m.Kind == AnimationCheckKind.AbruptAngularAcceleration).Measured;
    }

    [Fact]
    public void BadLoopSeamsAreFoundOnlyInLoops()
    {
        var skeleton = BuildHumanoid();
        var cut = BuildBadSeamClip(skeleton);
        var issues = Issues(AnimationClipChecker.Check(skeleton, cut));
        Assert.Contains(issues, static i => i.Kind == AnimationCheckKind.LoopSeamPosition);
        Assert.Contains(issues, static i => i is { Kind: AnimationCheckKind.LoopSeamRotation, Joint: "Chest" });
        AssertIssues(AnimationClipChecker.Check(skeleton, cut, new() { IsLooping = false }));

        // Both ends have the same pose but opposite speeds.
        AssertIssues(AnimationClipChecker.Check(skeleton, BuildVelocityKinkClip(skeleton)), AnimationCheckKind.LoopSeamVelocity);
    }

    [Fact]
    public void UnexpectedRootDisplacementIsFound()
    {
        var skeleton = BuildHumanoid();
        var issue = Assert.Single(Issues(AnimationClipChecker.Check(skeleton, BuildRootMotionWalkClip(skeleton, Speed, 1f), new() { IsLooping = false })));
        Assert.Equal((AnimationCheckKind.UnexpectedRootDisplacement, "Hips"), (issue.Kind, issue.Joint));
        Assert.Equal(Speed, issue.Measured, 3);
    }

    [Fact]
    public void UnusableClipsAreReported()
    {
        var skeleton = BuildHumanoid();
        AssertIssues(AnimationClipChecker.Check(skeleton, new("Empty", skeleton.JointCount, [])), AnimationCheckKind.EmptyClip);
        AssertIssues(AnimationClipChecker.Check(skeleton, new("Other", 3, BuildIdleClip(skeleton).Tracks[..0])), AnimationCheckKind.SkeletonMismatch);
        var far = new AnimationClip("Far", skeleton.JointCount, [new(skeleton.IndexOf("Head"), AnimationPath.Translation, AnimationInterpolation.Linear,
            [0f, 1f], [Vector4.Zero, new(0f, 50f, 0f, 0f)])]);
        AssertIssues(AnimationClipChecker.Check(skeleton, far), AnimationCheckKind.InvalidPose);
    }

    [Fact]
    public void SkeletonsAreComparedByNameParentAndRestPose()
    {
        var reference = BuildHumanoid();
        Assert.Empty(AnimationClipChecker.CompareSkeletons(BuildHumanoid(), reference));
        Assert.Contains(AnimationClipChecker.CompareSkeletons(BuildHumanoid(skipBone: "Head"), reference), static i => i is { Joint: "Head", Unit: "missing joint" });
        Assert.Contains(AnimationClipChecker.CompareSkeletons(reference, BuildHumanoid(skipBone: "Head")), static i => i is { Joint: "Head", Unit: "extra joint" });
        Assert.Contains(AnimationClipChecker.CompareSkeletons(BuildHumanoid(reparentChestToHips: true), reference), static i => i is { Joint: "Chest", Unit: "other parent" });
        Assert.Contains(AnimationClipChecker.CompareSkeletons(BuildHumanoid(rotateHeadDeg: 15f), reference), static i => i is { Joint: "Head", Unit: "deg" });
        var taller = BuildHumanoid(legScale: 1.2f);
        Assert.NotEmpty(AnimationClipChecker.CompareSkeletons(taller, reference));
        Assert.Empty(AnimationClipChecker.CompareSkeletons(taller, reference, new() { CheckRestPoseProportions = false }));
    }

    [Fact]
    public void TheCommandReportsSourceAndCookedFiles()
    {
        var skeleton = BuildHumanoid();
        var glb = At("walk.glb");
        WriteHumanoidGlb(glb, skeleton, [BuildInPlaceWalkClip(skeleton, Speed, 1f)]);
        var (cooked, _, cookError) = SmokeCliTests.Run("animation", "cook", glb, "--out", At("walk.smanim"));
        Assert.True(cooked == ExitCodes.Success, cookError);
        WriteCharacter(At("character.smchar"), skeleton, [BuildIdleClip(skeleton)]);

        foreach (var (file, extra) in (ReadOnlySpan<(string, string[])>)
                 [(glb, ["--speed", "1.2", "--reference", glb]), (At("walk.smanim"), ["--velocity", "0,1.2", "--reference", glb]), (At("character.smchar"), ["--clip", "Idle"])])
        {
            var (exit, output, error) = SmokeCliTests.Run(["animation", "check", file, "--report", At("report.json"), .. extra]);
            Assert.True(exit == ExitCodes.Success, error + output);
            using var report = JsonDocument.Parse(File.ReadAllText(At("report.json")));
            Assert.True(report.RootElement.GetProperty("passed").GetBoolean());
            Assert.Empty(report.RootElement.GetProperty("issues").EnumerateArray());
            Assert.NotEmpty(report.RootElement.GetProperty("clips")[0].GetProperty("measurements").EnumerateArray());
        }

        Assert.Equal(ExitCodes.InvalidArgumentsOrInput, SmokeCliTests.Run("animation", "check", glb, "--speed", "1", "--velocity", "0,1").ExitCode);
        Assert.Equal(ExitCodes.InvalidArgumentsOrInput, SmokeCliTests.Run("animation", "check", glb, "--clip", "None").ExitCode);
    }

    [Fact]
    public void TheCommandFailsWithTheDefectOfACommonRig()
    {
        var skeleton = BuildHumanoid(mixamoNames: true);
        var glb = At("slide.glb");
        WriteHumanoidGlb(glb, skeleton, [BuildSlidingFootClip(skeleton, 0.1f, "mixamorig:LeftFoot")]);
        var (exit, output, _) = SmokeCliTests.Run("animation", "check", glb);
        Assert.Equal(ExitCodes.Failed, exit);
        using var report = JsonDocument.Parse(output);
        var issue = Assert.Single(report.RootElement.GetProperty("issues").EnumerateArray());
        Assert.Equal("SlidingFoot", issue.GetProperty("clip").GetString());
        Assert.Equal("FootSlide", issue.GetProperty("kind").GetString());
        Assert.StartsWith("mixamorig:Left", issue.GetProperty("joint").GetString(), StringComparison.Ordinal);
        Assert.Equal(0.1f, issue.GetProperty("measured").GetSingle(), 3);
        Assert.Equal(0.025f, issue.GetProperty("limit").GetSingle(), 3);
        Assert.Equal(ExitCodes.Success, SmokeCliTests.Run("animation", "check", glb, "--max-foot-slide", "0.2").ExitCode);

        // Joints renamed by the profile are no longer feet, which the command says instead of passing in silence.
        File.WriteAllText(At("profile.json"), """{ "LeftFoot": ["a"], "RightFoot": ["a"], "LeftToe": ["a"], "RightToe": ["a"] }""");
        var unknown = SmokeCliTests.Run("animation", "check", glb, "--rig-profile", At("profile.json"));
        Assert.Equal(ExitCodes.Success, unknown.ExitCode);
        Assert.Contains("were not checked", unknown.Error, StringComparison.Ordinal);
    }

    private static AnimationCheckMeasurement[] Issues(AnimationClipCheckResult result) => Array.FindAll(result.Measurements, static m => !m.Passed);

    private static void AssertIssues(AnimationClipCheckResult result, params AnimationCheckKind[] expected)
    {
        Assert.Equal(expected, Issues(result).Select(static i => i.Kind));
        Assert.Equal(expected.Length == 0, result.Passed);
    }

    /// <summary>A slow nod of one second, optionally with a jump to another angle.</summary>
    private static AnimationClip BuildNod(Skeleton skeleton, int rate, int badKey = -1, float jumpDegrees = 0f)
    {
        var times = new float[rate + 1];
        var values = new Vector4[rate + 1];
        for (var key = 0; key <= rate; key++)
        {
            times[key] = key / (float)rate;
            var degrees = 40f * MathF.Sin(times[key] * MathF.Tau) + (badKey >= 0 && key >= badKey ? jumpDegrees : 0f);
            var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, float.DegreesToRadians(degrees));
            values[key] = new(rotation.X, rotation.Y, rotation.Z, rotation.W);
        }
        return new("Nod", skeleton.JointCount, [new(skeleton.IndexOf("Head"), AnimationPath.Rotation, AnimationInterpolation.Linear, times, values)]);
    }

    private static Skeleton BuildHumanoid(
        string? skipBone = null,
        bool reparentChestToHips = false,
        float rotateHeadDeg = 0f,
        float legScale = 1f,
        bool mixamoNames = false)
    {
        var specs = new List<(string Name, string? Parent, Vector3 Pos, Quaternion Rot)>
        {
            (mixamoNames ? "mixamorig:Hips" : "Hips", null, new(0f, 1.0f * legScale, 0f), Quaternion.Identity),
            ("Spine", mixamoNames ? "mixamorig:Hips" : "Hips", new(0f, 0.2f, 0f), Quaternion.Identity),
            ("Chest", reparentChestToHips ? (mixamoNames ? "mixamorig:Hips" : "Hips") : "Spine", new(0f, 0.25f, 0f), Quaternion.Identity),
            ("Head", "Chest", new(0f, 0.25f, 0f), rotateHeadDeg == 0f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.UnitY, float.DegreesToRadians(rotateHeadDeg))),
            ("UpperLeg.L", mixamoNames ? "mixamorig:Hips" : "Hips", new(0.1f, -0.05f, 0f), Quaternion.Identity),
            ("LowerLeg.L", "UpperLeg.L", new(0f, -0.45f * legScale, 0f), Quaternion.Identity),
            (mixamoNames ? "mixamorig:LeftFoot" : "Foot.L", "LowerLeg.L", new(0f, -0.45f * legScale, 0f), Quaternion.Identity),
            (mixamoNames ? "mixamorig:LeftToeBase" : "Toe.L", mixamoNames ? "mixamorig:LeftFoot" : "Foot.L", new(0f, -0.05f, 0.15f), Quaternion.Identity),
            ("UpperLeg.R", mixamoNames ? "mixamorig:Hips" : "Hips", new(-0.1f, -0.05f, 0f), Quaternion.Identity),
            ("LowerLeg.R", "UpperLeg.R", new(0f, -0.45f * legScale, 0f), Quaternion.Identity),
            (mixamoNames ? "mixamorig:RightFoot" : "Foot.R", "LowerLeg.R", new(0f, -0.45f * legScale, 0f), Quaternion.Identity),
            (mixamoNames ? "mixamorig:RightToeBase" : "Toe.R", mixamoNames ? "mixamorig:RightFoot" : "Foot.R", new(0f, -0.05f, 0.15f), Quaternion.Identity)
        };
        if (skipBone is not null)
            specs.RemoveAll(s => s.Name == skipBone);

        var names = specs.Select(static s => s.Name).ToArray();
        var parents = specs.Select(s => s.Parent is null ? -1 : Array.IndexOf(names, s.Parent)).ToArray();
        var rest = specs.Select(static s => new JointTransform(s.Pos, s.Rot, Vector3.One)).ToArray();
        var model = new Matrix4x4[names.Length];
        for (var i = 0; i < names.Length; i++)
            model[i] = parents[i] < 0 ? rest[i].ToMatrix() : rest[i].ToMatrix() * model[parents[i]];
        var invBind = model.Select(static m => { Matrix4x4.Invert(m, out var inv); return inv; }).ToArray();
        return new Skeleton(names, parents, rest, invBind);
    }

    private static AnimationClip BuildIdleClip(Skeleton skeleton)
    {
        var chest = skeleton.IndexOf("Chest");
        var times = new float[61];
        var rots = new Vector4[61];
        for (var i = 0; i < times.Length; i++)
        {
            var t = i / 60f;
            times[i] = t;
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.Sin(t * MathF.Tau) * 0.04f);
            rots[i] = new(q.X, q.Y, q.Z, q.W);
        }
        return new("Idle", skeleton.JointCount, [new AnimationTrack(chest, AnimationPath.Rotation, AnimationInterpolation.Linear, times, rots)]);
    }

    /// <summary>Builds a clean in-place walk where each foot slides strictly backward at -speed while grounded and swings forward while raised.</summary>
    private static AnimationClip BuildInPlaceWalkClip(Skeleton skeleton, float speed, float duration)
    {
        var leftFoot = skeleton.IndexOf("Foot.L");
        var rightFoot = skeleton.IndexOf("Foot.R");
        const int frames = 60;
        var times = new float[frames + 1];
        var leftPos = new Vector4[frames + 1];
        var rightPos = new Vector4[frames + 1];
        var leftBase = skeleton.RestPose[leftFoot].Translation;
        var rightBase = skeleton.RestPose[rightFoot].Translation;
        var stanceDist = speed * duration * 0.5f;

        for (var i = 0; i <= frames; i++)
        {
            var phase = (float)i / frames;
            times[i] = phase * duration;
            var l = FootOffset(phase, stanceDist);
            var r = FootOffset((phase + 0.5f) % 1f, stanceDist);
            leftPos[i] = new(leftBase + l, 0f);
            rightPos[i] = new(rightBase + r, 0f);
        }
        return new("Walk", skeleton.JointCount,
        [
            new(leftFoot, AnimationPath.Translation, AnimationInterpolation.Linear, times, leftPos),
            new(rightFoot, AnimationPath.Translation, AnimationInterpolation.Linear, times, rightPos)
        ]);

        static Vector3 FootOffset(float phase, float span)
        {
            // Grounded for [0, 0.5) moving linearly backward at constant speed; raised arc for [0.5, 1).
            if (phase < 0.5f)
            {
                var u = phase * 2f;
                return new(0f, 0f, span * (0.5f - u));
            }
            var swing = (phase - 0.5f) * 2f;
            var s = swing * swing * (3f - 2f * swing);
            return new(0f, MathF.Sin(swing * MathF.PI) * 0.14f, span * (-0.5f + s));
        }
    }

    private static AnimationClip BuildRootMotionWalkClip(Skeleton skeleton, float speed, float duration)
    {
        var hips = skeleton.IndexOf("Hips");
        var leftFoot = skeleton.IndexOf("Foot.L");
        var rightFoot = skeleton.IndexOf("Foot.R");
        const int frames = 60;
        var times = new float[frames + 1];
        var hipPos = new Vector4[frames + 1];
        var leftPos = new Vector4[frames + 1];
        var rightPos = new Vector4[frames + 1];
        var hipBase = skeleton.RestPose[hips].Translation;
        var leftBase = skeleton.RestPose[leftFoot].Translation;
        var rightBase = skeleton.RestPose[rightFoot].Translation;
        var stanceDist = speed * duration * 0.5f;

        for (var i = 0; i <= frames; i++)
        {
            var phase = (float)i / frames;
            var t = phase * duration;
            times[i] = t;
            hipPos[i] = new(hipBase + new Vector3(0f, 0f, speed * t), 0f);
            leftPos[i] = new(leftBase + FootOffset(phase, stanceDist), 0f);
            rightPos[i] = new(rightBase + FootOffset((phase + 0.5f) % 1f, stanceDist), 0f);
        }
        return new("WalkRootMotion", skeleton.JointCount,
        [
            new(hips, AnimationPath.Translation, AnimationInterpolation.Linear, times, hipPos),
            new(leftFoot, AnimationPath.Translation, AnimationInterpolation.Linear, times, leftPos),
            new(rightFoot, AnimationPath.Translation, AnimationInterpolation.Linear, times, rightPos)
        ]);

        static Vector3 FootOffset(float phase, float span)
        {
            if (phase < 0.5f)
                return new(0f, 0f, span * (0.5f - phase * 2f));
            var swing = (phase - 0.5f) * 2f;
            var s = swing * swing * (3f - 2f * swing);
            return new(0f, MathF.Sin(swing * MathF.PI) * 0.14f, span * (-0.5f + s));
        }
    }

    private static AnimationClip BuildSlidingFootClip(Skeleton skeleton, float slideDistance, string leftFootName = "Foot.L")
    {
        var leftFoot = skeleton.IndexOf(leftFootName);
        var rest = skeleton.RestPose[leftFoot].Translation;
        float[] times = [0f, 0.5f, 1f];
        Vector4[] vals =
        [
            new(rest, 0f),
            new(rest + new Vector3(0f, 0f, slideDistance), 0f),
            new(rest, 0f)
        ];
        return new("SlidingFoot", skeleton.JointCount, [new(leftFoot, AnimationPath.Translation, AnimationInterpolation.Linear, times, vals)]);
    }

    private static AnimationClip BuildAbruptSnapClip(Skeleton skeleton)
    {
        var head = skeleton.IndexOf("Head");
        var q0 = Quaternion.Identity;
        var q1 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, float.DegreesToRadians(120f));
        float[] times = [0f, 0.25f, 0.27f, 0.6f];
        Vector4[] vals =
        [
            new(q0.X, q0.Y, q0.Z, q0.W),
            new(q0.X, q0.Y, q0.Z, q0.W),
            new(q1.X, q1.Y, q1.Z, q1.W),
            new(q1.X, q1.Y, q1.Z, q1.W)
        ];
        return new("SnapHead", skeleton.JointCount, [new(head, AnimationPath.Rotation, AnimationInterpolation.Linear, times, vals)]);
    }

    private static AnimationClip BuildBadSeamClip(Skeleton skeleton)
    {
        var chest = skeleton.IndexOf("Chest");
        var q0 = Quaternion.Identity;
        var q1 = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, float.DegreesToRadians(25f));
        float[] times = [0f, 0.5f];
        Vector4[] vals = [new(q0.X, q0.Y, q0.Z, q0.W), new(q1.X, q1.Y, q1.Z, q1.W)];
        return new("BadSeam", skeleton.JointCount, [new(chest, AnimationPath.Rotation, AnimationInterpolation.Linear, times, vals)]);
    }

    private static AnimationClip BuildVelocityKinkClip(Skeleton skeleton)
    {
        var chest = skeleton.IndexOf("Chest");
        const int frames = 60;
        var times = new float[frames + 1];
        var vals = new Vector4[frames + 1];
        for (var i = 0; i <= frames; i++)
        {
            var t = (float)i / frames;
            times[i] = t;
            // Same start and end pose (sin(0) = sin(pi) = 0), opposite velocities at seam!
            var angle = MathF.Sin(t * MathF.PI) * float.DegreesToRadians(40f);
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitX, angle);
            vals[i] = new(q.X, q.Y, q.Z, q.W);
        }
        return new("VelocityKink", skeleton.JointCount, [new(chest, AnimationPath.Rotation, AnimationInterpolation.Linear, times, vals)]);
    }

    private static void WriteCharacter(string path, Skeleton skeleton, AnimationClip[] clips)
    {
        var mesh = Primitives.Cube().Mesh;
        var weights = new MeshSkinWeights[mesh.Vertices.Length];
        Array.Fill(weights, new MeshSkinWeights(0, 0, 0, 0, 1f, 0f, 0f, 0f));
        var skinned = new SkinnedMeshData(mesh, weights, skeleton.JointCount);
        var model = new SkinnedModelAsset(skinned, skeleton, [], [], clips, []);
        model.WriteCookedAsync(path, Token).GetAwaiter().GetResult();
    }

    private static void WriteHumanoidGlb(string path, Skeleton skeleton, AnimationClip[] clips)
    {
        using var bin = new MemoryStream();
        var views = new List<object>();
        var accessors = new List<object>();

        int AddFloats(float[] data, string type, int components)
        {
            while (bin.Length % 4 != 0)
                bin.WriteByte(0);
            var bytes = new byte[data.Length * 4];
            for (var i = 0; i < data.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), data[i]);
            views.Add(new { buffer = 0, byteOffset = (int)bin.Length, byteLength = bytes.Length });
            bin.Write(bytes);
            accessors.Add(new { bufferView = views.Count - 1, componentType = 5126, count = data.Length / components, type });
            return accessors.Count - 1;
        }
        int AddUShorts(ushort[] data)
        {
            while (bin.Length % 4 != 0)
                bin.WriteByte(0);
            var bytes = new byte[data.Length * 2];
            for (var i = 0; i < data.Length; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), data[i]);
            views.Add(new { buffer = 0, byteOffset = (int)bin.Length, byteLength = bytes.Length });
            bin.Write(bytes);
            accessors.Add(new { bufferView = views.Count - 1, componentType = 5123, count = data.Length, type = "SCALAR" });
            return accessors.Count - 1;
        }
        int AddBytes(byte[] data, string type, int components)
        {
            while (bin.Length % 4 != 0)
                bin.WriteByte(0);
            views.Add(new { buffer = 0, byteOffset = (int)bin.Length, byteLength = data.Length });
            bin.Write(data);
            accessors.Add(new { bufferView = views.Count - 1, componentType = 5121, count = data.Length / components, type });
            return accessors.Count - 1;
        }

        // Minimal skinned triangle on node 0; joints occupy nodes 1..JointCount.
        var posAcc = AddFloats([0f, 0f, 0f, 0.1f, 0f, 0f, 0f, 0.1f, 0f], "VEC3", 3);
        var normAcc = AddFloats([0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f], "VEC3", 3);
        var jAcc = AddBytes([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], "VEC4", 4);
        var wAcc = AddFloats([1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f], "VEC4", 4);
        var idxAcc = AddUShorts([0, 1, 2]);

        var invData = new float[skeleton.JointCount * 16];
        for (var j = 0; j < skeleton.JointCount; j++)
        {
            var m = skeleton.InverseBindMatrices[j];
            var o = j * 16;
            invData[o + 0] = m.M11; invData[o + 1] = m.M12; invData[o + 2] = m.M13; invData[o + 3] = m.M14;
            invData[o + 4] = m.M21; invData[o + 5] = m.M22; invData[o + 6] = m.M23; invData[o + 7] = m.M24;
            invData[o + 8] = m.M31; invData[o + 9] = m.M32; invData[o + 10] = m.M33; invData[o + 11] = m.M34;
            invData[o + 12] = m.M41; invData[o + 13] = m.M42; invData[o + 14] = m.M43; invData[o + 15] = m.M44;
        }
        var invAcc = AddFloats(invData, "MAT4", 16);

        var nodes = new List<object> { new { name = "Body", mesh = 0, skin = 0 } };
        var rootNodes = new List<int> { 0 };
        var children = Enumerable.Range(0, skeleton.JointCount).Select(static _ => new List<int>()).ToArray();
        for (var j = 0; j < skeleton.JointCount; j++)
        {
            var parent = skeleton.Parents[j];
            if (parent >= 0)
                children[parent].Add(j + 1);
            else
                rootNodes.Add(j + 1);
        }
        for (var j = 0; j < skeleton.JointCount; j++)
        {
            var r = skeleton.RestPose[j];
            if (children[j].Count > 0)
                nodes.Add(new { name = skeleton.Names[j], translation = (float[])[r.Translation.X, r.Translation.Y, r.Translation.Z], rotation = (float[])[r.Rotation.X, r.Rotation.Y, r.Rotation.Z, r.Rotation.W], children = children[j] });
            else
                nodes.Add(new { name = skeleton.Names[j], translation = (float[])[r.Translation.X, r.Translation.Y, r.Translation.Z], rotation = (float[])[r.Rotation.X, r.Rotation.Y, r.Rotation.Z, r.Rotation.W] });
        }

        var animations = new List<object>();
        foreach (var clip in clips)
        {
            var samplers = new List<object>();
            var channels = new List<object>();
            foreach (var track in clip.Tracks)
            {
                var input = AddFloats(track.Times.ToArray(), "SCALAR", 1);
                var vals = track.Values;
                int output;
                string pathName;
                if (track.Path == AnimationPath.Rotation)
                {
                    var flat = new float[vals.Length * 4];
                    for (var i = 0; i < vals.Length; i++)
                    {
                        flat[i * 4 + 0] = vals[i].X;
                        flat[i * 4 + 1] = vals[i].Y;
                        flat[i * 4 + 2] = vals[i].Z;
                        flat[i * 4 + 3] = vals[i].W;
                    }
                    output = AddFloats(flat, "VEC4", 4);
                    pathName = "rotation";
                }
                else
                {
                    var flat = new float[vals.Length * 3];
                    for (var i = 0; i < vals.Length; i++)
                    {
                        flat[i * 3 + 0] = vals[i].X;
                        flat[i * 3 + 1] = vals[i].Y;
                        flat[i * 3 + 2] = vals[i].Z;
                    }
                    output = AddFloats(flat, "VEC3", 3);
                    pathName = track.Path == AnimationPath.Translation ? "translation" : "scale";
                }
                samplers.Add(new { input, output });
                channels.Add(new { sampler = samplers.Count - 1, target = new { node = track.Joint + 1, path = pathName } });
            }
            animations.Add(new { name = clip.Name, samplers, channels });
        }

        var gltf = new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = rootNodes } },
            nodes,
            meshes = new[] { new { name = "Body", primitives = new[] { new { attributes = new { POSITION = posAcc, NORMAL = normAcc, JOINTS_0 = jAcc, WEIGHTS_0 = wAcc }, indices = idxAcc } } } },
            skins = new[] { new { name = "Skin", joints = Enumerable.Range(1, skeleton.JointCount).ToArray(), inverseBindMatrices = invAcc } },
            animations,
            buffers = new[] { new { byteLength = (int)bin.Length } },
            bufferViews = views,
            accessors
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(gltf);
        var binBytes = bin.ToArray();
        var jsonLen = (json.Length + 3) & ~3;
        var binLen = (binBytes.Length + 3) & ~3;
        var glb = new byte[12 + 8 + jsonLen + 8 + binLen];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0), 0x46546C67u);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8), (uint)glb.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12), (uint)jsonLen);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16), 0x4E4F534Au);
        json.CopyTo(glb.AsSpan(20));
        glb.AsSpan(20 + json.Length, jsonLen - json.Length).Fill((byte)' ');
        var o2 = 20 + jsonLen;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(o2), (uint)binLen);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(o2 + 4), 0x004E4942u);
        binBytes.CopyTo(glb.AsSpan(o2 + 8));
        File.WriteAllBytes(path, glb);
    }
}
