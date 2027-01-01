using Smoke.Assets.World;
using Smoke.Core;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Assets;

public readonly record struct SceneVector(float X, float Y, float Z)
{
    internal Vector3 Value => new(X, Y, Z);
    public static implicit operator SceneVector(Vector3 v) => new(v.X, v.Y, v.Z);
    public static implicit operator Vector3(SceneVector v) => new(v.X, v.Y, v.Z);
}

public sealed record SceneBox(SceneVector Center, SceneVector Size);

[JsonConverter(typeof(JsonStringEnumConverter<SceneVehicleResistance>))]
public enum SceneVehicleResistance : byte { RigidHeavy, PassThroughLight, DestructibleMedium }

/// <summary>Grounded offset from the proxy and the source pose used for its bake.</summary>
public sealed record SceneHlodMember(string Name, SceneVector Offset, SceneVector RotationDegrees, SceneVector Scale);
public sealed record SceneHlodGroup(float SwitchMeters, SceneHlodMember[] Members);

/// <summary>A baked octahedral impostor that replaces the entity's model from <paramref name="SwitchMeters"/> to the camera.</summary>
public sealed record SceneImpostor(string Model, float SwitchMeters);

/// <summary>
/// GPU-placed grass on a landscape, in place of the grass model's blades and cards. Colours are linear RGB; the ground under the
/// grass takes them too.
/// </summary>
public sealed record SceneGrassField(SceneVector RootColor, SceneVector TipColor, SceneVector DryColor,
    SceneVector BlossomColor, SceneVector AccentBlossomColor, float BladeHeight, float BladeWidth, float Spacing,
    float DryShare, float BlossomShare)
{
    public SceneVector? MidColor { get; init; }
    public float? ClumpStrength { get; init; }
    public float? ViewSpaceThicken { get; init; }
    public float? NormalRounding { get; init; }
    public float? Translucency { get; init; }
    public float? SpecularStrength { get; init; }
    public float? SpecularPower { get; init; }
    public float? ShadowSoftness { get; init; }
    public float? AmbientOcclusion { get; init; }
    public float? WindGustStrength { get; init; }
    public float? WindFlutterStrength { get; init; }
    public bool? CastShadows { get; init; }
    public float? BareGround { get; init; }

    [JsonIgnore]
    public GrassFieldStyle Style
    {
        get
        {
            var defaults = new GrassFieldStyle();
            return new GrassFieldStyle
            {
                RootColor = RootColor,
                MidColor = MidColor?.Value,
                TipColor = TipColor,
                DryColor = DryColor,
                BlossomColor = BlossomColor,
                AccentBlossomColor = AccentBlossomColor,
                BladeHeight = BladeHeight,
                BladeWidth = BladeWidth,
                Spacing = Spacing,
                DryShare = DryShare,
                BlossomShare = BlossomShare,
                ClumpStrength = ClumpStrength ?? defaults.ClumpStrength,
                ViewSpaceThicken = ViewSpaceThicken ?? defaults.ViewSpaceThicken,
                NormalRounding = NormalRounding ?? defaults.NormalRounding,
                Translucency = Translucency ?? defaults.Translucency,
                SpecularStrength = SpecularStrength ?? defaults.SpecularStrength,
                SpecularPower = SpecularPower ?? defaults.SpecularPower,
                ShadowSoftness = ShadowSoftness ?? defaults.ShadowSoftness,
                AmbientOcclusion = AmbientOcclusion ?? defaults.AmbientOcclusion,
                WindGustStrength = WindGustStrength ?? defaults.WindGustStrength,
                WindFlutterStrength = WindFlutterStrength ?? defaults.WindFlutterStrength,
                CastShadows = CastShadows ?? defaults.CastShadows,
                BareGround = BareGround ?? defaults.BareGround
            };
        }
    }
}

/// <summary>One authored entity. Parent indices refer to earlier entities in the document.</summary>
public sealed record ScenePlacement(string Name)
{
    public SceneHlodGroup? Hlod { get; init; }
    public SceneImpostor? Impostor { get; init; }
    public int? Parent { get; init; }
    public string? Model { get; init; }
    public string? TerrainDataModel { get; init; }
    public string? ScatterModel { get; init; }
    public string? GrassModel { get; init; }
    public SceneGrassField? GrassField { get; init; }
    public string? DeformableModel { get; init; }
    public SceneVector Position { get; init; }
    public SceneVector RotationDegrees { get; init; }
    public SceneVector Scale { get; init; } = new(1, 1, 1);
    public SceneBox? Collider { get; init; }
    public SceneVehicleResistance? VehicleResistance { get; init; }
    /// <summary>One local ground contact, or three points defining the prop's base.</summary>
    public SceneVector[]? GroundContacts { get; init; }
    public string? Behavior { get; init; }
    public bool? CastsShadow { get; init; }
    public SceneWaterBasin? WaterBasin { get; init; }

