using Smoke.Assets;
using Smoke.Core;
using System.CommandLine;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Smoke.Cli.CommandLine;

namespace Smoke.Cli.Models;

/// <summary>Cooks single GLB models and animations into the files that a game loads.</summary>
internal static class ModelCommand
{
    public static Command CreateModel()
    {
        var (input, output, compress, report) = CookArguments(StaticModelAsset.CookedExtension);
        var lods = new Option<float[]>("--lods")
        {
            Description = "One or two decreasing triangle ratios, such as 0.45,0.15. Authored _LOD meshes take precedence",
            HelpName = "ratios",
            CustomParser = result => ParseList(result, static text => Ratio(text))
        };
        var box = new Option<bool>("--box-collider") { Description = "Add a box around the model when it has no COL_ meshes" };
        var cook = new Command("cook", "Cook a static model") { input, output, lods, box, compress, report };
        cook.SetAction(async (result, cancellationToken) =>
        {
            var (source, target) = CheckPaths(result.GetRequiredValue(input), result.GetRequiredValue(output), StaticModelAsset.CookedExtension);
            var model = StaticModelAuthoring.LoadGlb(source);
            if (result.GetValue(lods) is { Length: > 0 } ratios)
                model = StaticModelAuthoring.AddLods(model, ratios);
            if (result.GetValue(box))
                model = StaticModelAuthoring.AddBoxCollider(model);
            await model.WriteCookedAsync(target, cancellationToken, result.GetValue(compress)).ConfigureAwait(false);

            var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
            foreach (ref readonly var vertex in model.Mesh.Vertices.Span)
            {
                min = Vector3.Min(min, new(vertex.X, vertex.Y, vertex.Z));
                max = Vector3.Max(max, new(vertex.X, vertex.Y, vertex.Z));
            }
            int[] levels = [.. new[] { model.Lod1Mesh, model.Lod2Mesh }.OfType<Graphics.Abstractions.MeshData>().Select(static mesh => mesh.Indices.Length / 3)];
            var summary = new ModelCookReport(model.Mesh.Name, model.Mesh.Indices.Length / 3, levels, model.Images.Length, model.Colliders.Length,
                [min.X, min.Y, min.Z], [max.X, max.Y, max.Z]);
            WriteOutput(JsonSerializer.Serialize(summary, ModelJsonContext.Default.ModelCookReport), result.GetValue(report));
            return ExitCodes.Success;
        });
        return new("model", "Cook static GLB models") { cook };
    }

    public static Command CreateCharacter()
    {
        var (input, output, compress, report) = CookArguments(SkinnedModelAsset.CookedExtension);
        var lods = new Option<SkinnedLodTarget[]>("--lods")
        {
            Description = "Levels as screen size:triangle ratio, such as 0.35:0.5,0.15:0.2. The screen size is a fraction of the view height",
            HelpName = "levels",
            CustomParser = result => ParseList(result, static text =>
                text.Split(':') is [var size, var ratio] && Ratio(size) is { } screenSize && Ratio(ratio) is { } triangles
                    ? new SkinnedLodTarget(screenSize, triangles)
                    : (SkinnedLodTarget?)null)
        };
        var margin = Number("--bounds-margin", 0.25f, "Space around the clips for IK, ragdolls and blends, in model units", minimum: 0f);
        var cook = new Command("cook", "Cook a skinned model with its skeleton, clips and sockets") { input, output, lods, margin, compress, report };
        cook.SetAction(async (result, cancellationToken) =>
        {
            var (source, target) = CheckPaths(result.GetRequiredValue(input), result.GetRequiredValue(output), SkinnedModelAsset.CookedExtension);
            var levels = result.GetValue(lods) ?? [];
            for (var index = 1; index < levels.Length; index++)
            {
                if (levels[index].ScreenSize >= levels[index - 1].ScreenSize)
                    throw new ArgumentException("Each level of detail needs a smaller screen size than the one before it.");
            }
            var model = SkinnedModelAuthoring.LoadGlb(source, result.GetValue(margin), lods: levels);
            await model.WriteCookedAsync(target, cancellationToken, result.GetValue(compress)).ConfigureAwait(false);

            var bounds = model.AnimatedBounds;
            var summary = new CharacterCookReport(model.Mesh.Mesh.Name, model.Mesh.Mesh.Indices.Length / 3,
                [.. model.Mesh.Lods.ToArray().Select(static lod => lod.Indices.Length / 3)], model.Images.Length, model.Skeleton.JointCount,
                [.. model.Clips.ToArray().Select(static clip => clip.Name)], [bounds.Min.X, bounds.Min.Y, bounds.Min.Z], [bounds.Max.X, bounds.Max.Y, bounds.Max.Z]);
            WriteOutput(JsonSerializer.Serialize(summary, ModelJsonContext.Default.CharacterCookReport), result.GetValue(report));
            return ExitCodes.Success;
        });
        return new("character", "Cook skinned GLB characters") { cook };
    }

