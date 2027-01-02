using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Core;
using Smoke.Graphics.Abstractions;
using System.CommandLine;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Smoke.Cli.CommandLine;

namespace Smoke.Cli.Models;

/// <summary>Cooks GLB models and animations into the files that a game loads.</summary>
internal static class ModelCommand
{
    public static Command CreateModel()
    {
        var batch = new CookBatch(StaticModelAsset.CookedExtension) { GetOtherSources = GlbMeshImporter.GetImageFiles };
        var lods = Lods("One or two levels of detail. Authored _LOD meshes take precedence");
        var box = new Option<bool>("--box-collider") { Description = "Add a box around a model without COL_ meshes" };
        var compress = CompressTextures();
        var cook = new Command("cook", "Cook static models") { lods, box, compress };
        batch.AddTo(cook);
        cook.SetAction((result, cancellationToken) =>
        {
            var levels = result.GetValue(lods) ?? [];
            var (addBox, compresses) = (result.GetValue(box), result.GetValue(compress));
            return batch.RunAsync(result, $"model {Describe(levels)} {addBox} {compresses}", async (source, target, token) =>
            {
                var model = StaticModelAuthoring.LoadGlb(source);
                if (levels.Length != 0)
                    model = StaticModelAuthoring.AddLods(model, levels);
                if (addBox)
                    model = StaticModelAuthoring.AddBoxCollider(model);
                await model.WriteCookedAsync(target, token, compresses).ConfigureAwait(false);
                var (min, max) = GetBounds(model.Mesh);
                return JsonSerializer.SerializeToElement(new ModelCookReport(model.Mesh.Name, model.Mesh.Indices.Length / 3, CountLodTriangles(model),
                    model.Images.Length, model.Colliders.Length, ToArray(min), ToArray(max)), ModelJsonContext.Default.ModelCookReport);
            }, cancellationToken);
        });
        return new("model", "Cook and inspect static models") { cook, CreateInspect() };
    }

    private static Command CreateInspect()
    {
        var input = new Argument<string>("input") { Description = "A .glb or cooked .smasset" };
        var report = new Option<string?>("--report") { Description = "Also write the JSON report to this file" };
        var inspect = new Command("inspect", "Report the size, triangles, materials, colliders and sockets of a static model without cooking it") { input, report };
        inspect.SetAction(result =>
        {
            var model = StaticModelAuthoring.Load(result.GetRequiredValue(input));
            var (min, max) = GetBounds(model.Mesh);
            var materials = model.Mesh.Materials.ToArray();
            var triangles = new int[materials.Length];
            foreach (var primitive in model.Mesh.Primitives.Span)
                triangles[primitive.MaterialIndex] += (int)(primitive.IndexCount / 3);
            var inspection = new ModelInspectionReport(model.Mesh.Name, ToArray(max - min), ToArray(min), ToArray(max),
                model.Mesh.Vertices.Length, model.Mesh.Indices.Length / 3, CountLodTriangles(model),
                [.. materials.Index().Where(item => triangles[item.Index] != 0).Select(item => new MaterialReport(item.Item.Name, triangles[item.Index],
                    SizeOf(item.Item.BaseColorTextureIndex), SizeOf(item.Item.NormalTextureIndex), SizeOf(item.Item.MetallicRoughnessTextureIndex),
                    SizeOf(item.Item.OcclusionTextureIndex), SizeOf(item.Item.EmissiveTextureIndex)))],
                [.. model.Colliders.ToArray().Select(static box => new ColliderReport(ToArray(box.Center), ToArray(box.Size)))],
                [.. model.Sockets.ToArray().Select(static socket => socket.Name)]);
            WriteOutput(JsonSerializer.Serialize(inspection, ModelJsonContext.Default.ModelInspectionReport), result.GetValue(report));
            return ExitCodes.Success;

            int[]? SizeOf(int? texture) => texture is { } index && model.Images[model.Textures[index].ImageIndex] is var image ? [image.Width, image.Height] : null;
        });
        return inspect;
    }