    [JsonIgnore]
    public Matrix4x4 LocalTransform
    {
        get
        {
            var rotation = RotationDegrees.Value * (MathF.PI / 180f);
            return Matrix4x4.CreateScale(Scale.Value) *
                Matrix4x4.CreateFromYawPitchRoll(rotation.Y, rotation.X, rotation.Z) * Matrix4x4.CreateTranslation(Position.Value);
        }
    }
}

public sealed record SceneWaterBasin(SceneVector Minimum, SceneVector Maximum, SceneWaterLobe[] Lobes,
    SceneWaterGrade Grade);

public sealed record SceneWaterLobe(float X, float Z, float RadiusX, float RadiusZ);

public sealed record SceneWaterGrade(SceneWaterFade X, SceneWaterFade Z, SceneWaterBand OrchardX, SceneWaterBand OrchardZ,
    float MaximumDepth, float BankBlend, SceneShoreBank? ShoreBank = null);

public sealed record SceneShoreBank(float InnerWidth, float CrestWidth, float OuterWidth, float Freeboard, float ToeDepth);

public sealed record SceneWaterFade(float OuterMinimum, float InnerMinimum, float InnerMaximum, float OuterMaximum);

public sealed record SceneWaterBand(float Start, float End);

public readonly record struct SceneWorldBox(Vector3 Center, Vector3 Size, Quaternion Orientation);

public sealed record SceneProjection(MeshData Mesh, int InstanceCount, RgbaTextureImage[] Images, MeshTexture[] Textures,
    SceneWorldBox[] Colliders);

/// <summary>Optional data-driven world map, biome, weather, and save metadata on an authored <see cref="SceneDocument"/>.</summary>
public sealed record SceneMapMetadata(
    string? MapId = null,
    string? DisplayName = null,
    string? DisplayNameEn = null,
    string? SaveFileName = null,
    string? GameplayScenePath = null,
    string? WeatherProfileId = null,
    float? LatitudeDegrees = null,
    float? DeclinationDegrees = null);

/// <summary>Versioned authoring data shared by the editor, cooker and distributed runtime.</summary>
public sealed record SceneDocument(int Version, ScenePlacement[] Entities)
{
    public const string Extension = ".smscene";
    public const int CurrentVersion = 1;
    private const int MaximumDocumentBytes = 8 * 1024 * 1024;

    public SceneMapMetadata? MapMetadata { get; init; }

    public static SceneDocument Load(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        using var stream = File.OpenRead(path);
        if (stream.Length > MaximumDocumentBytes)
            throw new InvalidDataException("The scene document exceeds 8 MiB.");
        var document = JsonSerializer.Deserialize(stream, AssetJsonContext.Default.SceneDocument)
            ?? throw new InvalidDataException("The scene document is empty.");
        document.Validate();
        return document with
        {
            Entities = document.Entities.Select(entity => entity with
            {
                Model = entity.Model is { } model ? Path.GetFullPath(model, directory) : null,
                Impostor = entity.Impostor is { } impostor
                    ? impostor with { Model = Path.GetFullPath(impostor.Model, directory) }
                    : null,
                TerrainDataModel = FullPath(entity.TerrainDataModel, directory),
                ScatterModel = FullPath(entity.ScatterModel, directory),
                GrassModel = FullPath(entity.GrassModel, directory),
                DeformableModel = FullPath(entity.DeformableModel, directory)
            }).ToArray()
        };
    }

