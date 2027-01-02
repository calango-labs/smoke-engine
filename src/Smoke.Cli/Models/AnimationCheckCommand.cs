using Smoke.Animation;
using Smoke.Assets;
using System.CommandLine;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Smoke.Cli.CommandLine;

namespace Smoke.Cli.Models;

/// <summary>Checks the clips of a source or cooked file for sliding feet, abrupt motion, bad seams, root drift and mismatched skeletons.</summary>
internal static class AnimationCheckCommand
{
    /// <summary>Foot and hip names of the rigs sold with animation packs, used when the file has neither Smoke names nor a profile.</summary>
    private static readonly Dictionary<HumanoidBone, string[]> CommonNames = new()
    {
        [HumanoidBone.Hips] = ["mixamorig:Hips", "pelvis", "Pelvis"],
        [HumanoidBone.LeftFoot] = ["mixamorig:LeftFoot", "foot_l", "LeftFoot"],
        [HumanoidBone.RightFoot] = ["mixamorig:RightFoot", "foot_r", "RightFoot"],
        [HumanoidBone.LeftToe] = ["mixamorig:LeftToeBase", "ball_l", "LeftToeBase", "LeftToes"],
        [HumanoidBone.RightToe] = ["mixamorig:RightToeBase", "ball_r", "RightToeBase", "RightToes"]
    };