    public static Command CreateAnimation()
    {
        var input = new Argument<string>("input") { Description = "Source .glb. Its .motion.json and .direction-only.txt files are read too" };
        var output = CookedFile(AnimationPack.CookedExtension);
        var report = Report();
        var cook = new Command("cook", "Cook the skeleton and every clip, without meshes") { input, output, report };
        cook.SetAction(async (result, cancellationToken) =>
        {
            var (source, target) = CheckPaths(result.GetRequiredValue(input), result.GetRequiredValue(output), AnimationPack.CookedExtension);
            var pack = AnimationPackAuthoring.LoadGlb(source);
            if (pack.Clips.IsEmpty)
                throw new InvalidDataException($"'{source}' has no animations.");
            await AtomicFile.ReplaceAsync(target, (stream, _) =>
            {
                pack.Write(stream);
                return Task.CompletedTask;
            }, cancellationToken: cancellationToken).ConfigureAwait(false);

            var summary = new AnimationCookReport(pack.Skeleton.JointCount,
                [.. pack.Clips.ToArray().Select(static clip => new AnimationClipReport(clip.Name, clip.Duration))]);
            WriteOutput(JsonSerializer.Serialize(summary, ModelJsonContext.Default.AnimationCookReport), result.GetValue(report));
            return ExitCodes.Success;
        });
        return new("animation", "Cook GLB animations") { cook };
    }

    private static Option<string> CookedFile(string extension) => new("--out") { Description = $"Cooked {extension} file", Required = true };

    private static Option<string?> Report() => new("--report") { Description = "Also write the JSON report to this file" };

    private static (Argument<string> Input, Option<string> Output, Option<bool> Compress, Option<string?> Report) CookArguments(string extension) => (
        new("input") { Description = "Source .glb" },
        CookedFile(extension),
        new("--compress-textures") { Description = "Compress cooked textures" },
        Report());

    private static (string Source, string Target) CheckPaths(string source, string target, string extension)
    {
        if (!Path.GetExtension(source).Equals(".glb", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"'{source}' is not a .glb file.");
        // Games choose the loader by extension.
        if (!Path.GetExtension(target).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"The output '{target}' must have the extension {extension}.");
        return (source, target);
    }

    private static T[] ParseList<T>(System.CommandLine.Parsing.ArgumentResult result, Func<string, T?> parse) where T : struct
    {
        var values = new List<T>();
        foreach (var part in result.Tokens.SelectMany(static token => token.Value.Split(',')))
        {
            if (parse(part) is { } value)
                values.Add(value);
            else
                result.AddError($"'{part}' is not a valid level of detail.");
        }
        return [.. values];
    }

    private static float? Ratio(string text) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is > 0f and < 1f ? value : null;
}

internal sealed record ModelCookReport(string Name, int Triangles, int[] LodTriangles, int Images, int Colliders, float[] BoundsMin, float[] BoundsMax);

/// <param name="BoundsMin">Includes every clip and the margin.</param>
internal sealed record CharacterCookReport(string Name, int Triangles, int[] LodTriangles, int Images, int Joints, string[] Clips, float[] BoundsMin, float[] BoundsMax);

internal sealed record AnimationCookReport(int Joints, AnimationClipReport[] Clips);

internal sealed record AnimationClipReport(string Name, float Duration);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(ModelCookReport))]
[JsonSerializable(typeof(CharacterCookReport))]
[JsonSerializable(typeof(AnimationCookReport))]
internal sealed partial class ModelJsonContext : JsonSerializerContext;