    public Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        Validate();
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var portable = this with
        {
            Entities = Entities.Select(entity => entity with
            {
                Model = entity.Model is { } model ? Path.GetRelativePath(directory, model).Replace('\\', '/') : null,
                Impostor = entity.Impostor is { } impostor
                    ? impostor with { Model = Path.GetRelativePath(directory, impostor.Model).Replace('\\', '/') }
                    : null,
                TerrainDataModel = RelativePath(entity.TerrainDataModel, directory),
                ScatterModel = RelativePath(entity.ScatterModel, directory),
                GrassModel = RelativePath(entity.GrassModel, directory),
                DeformableModel = RelativePath(entity.DeformableModel, directory)
            }).ToArray()
        };
        return AtomicFile.ReplaceAsync(path, (stream, token) =>
            JsonSerializer.SerializeAsync(stream, portable, AssetJsonContext.Default.SceneDocument, token), cancellationToken: cancellationToken);
    }

    private static string? FullPath(string? path, string directory) =>
        path is null ? null : Path.GetFullPath(path, directory);

    private static string? RelativePath(string? path, string directory) =>
        path is null ? null : Path.GetRelativePath(directory, path).Replace('\\', '/');

    public SceneProjection Project(Func<string, StaticModelAsset>? loadModel = null)
    {
        loadModel ??= StaticModelAsset.Load;
        Validate();
        var models = new Dictionary<string, int>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var nodes = new ImportedSceneNode[Entities.Length];
        var meshes = new List<ImportedMesh>();
        var materials = new List<MeshMaterial>();
        var images = new List<RgbaTextureImage>();
        var textures = new List<MeshTexture>();
        for (var index = 0; index < Entities.Length; index++)
        {
            var entity = Entities[index];
            int? mesh = null;
            if (entity.Hlod is null && entity.Model is { } path)
            {
                if (!models.TryGetValue(path, out var binding))
                {
                    binding = meshes.Count;
                    models.Add(path, binding);
                    var asset = loadModel(path);
                    var materialOffset = (uint)materials.Count;
                    var textureOffset = textures.Count;
                    var imageOffset = images.Count;
                    foreach (var material in asset.Mesh.Materials.Span)
                    {
                        materials.Add(material with
                        {
                            BaseColorTextureIndex = material.BaseColorTextureIndex + textureOffset,
                            NormalTextureIndex = material.NormalTextureIndex + textureOffset,
                            MetallicRoughnessTextureIndex = material.MetallicRoughnessTextureIndex + textureOffset,
                            OcclusionTextureIndex = material.OcclusionTextureIndex + textureOffset,
                            EmissiveTextureIndex = material.EmissiveTextureIndex + textureOffset
                        });
                    }
                    foreach (var texture in asset.Textures)
                        textures.Add(texture with { ImageIndex = texture.ImageIndex + imageOffset });
                    images.AddRange(asset.Images);
                    var primitives = asset.Mesh.Primitives.ToArray();
                    for (var primitive = 0; primitive < primitives.Length; primitive++)
                        primitives[primitive] = primitives[primitive] with { MaterialIndex = primitives[primitive].MaterialIndex + materialOffset };
                    meshes.Add(new ImportedMesh(asset.Mesh.Name, asset.Mesh.Vertices.ToArray(), asset.Mesh.Indices.ToArray(), primitives, [], 0));
                }
                mesh = binding;
            }
            nodes[index] = new ImportedSceneNode(entity.Name, entity.Parent, mesh, entity.LocalTransform);
        }
        if (meshes.Count == 0)
            throw new InvalidDataException("Add a model before previewing this scene.");
        var scene = new ImportedScene("Authored scene", nodes, meshes.ToArray(), materials.ToArray(), [], textures.ToArray(), [], []).Instantiate();
        var (_, colliders) = ProjectWorld(scene.Entities);
        return new SceneProjection(scene.CreatePreviewMesh(), scene.MeshInstanceCount, images.ToArray(), textures.ToArray(), colliders);
    }

    /// <summary>Projects the authored hierarchy into world transforms in entity order.</summary>
    public Matrix4x4[] GetWorldTransforms() => GetWorldTransforms(null);

    private Matrix4x4[] GetWorldTransforms(Scene? scene)
    {
        if (scene is null)
        {
            Validate();
            scene = new Scene();
            foreach (var entity in Entities)
                scene.AddEntity(entity.Name, entity.LocalTransform, entity.Parent);
        }

        var world = new Matrix4x4[Entities.Length];
        scene.CopyWorldTransforms(world);
        return world;
    }

    internal (Matrix4x4[] Transforms, SceneWorldBox[] Colliders) ProjectWorld(Scene? scene = null)
    {
        var world = GetWorldTransforms(scene);
        var colliders = new List<SceneWorldBox>();
        for (var index = 0; index < Entities.Length; index++)
        {
            if (Entities[index].Collider is { } box)
                colliders.Add(ProjectBox(box, world[index], Entities[index].Name));
        }
        return (world, colliders.ToArray());
    }

    private static SceneWorldBox ProjectBox(SceneBox box, Matrix4x4 world, string name)
    {
        var x = Vector3.Normalize(new(world.M11, world.M12, world.M13));
        var y = Vector3.Normalize(new(world.M21, world.M22, world.M23));
        var z = Vector3.Normalize(new(world.M31, world.M32, world.M33));
        var center = Vector3.Transform(box.Center.Value, world);
        if (!Matrix4x4.Decompose(world, out var scale, out var orientation, out _) || !IsFinite(center) ||
            !IsFinite(x) || !IsFinite(y) || !IsFinite(z) || MathF.Abs(Vector3.Dot(x, y)) > 0.0001f ||
            MathF.Abs(Vector3.Dot(y, z)) > 0.0001f || MathF.Abs(Vector3.Dot(z, x)) > 0.0001f)
            throw new InvalidDataException($"The collider on '{name}' has an invalid or sheared world transform.");
        var size = Vector3.Abs(scale) * box.Size.Value;
        if (!IsPositive(size))
            throw new InvalidDataException($"The collider on '{name}' has an invalid world size.");
        return new SceneWorldBox(center, size, orientation);
    }

    private void ValidateHlod()
    {
        var placements = Entities.ToLookup(static entity => entity.Name, StringComparer.Ordinal);
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var proxy in Entities)
        {
            if (proxy.Hlod is not { } group)
                continue;
            if (!IsStaticRoot(proxy) || proxy.Collider is not null || proxy.VehicleResistance is not null ||
                proxy.RotationDegrees != default || proxy.Scale != new SceneVector(1, 1, 1) ||
                placements[proxy.Name].Count() != 1 || !float.IsFinite(group.SwitchMeters) ||
                group.SwitchMeters <= 0 || group.Members is not { Length: >= 2 })
                throw new InvalidDataException($"Invalid HLOD proxy '{proxy.Name}'.");

            foreach (var member in group.Members)
            {
                if (member is null || string.IsNullOrWhiteSpace(member.Name) || !assigned.Add(member.Name) ||
                    !IsFinite(member.Offset.Value) || placements[member.Name].Count() != 1)
                    throw new InvalidDataException($"Invalid or repeated member of '{proxy.Name}'.");
                var source = placements[member.Name].First();
                if (!IsStaticRoot(source) || source.Hlod is not null || source.Scale != member.Scale ||
                    source.RotationDegrees != member.RotationDegrees || source.CastsShadow != proxy.CastsShadow)
                    throw new InvalidDataException($"Invalid or outdated HLOD source '{member.Name}'.");
            }
        }

        static bool IsStaticRoot(ScenePlacement entity) => entity is
        {
            Model: not null, Parent: null, GroundContacts: null, Behavior: null, TerrainDataModel: null,
            ScatterModel: null, GrassModel: null, DeformableModel: null, WaterBasin: null
        };
    }

    private void Validate()
    {
        if (Version != CurrentVersion || Entities is not { Length: <= 4096 })
            throw new InvalidDataException("Unsupported scene version or entity count.");
        for (var index = 0; index < Entities.Length; index++)
        {
            var entity = Entities[index];
            if (entity is null || string.IsNullOrWhiteSpace(entity.Name) || entity.Parent is int parent && (uint)parent >= (uint)index ||
                IsEmptyPath(entity.Model) || IsEmptyPath(entity.TerrainDataModel) || IsEmptyPath(entity.ScatterModel) ||
                IsEmptyPath(entity.GrassModel) || IsEmptyPath(entity.DeformableModel) || !IsFinite(entity.Position.Value) ||
                !IsFinite(entity.RotationDegrees.Value) || !IsPositive(entity.Scale.Value) ||
                entity.Collider is { } box && (!IsFinite(box.Center.Value) || !IsPositive(box.Size.Value)))
                throw new InvalidDataException($"Scene entity {index} has an invalid name, parent, model, transform or collider.");
            if (entity.GroundContacts is { } contacts &&
                (contacts.Length is not (1 or 3) || contacts.Any(contact => !IsFinite(contact.Value))))
                throw new InvalidDataException($"Scene entity {index} needs one or three finite ground contacts.");
            if (entity.Impostor is { } impostor && (entity.Model is null || entity.Hlod is not null ||
                string.IsNullOrWhiteSpace(impostor.Model) || !float.IsFinite(impostor.SwitchMeters) || impostor.SwitchMeters <= 0f))
                throw new InvalidDataException($"Scene entity {index} needs a model and a positive impostor switch distance.");
            if (entity.GrassField is { } grass)
            {
                try
                {
                    grass.Style.Validate();
                }
                catch (ArgumentOutOfRangeException exception)
                {
                    throw new InvalidDataException($"Scene entity {index} has an invalid grass field.", exception);
                }
            }
            if (entity.VehicleResistance > SceneVehicleResistance.DestructibleMedium)
                throw new InvalidDataException($"Scene entity {index} has invalid vehicle collision resistance.");
        }

        if (Entities.Any(static entity => entity.Hlod is not null))
            ValidateHlod();

        if (MapMetadata is { } meta &&
            ((meta.LatitudeDegrees is float lat && !float.IsFinite(lat)) ||
             (meta.DeclinationDegrees is float dec && !float.IsFinite(dec))))
            throw new InvalidDataException("Scene map metadata latitude and declination must be finite.");
    }

    private static bool IsEmptyPath(string? path) => path is not null && string.IsNullOrWhiteSpace(path);
    private static bool IsPositive(Vector3 value) => IsFinite(value) && value.X > 0 && value.Y > 0 && value.Z > 0;
    private static bool IsFinite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}