    public static Command Create()
    {
        var defaults = new AnimationCheckLimits();
        var input = new Argument<string>("input") { Description = "Source .glb, cooked .smanim or cooked .smchar file" };
        var reference = new Option<string?>("--reference") { Description = "Skeleton that will play the clips (.glb, .smanim or .smchar)" };
        var clipName = new Option<string?>("--clip") { Description = "Check only the clip with this exact name" };
        var noLoop = new Option<bool>("--no-loop") { Description = "The clips play once, so their ends do not have to meet" };
        var speed = OptionalNumber<float>("--speed", "Speed along +Z at which the game plays an in-place clip, in m/s", minimum: 0f);
        var velocity = new Option<Vector3?>("--velocity")
        {
            Description = "The same for any direction, in m/s. Use --velocity=x,z when x is negative",
            HelpName = "x,z",
            CustomParser = static result => ParseVelocity(result)
        };
        var allowRootMotion = new Option<bool>("--allow-root-motion") { Description = "The clips move the character themselves" };
        var ignoreProportions = new Option<bool>("--ignore-proportions") { Description = "Accept other bone lengths than --reference" };
        var rigProfile = new Option<string?>("--rig-profile") { Description = "JSON file with joint names for each HumanoidBone. Mixamo and Unreal feet are known" };
        var maxFootSlide = Number("--max-foot-slide", defaults.MaxFootSlideMeters, "Largest slide of a planted foot, in metres", minimum: 0f);
        var maxSupportHeight = Number("--max-support-height", defaults.MaxSupportHeightMeters, "Height above its lowest point at which a foot is still planted, in metres", minimum: 0f);
        var maxAngularSpeed = Number("--max-angular-speed", defaults.MaxAngularSpeedDegreesPerSecond, "Largest local turn speed, in deg/s", minimum: 0f);
        var maxAngularAcceleration = Number("--max-angular-accel", defaults.MaxAngularAccelerationDegreesPerSecondSquared, "Largest change of local turn speed, in deg/s^2", minimum: 0f);
        var maxPop = Number("--max-pop", defaults.MaxPopDegrees, "Largest jump between neighbouring keys, in degrees. Use 1 for idles", minimum: 0f);
        var maxTranslationSpeed = Number("--max-translation-speed", defaults.MaxTranslationSpeedMetersPerSecond, "Largest speed of a joint relative to its parent, in m/s", minimum: 0f);
        var maxSeamPosition = Number("--max-seam-position", defaults.MaxSeamPositionMeters, "Largest gap between the ends of a loop, in metres", minimum: 0f);
        var maxSeamRotation = Number("--max-seam-rotation", defaults.MaxSeamRotationDegrees, "Largest rotation between the ends of a loop, in degrees", minimum: 0f);
        var maxSeamVelocity = Number("--max-seam-velocity", defaults.MaxSeamVelocityMetersPerSecond, "Change of velocity at the seam that is always accepted, in m/s", minimum: 0.001f);
        var maxRootDrift = Number("--max-root-drift", defaults.MaxRootDriftMeters, "Largest horizontal displacement of an in-place clip, in metres", minimum: 0f);
        var report = new Option<string?>("--report") { Description = "Also write the JSON report to this file" };

        var command = new Command("check", "Find sliding feet, abrupt motion, bad loop seams, root drift and mismatched skeletons")
        {
            input, reference, clipName, noLoop, speed, velocity, allowRootMotion, ignoreProportions, rigProfile,
            maxFootSlide, maxSupportHeight, maxAngularSpeed, maxAngularAcceleration, maxPop, maxTranslationSpeed,
            maxSeamPosition, maxSeamRotation, maxSeamVelocity, maxRootDrift, report
        };

        command.SetAction(result =>
        {
            var forward = result.GetValue(speed);
            var expectedVelocity = result.GetValue(velocity);
            if (forward is not null && expectedVelocity is not null)
                throw new ArgumentException("Specify either --speed or --velocity, not both.");

            var profile = LoadProfile(result.GetValue(rigProfile));
            var inputPath = result.GetRequiredValue(input);
            var (skeleton, clips) = LoadClips(inputPath, profile);
            if (result.GetValue(clipName) is { } wanted)
                clips = Array.FindAll(clips, clip => clip.Name == wanted);
            if (clips.Length == 0)
                throw new InvalidDataException($"'{inputPath}' has no such clip.");

            var options = new AnimationCheckOptions
            {
                IsLooping = !result.GetValue(noLoop),
                ExpectedVelocity = expectedVelocity ?? (forward is { } z ? new(0f, 0f, z) : null),
                AllowRootMotion = result.GetValue(allowRootMotion),
                CheckRestPoseProportions = !result.GetValue(ignoreProportions),
                Limits = new()
                {
                    MaxFootSlideMeters = result.GetValue(maxFootSlide),
                    MaxSupportHeightMeters = result.GetValue(maxSupportHeight),
                    MaxAngularSpeedDegreesPerSecond = result.GetValue(maxAngularSpeed),
                    MaxAngularAccelerationDegreesPerSecondSquared = result.GetValue(maxAngularAcceleration),
                    MaxPopDegrees = result.GetValue(maxPop),
                    MaxTranslationSpeedMetersPerSecond = result.GetValue(maxTranslationSpeed),
                    MaxSeamPositionMeters = result.GetValue(maxSeamPosition),
                    MaxSeamRotationDegrees = result.GetValue(maxSeamRotation),
                    MaxSeamVelocityMetersPerSecond = result.GetValue(maxSeamVelocity),
                    MaxRootDriftMeters = result.GetValue(maxRootDrift)
                }
            };

            var mismatches = result.GetValue(reference) is { } referencePath
                ? AnimationClipChecker.CompareSkeletons(skeleton, LoadClips(referencePath, profile).Skeleton, options)
                : [];
            var checks = Array.ConvertAll(clips, clip => AnimationClipChecker.Check(skeleton, clip, options));
            var output = new AnimationCheckReport(
                SchemaVersion: 1,
                Kind: "animation-check",
                Input: Path.GetFileName(inputPath),
                Passed: mismatches.Length == 0 && Array.TrueForAll(checks, static check => check.Passed),
                Issues: [.. mismatches.Select(static issue => Describe(null, issue)),
                    .. checks.SelectMany(static check => check.Measurements.Where(static m => !m.Passed).Select(m => Describe(check.Clip, m)))],
                Clips: Array.ConvertAll(checks, static check => new AnimationCheckClip(
                    check.Clip,
                    check.Passed,
                    check.DurationSeconds,
                    check.GroundVelocity is { } ground ? [ground.X, ground.Z] : null,
                    Array.ConvertAll(check.Measurements, m => Describe(check.Clip, m)))));
            WriteOutput(JsonSerializer.Serialize(output, AnimationCheckJsonContext.Default.AnimationCheckReport), result.GetValue(report));
            foreach (var check in checks)
            {
                if (!Array.Exists(check.Measurements, static m => m.Kind == AnimationCheckKind.FootSlide))
                    Console.Error.WriteLine($"Warning: the feet of '{check.Clip}' were not checked. No known foot joint is planted. Name them with --rig-profile.");
            }
            return output.Passed ? ExitCodes.Success : ExitCodes.Failed;
        });
        return command;
    }

