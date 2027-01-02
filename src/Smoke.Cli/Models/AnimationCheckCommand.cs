using Smoke.Animation;
using Smoke.Assets;
using System.CommandLine;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Smoke.Cli.CommandLine;

namespace Smoke.Cli.Models;

/// <summary>Checks GLB, <c>.smanim</c> or <c>.smchar</c> clips for sliding feet, abrupt motion, seam errors, root drift and skeleton mismatches.</summary>
internal static class AnimationCheckCommand
{
    public static Command Create()
    {
        var defaults = new AnimationCheckLimits();
        var input = new Argument<string>("input") { Description = "Source .glb, cooked .smanim or cooked .smchar file" };
        var reference = new Option<string?>("--reference") { Description = "Optional reference skeleton (.glb, .smanim or .smchar)" };
        var clipFilter = new Option<string?>("--clip") { Description = "Check only the clip with this exact name" };
        var noLoop = new Option<bool>("--no-loop") { Description = "Disable loop seam checks" };
        var speed = OptionalNumber<float>("--speed", "Expected character speed along +Z for in-place clips, in m/s", minimum: 0f);
        var velocity = new Option<Vector3?>("--velocity")
        {
            Description = "Expected horizontal travel velocity x,z in m/s for in-place clips",
            HelpName = "x,z",
            CustomParser = result =>
            {
                var text = result.Tokens.Count == 1 ? result.Tokens[0].Value : "";
                var parts = text.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length == 2 &&
                    float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                    float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var z) &&
                    float.IsFinite(x) && float.IsFinite(z))
                {
                    return new Vector3(x, 0f, z);
                }
                result.AddError($"'{text}' is not a valid horizontal velocity. Expected 'x,z'.");
                return null;
            }
        };
        var allowRootMotion = new Option<bool>("--allow-root-motion") { Description = "Allow net horizontal root displacement" };
        var ignoreProportions = new Option<bool>("--ignore-proportions") { Description = "Ignore rest-pose joint offset lengths when comparing against --reference" };
        var rigProfile = new Option<string?>("--rig-profile") { Description = "JSON file mapping HumanoidBone names to arrays of joint aliases" };
        var sampleRate = Number("--sample-rate", defaults.SampleRateHz, "Sampling rate in Hz", minimum: 1f);
        var maxFootSlide = Number("--max-foot-slide", defaults.MaxFootSlideMeters, "Maximum foot slide during support, in metres", minimum: 0f);
        var maxSupportHeight = Number("--max-support-height", defaults.MaxSupportHeightMeters, "Height above lowest sole considered grounded, in metres", minimum: 0f);
        var minSupportSeconds = Number("--min-support-seconds", defaults.MinSupportSeconds, "Minimum continuous support duration, in seconds", minimum: 0f);
        var maxAngularSpeed = Number("--max-angular-speed", defaults.MaxAngularSpeedDegreesPerSecond, "Maximum angular speed, in deg/s", minimum: 1f);
        var maxAngularAccel = Number("--max-angular-accel", defaults.MaxAngularAccelerationDegreesPerSecondSquared, "Maximum angular acceleration, in deg/s^2", minimum: 1f);
        var maxLinearSpeed = Number("--max-linear-speed", defaults.MaxLinearSpeedMetersPerSecond, "Maximum model-space linear speed, in m/s", minimum: 0.01f);
        var maxSeamPosition = Number("--max-seam-position", defaults.MaxSeamPositionMeters, "Maximum loop seam position gap, in metres", minimum: 0f);
        var maxSeamRotation = Number("--max-seam-rotation", defaults.MaxSeamRotationDegrees, "Maximum loop seam rotation gap, in degrees", minimum: 0f);
        var maxSeamVelocity = Number("--max-seam-velocity", defaults.MaxSeamVelocityMetersPerSecond, "Minimum loop seam velocity jump threshold, in m/s", minimum: 0f);
        var seamVelocityRatio = Number("--seam-velocity-ratio", defaults.SeamVelocityRatio, "Allowed seam velocity jump ratio vs interior peak", minimum: 0.01f);
        var maxRootDrift = Number("--max-root-drift", defaults.MaxRootDriftMeters, "Maximum unexpected net horizontal root drift, in metres", minimum: 0f);
        var maxRestOffset = Number("--max-rest-offset", defaults.MaxRestOffsetMeters, "Maximum rest-pose joint offset vs reference, in metres", minimum: 0f);
        var maxRestRotation = Number("--max-rest-rotation", defaults.MaxRestRotationDegrees, "Maximum rest-pose joint rotation vs reference, in degrees", minimum: 0f);
        var report = new Option<string?>("--report") { Description = "Also write the JSON report to this file" };

        var command = new Command("check", "Validate animation clips and emit a JSON quality report")
        {
            input, reference, clipFilter, noLoop, speed, velocity, allowRootMotion, ignoreProportions, rigProfile,
            sampleRate, maxFootSlide, maxSupportHeight, minSupportSeconds, maxAngularSpeed, maxAngularAccel,
            maxLinearSpeed, maxSeamPosition, maxSeamRotation, maxSeamVelocity, seamVelocityRatio, maxRootDrift,
            maxRestOffset, maxRestRotation, report
        };

        command.SetAction(result =>
        {
            var speedValue = result.GetValue(speed);
            var velocityValue = result.GetValue(velocity);
            if (speedValue.HasValue && velocityValue.HasValue)
                throw new ArgumentException("Specify either --speed or --velocity, not both.");

            var profile = result.GetValue(rigProfile) is { } profilePath ? LoadProfile(profilePath) : null;
            var inputPath = result.GetRequiredValue(input);
            var (skeleton, loadedClips) = LoadAsset(inputPath, profile);

            var referencePath = result.GetValue(reference);
            Skeleton? referenceSkeleton = referencePath is null ? null : LoadAsset(referencePath, profile).Skeleton;

            AnimationClip[] clips;
            if (result.GetValue(clipFilter) is { } wanted)
            {
                clips = [.. loadedClips.Where(c => string.Equals(c.Name, wanted, StringComparison.Ordinal))];
                if (clips.Length == 0)
                    throw new ArgumentException($"Clip '{wanted}' was not found in '{Path.GetFileName(inputPath)}'.");
            }
            else
            {
                clips = loadedClips;
            }

            Vector3? expectedVelocity = velocityValue ?? (speedValue is { } s ? new Vector3(0f, 0f, s) : null);
            var limits = new AnimationCheckLimits
            {
                SampleRateHz = result.GetValue(sampleRate),
                MaxFootSlideMeters = result.GetValue(maxFootSlide),
                MaxSupportHeightMeters = result.GetValue(maxSupportHeight),
                MinSupportSeconds = result.GetValue(minSupportSeconds),
                MaxAngularSpeedDegreesPerSecond = result.GetValue(maxAngularSpeed),
                MaxAngularAccelerationDegreesPerSecondSquared = result.GetValue(maxAngularAccel),
                MaxLinearSpeedMetersPerSecond = result.GetValue(maxLinearSpeed),
                MaxSeamPositionMeters = result.GetValue(maxSeamPosition),
                MaxSeamRotationDegrees = result.GetValue(maxSeamRotation),
                MaxSeamVelocityMetersPerSecond = result.GetValue(maxSeamVelocity),
                SeamVelocityRatio = result.GetValue(seamVelocityRatio),
                MaxRootDriftMeters = result.GetValue(maxRootDrift),
                MaxRestOffsetMeters = result.GetValue(maxRestOffset),
                MaxRestRotationDegrees = result.GetValue(maxRestRotation)
            };

            var checkReport = AnimationClipChecker.Check(skeleton, clips, referenceSkeleton, new AnimationCheckOptions
            {
                IsLooping = !result.GetValue(noLoop),
                ExpectedVelocity = expectedVelocity,
                AllowRootMotion = result.GetValue(allowRootMotion),
                CheckRestPoseProportions = !result.GetValue(ignoreProportions),
                Limits = limits
            });

            var allIssues = new List<AnimationCheckIssueDto>(checkReport.SkeletonIssues.Length);
            foreach (var issue in checkReport.SkeletonIssues)
                allIssues.Add(ToDto(issue));
            var clipDtos = new AnimationClipCheckDto[checkReport.Clips.Length];
            for (var i = 0; i < checkReport.Clips.Length; i++)
            {
                var c = checkReport.Clips[i];
                var issues = new AnimationCheckIssueDto[c.Issues.Length];
                for (var j = 0; j < c.Issues.Length; j++)
                {
                    issues[j] = ToDto(c.Issues[j]);
                    allIssues.Add(issues[j]);
                }
                clipDtos[i] = new AnimationClipCheckDto(c.ClipName, c.DurationSeconds, c.Passed, issues);
            }

            var output = new AnimationCheckCliReport(
                SchemaVersion: 1,
                Kind: "animation-check",
                Input: Path.GetFileName(inputPath),
                Reference: referencePath is null ? null : Path.GetFileName(referencePath),
                Passed: checkReport.Passed,
                ClipsChecked: clipDtos.Length,
                Limits: new AnimationCheckLimitsDto(
                    limits.SampleRateHz,
                    limits.MaxFootSlideMeters,
                    limits.MaxSupportHeightMeters,
                    limits.MinSupportSeconds,
                    limits.MaxAngularSpeedDegreesPerSecond,
                    limits.MaxAngularAccelerationDegreesPerSecondSquared,
                    limits.MaxLinearSpeedMetersPerSecond,
                    limits.MaxSeamPositionMeters,
                    limits.MaxSeamRotationDegrees,
                    limits.MaxSeamVelocityMetersPerSecond,
                    limits.SeamVelocityRatio,
                    limits.MaxRootDriftMeters,
                    limits.MaxRestOffsetMeters,
                    limits.MaxRestRotationDegrees,
                    limits.MaxRestScaleDelta,
                    limits.MaxJointExtentMeters),
                Clips: clipDtos,
                Issues: [.. allIssues]);

            WriteOutput(JsonSerializer.Serialize(output, AnimationCheckJsonContext.Default.AnimationCheckCliReport), result.GetValue(report));
            return checkReport.Passed ? ExitCodes.Success : ExitCodes.Failed;
        });

        return command;
    }

    private static (Skeleton Skeleton, AnimationClip[] Clips) LoadAsset(string path, HumanoidRigProfile? profile)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Animation input '{path}' was not found.", path);

        var extension = Path.GetExtension(path);
        if (extension.Equals(".glb", StringComparison.OrdinalIgnoreCase))
        {
            var pack = AnimationPackAuthoring.LoadGlb(path, profile);
            return (pack.Skeleton, pack.Clips.ToArray());
        }
        if (extension.Equals(AnimationPack.CookedExtension, StringComparison.OrdinalIgnoreCase))
        {
            var pack = AnimationPack.Load(path, profile);
            return (pack.Skeleton, pack.Clips.ToArray());
        }
        if (extension.Equals(SkinnedModelAsset.CookedExtension, StringComparison.OrdinalIgnoreCase))
        {
            var model = SkinnedModelAsset.LoadCooked(path, profile);
            return (model.Skeleton, model.Clips.ToArray());
        }

        throw new NotSupportedException(
            $"Unsupported animation file extension '{extension}'. Expected .glb, {AnimationPack.CookedExtension}, or {SkinnedModelAsset.CookedExtension}.");
    }

    private static HumanoidRigProfile LoadProfile(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Rig profile '{path}' was not found.", path);
        using var stream = File.OpenRead(path);
        var raw = JsonSerializer.Deserialize(stream, AnimationCheckJsonContext.Default.DictionaryStringStringArray)
            ?? throw new InvalidDataException("Rig profile JSON is empty.");
        var mapped = new Dictionary<HumanoidBone, string[]>(raw.Count);
        foreach (var (key, names) in raw)
        {
            if (!Enum.TryParse<HumanoidBone>(key, ignoreCase: true, out var bone))
                throw new InvalidDataException($"Unknown HumanoidBone '{key}' in rig profile.");
            mapped.Add(bone, names);
        }
        return new HumanoidRigProfile(mapped);
    }

    private static AnimationCheckIssueDto ToDto(AnimationCheckIssue issue) => new(
        issue.Clip,
        issue.Kind,
        issue.Bone,
        issue.TimeSeconds,
        issue.Measured,
        issue.Limit,
        issue.Unit,
        issue.Message);
}