/// <summary>3D coordinate vector for spatial inspection and headless dumps.</summary>
public sealed record SpatialVector(float X, float Y, float Z)
{
    public static SpatialVector From(Vector3 v) => new(v.X, v.Y, v.Z);
}

/// <summary>Axis-aligned world bounding box for spatial scene inspection.</summary>
public sealed record SpatialBounds(SpatialVector Min, SpatialVector Max);

/// <summary>Runtime physics properties for an entity in the spatial scene dump.</summary>
public sealed record SpatialPhysicsState(string BodyType, SpatialVector Velocity, bool IsAwake);

/// <summary>One entity record in the spatial scene dump.</summary>
public sealed record SpatialEntityDump(
    string Name,
    int? Parent,
    SpatialVector Position,
    SpatialVector RotationDegrees,
    SpatialVector Scale,
    SpatialBounds? BoundingBox = null,
    SpatialPhysicsState? Physics = null
);

/// <summary>Versioned spatial scene dump document serialized to camelCase JSON for AI and headless inspection.</summary>
public sealed record SpatialSceneDump(int Version, SpatialEntityDump[] Entities)
{
    public const int CurrentVersion = 1;

    public static string ToJson(SpatialSceneDump dump) =>
        JsonSerializer.Serialize(dump, AssetJsonContext.Default.SpatialSceneDump);
}

