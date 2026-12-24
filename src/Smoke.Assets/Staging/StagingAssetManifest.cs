using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Assets.Staging;

/// <summary>Manifest describing an external staged 3D asset awaiting review and approval.</summary>
public sealed class StagingAssetManifest
{
    public const string FileName = "manifest.json";

    public string Id { get; init; } = "";

    public string DisplayName { get; init; } = "";

    public ArtStylePreset Style { get; init; } = ArtStylePreset.StylizedHandPainted;

    public DetailTier Detail { get; init; }

    public float TargetHeightMeters { get; init; }

    [JsonConverter(typeof(Vector3JsonConverter))]
    public Vector3 ActualDimensions { get; init; }

    public int TriangleCount { get; init; }

    public StagingAssetStatus Status { get; set; } = StagingAssetStatus.PendingReview;

    public string? ReviewNotes { get; set; }

    public SceneBox? Collider { get; init; }

    public static StagingAssetManifest Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize(stream, AssetJsonContext.Default.StagingAssetManifest)
            ?? throw new InvalidDataException($"Staging manifest '{path}' is empty.");
    }

    public void Save(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var json = ToJson(this);
        File.WriteAllText(path, json);
    }

    public async Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var json = ToJson(this);
        await File.WriteAllTextAsync(path, json, cancellationToken);
    }

    public static string ToJson(StagingAssetManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return JsonSerializer.Serialize(manifest, AssetJsonContext.Default.StagingAssetManifest);
    }

    public static StagingAssetManifest FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, AssetJsonContext.Default.StagingAssetManifest)
            ?? throw new InvalidDataException("JSON string deserialized to null StagingAssetManifest.");
    }
}