    private static AnimationCheckEntry Describe(string? clip, AnimationCheckMeasurement value) =>
        new(clip, value.Kind, value.Joint, value.TimeSeconds, value.Measured, value.Limit, value.Unit);

    private static Vector3? ParseVelocity(System.CommandLine.Parsing.ArgumentResult result)
    {
        var text = result.Tokens[0].Value;
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 2 &&
            float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
            float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var z) &&
            float.IsFinite(x) && float.IsFinite(z))
            return new(x, 0f, z);
        result.AddError($"'{text}' is not a horizontal velocity. Expected 'x,z'.");
        return null;
    }

    private static (Skeleton Skeleton, AnimationClip[] Clips) LoadClips(string path, HumanoidRigProfile profile)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Animation file '{path}' was not found.", path);
        var extension = Path.GetExtension(path);
        if (extension.Equals(SkinnedModelAsset.CookedExtension, StringComparison.OrdinalIgnoreCase))
        {
            var model = SkinnedModelAsset.LoadCooked(path, profile);
            return (model.Skeleton, model.Clips.ToArray());
        }
        var isCooked = extension.Equals(AnimationPack.CookedExtension, StringComparison.OrdinalIgnoreCase);
        if (!isCooked && !extension.Equals(".glb", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"'{path}' must be a .glb, {AnimationPack.CookedExtension} or {SkinnedModelAsset.CookedExtension} file.");
        var pack = isCooked ? AnimationPack.Load(path, profile) : AnimationPackAuthoring.LoadGlb(path, profile);
        return (pack.Skeleton, pack.Clips.ToArray());
    }

    private static HumanoidRigProfile LoadProfile(string? path)
    {
        var names = new Dictionary<HumanoidBone, string[]>(CommonNames);
        if (path is not null)
        {
            using var stream = File.OpenRead(path);
            var authored = JsonSerializer.Deserialize(stream, AnimationCheckJsonContext.Default.DictionaryStringStringArray)
                ?? throw new InvalidDataException($"'{path}' is empty.");
            foreach (var (key, joints) in authored)
            {
                if (!Enum.TryParse<HumanoidBone>(key, ignoreCase: true, out var bone))
                    throw new InvalidDataException($"'{path}' names '{key}', which is not a HumanoidBone.");
                names[bone] = joints;
            }
        }
        return new(names);
    }
}

/// <param name="Issues">The measurements above their limit.</param>
internal sealed record AnimationCheckReport(int SchemaVersion, string Kind, string Input, bool Passed, AnimationCheckEntry[] Issues, AnimationCheckClip[] Clips);

/// <param name="GroundVelocity">Velocity x, z that would keep the planted feet still. Null when no foot is planted.</param>
internal sealed record AnimationCheckClip(string Clip, bool Passed, float DurationSeconds, float[]? GroundVelocity, AnimationCheckEntry[] Measurements);

internal sealed record AnimationCheckEntry(
    string? Clip,
    [property: JsonConverter(typeof(JsonStringEnumConverter<AnimationCheckKind>))] AnimationCheckKind Kind,
    string? Joint,
    float TimeSeconds,
    float Measured,
    float Limit,
    string Unit);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(AnimationCheckReport))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
internal sealed partial class AnimationCheckJsonContext : JsonSerializerContext;