internal sealed record AnimationCheckCliReport(
    int SchemaVersion,
    string Kind,
    string Input,
    string? Reference,
    bool Passed,
    int ClipsChecked,
    AnimationCheckLimitsDto Limits,
    AnimationClipCheckDto[] Clips,
    AnimationCheckIssueDto[] Issues);

internal sealed record AnimationCheckLimitsDto(
    float SampleRateHz,
    float MaxFootSlideMeters,
    float MaxSupportHeightMeters,
    float MinSupportSeconds,
    float MaxAngularSpeedDegreesPerSecond,
    float MaxAngularAccelerationDegreesPerSecondSquared,
    float MaxLinearSpeedMetersPerSecond,
    float MaxSeamPositionMeters,
    float MaxSeamRotationDegrees,
    float MaxSeamVelocityMetersPerSecond,
    float SeamVelocityRatio,
    float MaxRootDriftMeters,
    float MaxRestOffsetMeters,
    float MaxRestRotationDegrees,
    float MaxRestScaleDelta,
    float MaxJointExtentMeters);

internal sealed record AnimationClipCheckDto(
    string ClipName,
    float DurationSeconds,
    bool Passed,
    AnimationCheckIssueDto[] Issues);

internal sealed record AnimationCheckIssueDto(
    string Clip,
    [property: JsonConverter(typeof(JsonStringEnumConverter<AnimationCheckKind>))] AnimationCheckKind Kind,
    string? Bone,
    float TimeSeconds,
    float Measured,
    float Limit,
    string Unit,
    string Message);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(AnimationCheckCliReport))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
internal sealed partial class AnimationCheckJsonContext : JsonSerializerContext;