    public static Command CreateCharacter()
    {
        var batch = new CookBatch(SkinnedModelAsset.CookedExtension) { GetOtherSources = GlbMeshImporter.GetImageFiles };
        var lods = Lods("Levels of detail");
        var margin = Number("--bounds-margin", 0.25f, "Space around the clips for IK, ragdolls and blends, in model units", minimum: 0f);
        var compress = CompressTextures();
        var cook = new Command("cook", "Cook skinned models with their skeleton, clips and sockets") { lods, margin, compress };
        batch.AddTo(cook);
        cook.SetAction((result, cancellationToken) =>
        {
            var levels = result.GetValue(lods) ?? [];
            for (var index = 1; index < levels.Length; index++)
            {
                if (levels[index].ScreenSize >= levels[index - 1].ScreenSize)
                    throw new ArgumentException("Each level of detail needs a smaller screen size than the one before it.");
            }
            var (space, compresses) = (result.GetValue(margin), result.GetValue(compress));
            return batch.RunAsync(result, string.Create(CultureInfo.InvariantCulture, $"character {Describe(levels)} {space:R} {compresses}"), async (source, target, token) =>
            {
                var model = SkinnedModelAuthoring.LoadGlb(source, space, lods: levels);
                await model.WriteCookedAsync(target, token, compresses).ConfigureAwait(false);
                var bounds = model.AnimatedBounds;
                return JsonSerializer.SerializeToElement(new CharacterCookReport(model.Mesh.Mesh.Name, model.Mesh.Mesh.Indices.Length / 3,
                    [.. model.Mesh.Lods.ToArray().Select(static lod => lod.Indices.Length / 3)], model.Images.Length, model.Skeleton.JointCount,
                    [.. model.Clips.ToArray().Select(static clip => clip.Name)], ToArray(bounds.Min), ToArray(bounds.Max)), ModelJsonContext.Default.CharacterCookReport);
            }, cancellationToken);
        });
        return new("character", "Cook skinned GLB characters") { cook };
    }

    public static Command CreateAnimation()
    {
        var batch = new CookBatch(AnimationPack.CookedExtension)
        {
            GetOtherSources = static source =>
                [Path.ChangeExtension(source, ".motion.json"), Path.ChangeExtension(source, ".direction-only.txt"), .. GlbMeshImporter.GetImageFiles(source)]
        };
        var cook = new Command("cook", "Cook skeletons and every clip, without meshes. The .motion.json and .direction-only.txt files beside a source are read too");
        batch.AddTo(cook);
        cook.SetAction((result, cancellationToken) => batch.RunAsync(result, "animation", static async (source, target, token) =>
        {
            var pack = AnimationPackAuthoring.LoadGlb(source);
            if (pack.Clips.IsEmpty)
                throw new InvalidDataException("The file has no animations.");
            await AtomicFile.ReplaceAsync(target, (stream, _) =>
            {
                pack.Write(stream);
                return Task.CompletedTask;
            }, cancellationToken: token).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(new AnimationCookReport(pack.Skeleton.JointCount,
                [.. pack.Clips.ToArray().Select(static clip => new AnimationClipReport(clip.Name, clip.Duration))]), ModelJsonContext.Default.AnimationCookReport);
        }, cancellationToken));
        return new("animation", "Cook and check GLB or cooked animations") { cook, AnimationCheckCommand.Create() };
    }

    private static Option<bool> CompressTextures() => new("--compress-textures") { Description = "Compress cooked textures" };

    private static string Describe(LodTarget[] levels) =>
        string.Join(',', levels.Select(static level => string.Create(CultureInfo.InvariantCulture, $"{level.ScreenSize:R}:{level.TriangleRatio:R}")));

    private static int[] CountLodTriangles(StaticModelAsset model) =>
        [.. new[] { model.Lod1Mesh, model.Lod2Mesh }.OfType<MeshData>().Select(static mesh => mesh.Indices.Length / 3)];

    private static (Vector3 Min, Vector3 Max) GetBounds(MeshData mesh)
    {
        var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        foreach (ref readonly var vertex in mesh.Vertices.Span)
        {
            min = Vector3.Min(min, new(vertex.X, vertex.Y, vertex.Z));
            max = Vector3.Max(max, new(vertex.X, vertex.Y, vertex.Z));
        }
        return (min, max);
    }

    private static float[] ToArray(Vector3 value) => [value.X, value.Y, value.Z];
}

internal sealed record ModelCookReport(string Name, int Triangles, int[] LodTriangles, int Images, int Colliders, float[] BoundsMin, float[] BoundsMax);

/// <param name="Size">Width, height and depth in model units.</param>
internal sealed record ModelInspectionReport(string Name, float[] Size, float[] BoundsMin, float[] BoundsMax, int Vertices, int Triangles, int[] LodTriangles,
    MaterialReport[] Materials, ColliderReport[] Colliders, string[] Sockets);

/// <summary>Each texture is its width and height in pixels. Absent textures are left out.</summary>
internal sealed record MaterialReport(string Name, int Triangles, int[]? BaseColor, int[]? Normal, int[]? MetallicRoughness, int[]? Occlusion, int[]? Emissive);

internal sealed record ColliderReport(float[] Center, float[] Size);

/// <param name="BoundsMin">Includes every clip and the margin.</param>
internal sealed record CharacterCookReport(string Name, int Triangles, int[] LodTriangles, int Images, int Joints, string[] Clips, float[] BoundsMin, float[] BoundsMax);

internal sealed record AnimationCookReport(int Joints, AnimationClipReport[] Clips);

internal sealed record AnimationClipReport(string Name, float Duration);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ModelCookReport))]
[JsonSerializable(typeof(ModelInspectionReport))]
[JsonSerializable(typeof(CharacterCookReport))]
[JsonSerializable(typeof(AnimationCookReport))]
internal sealed partial class ModelJsonContext : JsonSerializerContext;
