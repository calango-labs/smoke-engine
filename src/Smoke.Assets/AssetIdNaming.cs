using System.Text.RegularExpressions;

namespace Smoke.Assets;

/// <summary>
/// Enforces the single restrictive ASCII <c>snake_case</c> naming contract for newly ingested assets and authored scenes
/// so downstream tools never rely on bilingual or ad-hoc heuristics.
/// </summary>
public static partial class AssetIdNaming
{
    private static readonly string[] CanonicalPrefixes =
    [
        "character_",
        "weapon_",
        "prop_",
        "arch_",
        "terrain_",
        "road_",
        "foliage_",
        "vehicle_",
        "anim_",
        "tex_",
        "sfx_",
        "ui_"
    ];

    public static IReadOnlyList<string> AllowedPrefixes => CanonicalPrefixes;

    [GeneratedRegex(@"^(?:character|weapon|prop|arch|terrain|road|foliage|vehicle|anim|tex|sfx|ui)_[a-z0-9]+(?:_[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex AssetIdRegex();

    [GeneratedRegex(@"^[a-z][a-z0-9]*(?:_[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex SnakeCaseSlugRegex();

    [GeneratedRegex(@"^[a-z][a-z0-9]*(?:_[a-z0-9]+)*\.smscene$", RegexOptions.CultureInvariant)]
    private static partial Regex SceneFileNameRegex();

    public static bool IsValidAssetId(ReadOnlySpan<char> id) =>
        !id.IsEmpty && AssetIdRegex().IsMatch(id);

    public static bool IsValidSnakeCaseSlug(ReadOnlySpan<char> slug) =>
        !slug.IsEmpty && SnakeCaseSlugRegex().IsMatch(slug);

    public static bool IsValidSceneFileName(ReadOnlySpan<char> fileName) =>
        !fileName.IsEmpty && SceneFileNameRegex().IsMatch(fileName);

    public static void ThrowIfInvalidAssetId(string id, string? paramName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id, paramName);
        if (!IsValidAssetId(id.AsSpan()))
        {
            throw new ArgumentException(
                $"Invalid asset id '{id}'. Expected ASCII lowercase snake_case starting with one of: {string.Join(", ", CanonicalPrefixes)}.",
                paramName);
        }
    }

    public static void ThrowIfInvalidSceneFileName(string fileName, string? paramName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName, paramName);
        if (!IsValidSceneFileName(fileName.AsSpan()))
        {
            throw new ArgumentException(
                $"Invalid scene filename '{fileName}'. Expected ASCII lowercase snake_case ending with '.smscene'.",
                paramName);
        }
    }
}
