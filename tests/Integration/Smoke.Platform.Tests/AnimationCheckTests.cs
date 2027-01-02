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
    private readonly string _root = Directory.CreateTempSubdirectory("smoke-anim-check-").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string At(string name) => Path.Combine(_root, name);

    [Fact]
    public void GoodIdleWalkAndRootMotionClipsPassApiAndCli()
    {
        var skeleton = BuildHumanoid();
        var idle = BuildIdleClip(skeleton);
        var walk = BuildInPlaceWalkClip(skeleton, speed: 1.2f, duration: 1f);
        var rootMotion = BuildRootMotionWalkClip(skeleton, speed: 1.2f, duration: 1f);

        Assert.True(AnimationClipChecker.Check(skeleton, [idle]).Passed);
        var walkReport = AnimationClipChecker.Check(skeleton, [walk], options: new() { ExpectedVelocity = new Vector3(0f, 0f, 1.2f) });
        Assert.True(walkReport.Passed, FormatIssues(walkReport));
        var rootReport = AnimationClipChecker.Check(skeleton, [rootMotion], options: new() { AllowRootMotion = true });
        Assert.True(rootReport.Passed, FormatIssues(rootReport));

        // Walk clip with validated metadata passes without explicit ExpectedVelocity.
        var walkWithMeta = walk.WithMetadata(new ClipMotionMetadata(true, 1.2f, new Vector3(0f, 0f, 1.2f), [], [], []));
        Assert.True(AnimationClipChecker.Check(skeleton, [walkWithMeta]).Passed);

        // Save GLB, .smanim and .smchar and verify CLI returns exit code 0.
        var glbPath = At("walk.glb");
        WriteHumanoidGlb(glbPath, skeleton, [walk]);
        var (cookExit, _, cookError) = SmokeCliTests.Run("animation", "cook", glbPath, "--out", At("walk.smanim"));
        Assert.True(cookExit == ExitCodes.Success, cookError);

        var charPath = At("character.smchar");
        WriteCharacter(charPath, skeleton, [idle]);

        foreach (var (file, extra) in (ReadOnlySpan<(string, string[])>)
                 [
                     (glbPath, ["--speed", "1.2", "--reference", glbPath]),
                     (At("walk.smanim"), ["--speed", "1.2", "--reference", glbPath]),
                     (charPath, ["--clip", "Idle"])
                 ])
        {
            var reportPath = At($"report-{Path.GetExtension(file).TrimStart('.')}.json");
            string[] args = ["animation", "check", file, "--report", reportPath, .. extra];
            var (exitCode, output, error) = SmokeCliTests.Run(args);
            Assert.True(exitCode == ExitCodes.Success, $"file={file} exit={exitCode} error={error} out={output}");
            Assert.True(File.Exists(reportPath));
            using var doc = JsonDocument.Parse(output);
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("animation-check", doc.RootElement.GetProperty("kind").GetString());
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Equal(Path.GetFileName(file), doc.RootElement.GetProperty("input").GetString());
        }
    }

    [Fact]
    public void FootSlideIsDetectedOnGroundAndForWrongSpeed()
    {
        var skeleton = BuildHumanoid();
        var sliding = BuildSlidingFootClip(skeleton, slideDistance: 0.12f);
        var report = AnimationClipChecker.Check(skeleton, [sliding]);
        var issue = Assert.Single(report.Clips[0].Issues, static i => i.Kind == AnimationCheckKind.FootSlide);
        Assert.Equal("Foot.L", issue.Bone);
        Assert.True(issue.Measured > issue.Limit);

        // Clean in-place walk checked with wrong expected speed fails FootSlide.
        var walk = BuildInPlaceWalkClip(skeleton, speed: 1.2f, duration: 1f);
        var mismatch = AnimationClipChecker.Check(skeleton, [walk], options: new() { ExpectedVelocity = new Vector3(0f, 0f, 2.0f) });
        Assert.Contains(mismatch.Clips[0].Issues, static i => i.Kind == AnimationCheckKind.FootSlide);

        // CLI returns exit code 1 with structured JSON issue.
        var glbPath = At("sliding.glb");
        WriteHumanoidGlb(glbPath, skeleton, [sliding]);
        var (exitCode, output, error) = SmokeCliTests.Run("animation", "check", glbPath);
        Assert.True(exitCode == ExitCodes.Failed, $"exit={exitCode} err={error}");
        using var doc = JsonDocument.Parse(output);
        Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
        var first = doc.RootElement.GetProperty("issues").EnumerateArray().First(static e => e.GetProperty("kind").GetString() == "FootSlide");
        Assert.Equal("SlidingFoot", first.GetProperty("clip").GetString());
        Assert.Equal("Foot.L", first.GetProperty("bone").GetString());
        Assert.True(first.GetProperty("measured").GetSingle() > first.GetProperty("limit").GetSingle());
    }

    [Fact]
    public void AbruptAngularMotionIsDetected()
    {
        var skeleton = BuildHumanoid();
        var snap = BuildAbruptSnapClip(skeleton);
        var report = AnimationClipChecker.Check(skeleton, [snap], options: new() { IsLooping = false });
        Assert.False(report.Passed);
        Assert.Contains(report.Clips[0].Issues, static i => i.Kind == AnimationCheckKind.AbruptAngularSpeed && i.Bone == "Head");
        Assert.Contains(report.Clips[0].Issues, static i => i.Kind == AnimationCheckKind.AbruptAngularAcceleration && i.Bone == "Head");
    }

    [Fact]
    public void BadLoopSeamsAreDetected()
    {
        var skeleton = BuildHumanoid();

        // Position & rotation discontinuity.
        var cut = BuildBadSeamClip(skeleton);
        var cutReport = AnimationClipChecker.Check(skeleton, [cut], options: new() { IsLooping = true });
        Assert.Contains(cutReport.Clips[0].Issues, static i => i.Kind == AnimationCheckKind.LoopSeamPosition);
        Assert.Contains(cutReport.Clips[0].Issues, static i => i.Kind == AnimationCheckKind.LoopSeamRotation && i.Bone == "Chest");
        // Disabling loop skips seam checks.
        var nonLoopReport = AnimationClipChecker.Check(skeleton, [cut], options: new() { IsLooping = false });
        Assert.DoesNotContain(nonLoopReport.Clips[0].Issues, static i => i.Kind is AnimationCheckKind.LoopSeamPosition or AnimationCheckKind.LoopSeamRotation);

        // Velocity kink: start and end poses are identical, velocity jumps at seam.
        var kink = BuildVelocityKinkClip(skeleton);
        var kinkReport = AnimationClipChecker.Check(skeleton, [kink], options: new() { IsLooping = true });
        Assert.Contains(kinkReport.Clips[0].Issues, static i => i.Kind == AnimationCheckKind.LoopSeamVelocity);
        Assert.DoesNotContain(kinkReport.Clips[0].Issues, static i => i.Kind == AnimationCheckKind.LoopSeamPosition);
    }

    [Fact]
    public void UnexpectedRootDisplacementIsDetected()
    {
        var skeleton = BuildHumanoid();
        var walk = BuildRootMotionWalkClip(skeleton, speed: 1.2f, duration: 1f);
        var report = AnimationClipChecker.Check(skeleton, [walk], options: new() { AllowRootMotion = false, IsLooping = false });
        var issue = Assert.Single(report.Clips[0].Issues, static i => i.Kind == AnimationCheckKind.UnexpectedRootDisplacement);
        Assert.Equal("Hips", issue.Bone);
        Assert.True(issue.Measured > 1.0f);
    }

    [Fact]
    public void SkeletonMismatchesAreDetectedAndProportionsCanBeIgnored()
    {
        var reference = BuildHumanoid();
        var missing = BuildHumanoid(skipBone: "Head");
        var reparented = BuildHumanoid(reparentChestToHips: true);
        var rotated = BuildHumanoid(rotateHeadDeg: 15f);
        var taller = BuildHumanoid(legScale: 1.2f);

        Assert.Contains(AnimationClipChecker.CheckSkeletonCompatibility(missing, reference),
            static i => i.Kind == AnimationCheckKind.SkeletonMismatch && i.Bone == "Head");
        Assert.Contains(AnimationClipChecker.CheckSkeletonCompatibility(reparented, reference),
            static i => i.Kind == AnimationCheckKind.SkeletonMismatch && i.Bone == "Chest");
        Assert.Contains(AnimationClipChecker.CheckSkeletonCompatibility(rotated, reference),
            static i => i.Kind == AnimationCheckKind.SkeletonMismatch && i.Bone == "Head");
        Assert.Contains(AnimationClipChecker.CheckSkeletonCompatibility(taller, reference),
            static i => i.Kind == AnimationCheckKind.SkeletonMismatch);
        Assert.Empty(AnimationClipChecker.CheckSkeletonCompatibility(taller, reference, new() { CheckRestPoseProportions = false }));
    }

    [Fact]
    public void ConfigurableLimitsAndRigProfileWork()
    {
        var skeleton = BuildHumanoid();
        var sliding = BuildSlidingFootClip(skeleton, slideDistance: 0.04f);
        Assert.False(AnimationClipChecker.Check(skeleton, [sliding]).Passed);
        Assert.True(AnimationClipChecker.Check(skeleton, [sliding], options: new()
        {
            Limits = new AnimationCheckLimits { MaxFootSlideMeters = 0.1f }
        }).Passed);

        var glbPath = At("alias.glb");
        var aliased = BuildHumanoid(useCustomNames: true);
        var aliasedSlide = BuildSlidingFootClip(aliased, slideDistance: 0.1f, leftFootName: "custom_foot_l");
        WriteHumanoidGlb(glbPath, aliased, [aliasedSlide]);
        var profilePath = At("profile.json");
        File.WriteAllText(profilePath, """
            {
              "Hips": ["custom_hips"],
              "LeftFoot": ["custom_foot_l"],
              "LeftToe": ["custom_toe_l"],
              "RightFoot": ["custom_foot_r"],
              "RightToe": ["custom_toe_r"]
            }
            """);
        var (exitCode, output, error) = SmokeCliTests.Run("animation", "check", glbPath, "--rig-profile", profilePath);
        Assert.True(exitCode == ExitCodes.Failed, $"exit={exitCode} err={error}");
        Assert.Contains("custom_foot_l", output, StringComparison.Ordinal);

        // Mutually exclusive --speed and --velocity returns exit code 2.
        var (badExit, _, _) = SmokeCliTests.Run("animation", "check", glbPath, "--speed", "1", "--velocity", "0,1");
        Assert.Equal(ExitCodes.InvalidArgumentsOrInput, badExit);
    }

    private static string FormatIssues(AnimationCheckReport report) =>
        string.Join("; ", report.SkeletonIssues.Concat(report.Clips.SelectMany(static c => c.Issues)).Select(static i => $"{i.Kind}:{i.Bone}:{i.Message}"));

    private static Skeleton BuildHumanoid(
        string? skipBone = null,
        bool reparentChestToHips = false,
        float rotateHeadDeg = 0f,
        float legScale = 1f,
        bool useCustomNames = false)
    {
        var specs = new List<(string Name, string? Parent, Vector3 Pos, Quaternion Rot)>
        {
            (useCustomNames ? "custom_hips" : "Hips", null, new(0f, 1.0f * legScale, 0f), Quaternion.Identity),
            ("Spine", useCustomNames ? "custom_hips" : "Hips", new(0f, 0.2f, 0f), Quaternion.Identity),
            ("Chest", reparentChestToHips ? (useCustomNames ? "custom_hips" : "Hips") : "Spine", new(0f, 0.25f, 0f), Quaternion.Identity),
            ("Head", "Chest", new(0f, 0.25f, 0f), rotateHeadDeg == 0f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.UnitY, float.DegreesToRadians(rotateHeadDeg))),
            ("UpperLeg.L", useCustomNames ? "custom_hips" : "Hips", new(0.1f, -0.05f, 0f), Quaternion.Identity),
            ("LowerLeg.L", "UpperLeg.L", new(0f, -0.45f * legScale, 0f), Quaternion.Identity),
            (useCustomNames ? "custom_foot_l" : "Foot.L", "LowerLeg.L", new(0f, -0.45f * legScale, 0f), Quaternion.Identity),
            (useCustomNames ? "custom_toe_l" : "Toe.L", useCustomNames ? "custom_foot_l" : "Foot.L", new(0f, -0.05f, 0.15f), Quaternion.Identity),
            ("UpperLeg.R", useCustomNames ? "custom_hips" : "Hips", new(-0.1f, -0.05f, 0f), Quaternion.Identity),
            ("LowerLeg.R", "UpperLeg.R", new(0f, -0.45f * legScale, 0f), Quaternion.Identity),
            (useCustomNames ? "custom_foot_r" : "Foot.R", "LowerLeg.R", new(0f, -0.45f * legScale, 0f), Quaternion.Identity),
            (useCustomNames ? "custom_toe_r" : "Toe.R", useCustomNames ? "custom_foot_r" : "Foot.R", new(0f, -0.05f, 0.15f), Quaternion.Identity)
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