// Vector components are fields. Without them, material colors such as AttenuationColor would load as zero.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, IncludeFields = true)]
[JsonSerializable(typeof(SceneDocument))]
[JsonSerializable(typeof(SceneMapMetadata))]
[JsonSerializable(typeof(CookedModelMetadata))]
[JsonSerializable(typeof(CookedCharacterMetadata))]
[JsonSerializable(typeof(SpatialSceneDump))]
[JsonSerializable(typeof(SpatialEntityDump))]
[JsonSerializable(typeof(SpatialBounds))]
[JsonSerializable(typeof(SpatialPhysicsState))]
[JsonSerializable(typeof(SpatialVector))]
[JsonSerializable(typeof(Vector3))]
[JsonSerializable(typeof(SceneBox))]
[JsonSerializable(typeof(SceneVector))]
[JsonSerializable(typeof(MsdfAtlasJsonDocument))]
[JsonSerializable(typeof(MsdfAtlasHeaderJson))]
[JsonSerializable(typeof(MsdfGlyphJson))]
[JsonSerializable(typeof(MsdfBoundsJson))]
[JsonSerializable(typeof(CookedWorldIndex))]
[JsonSerializable(typeof(CookedWorldRegionEntry))]
[JsonSerializable(typeof(CookedSharedAssetEntry))]
[JsonSerializable(typeof(CookedWorldMarkerSummary))]
[JsonSerializable(typeof(CookedWorldRegion))]
[JsonSerializable(typeof(CookedRegionEntity))]
[JsonSerializable(typeof(CookedColliderBox))]
[JsonSerializable(typeof(CookedExtraProperty))]
[JsonSerializable(typeof(SceneQuaternion))]
internal sealed partial class AssetJsonContext : JsonSerializerContext;
