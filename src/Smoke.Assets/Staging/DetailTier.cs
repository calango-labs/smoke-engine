using System.Text.Json.Serialization;

namespace Smoke.Assets.Staging;

/// <summary>Detail tiers defining budget constraints for triangles and textures.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DetailTier>))]
public enum DetailTier
{
    HeroProp,
    StandardProp,
    BackgroundDressing,
    Character,
    Weapon
}

public static class DetailTierExtensions
{
    public const int CharacterMaxTriangles = 60_000;
    public const int CharacterMaxTextureResolution = 2048;
    public const float Lod1TargetRatio = 0.45f;
    public const float Lod2TargetRatio = 0.16f;
    public const int MaxConvexColliderTriangles = 64;

    public const int WeaponMaxTriangles = 15_000;
    public const int WeaponMaxTextureResolution = 2048;
    public const float WeaponLod1TargetRatio = 0.35f;
    public const float WeaponLod2TargetRatio = 0.15f;
    public const float WeaponMinRoughness = 0.55f;
    public const float WeaponMaxRoughness = 0.95f;

    public const int HeroPropMaxTriangles = 40_000;
    public const int HeroPropMaxTextureResolution = 2048;

    public const int StandardPropMaxTriangles = 12_000;
    public const int StandardPropMaxTextureResolution = 2048;

    public const int BackgroundDressingMaxTriangles = 2_500;
    public const int BackgroundDressingMaxTextureResolution = 1024;

    public static int GetMaxTriangles(this DetailTier tier) => tier switch
    {
        DetailTier.Character => CharacterMaxTriangles,
        DetailTier.Weapon => WeaponMaxTriangles,
        DetailTier.HeroProp => HeroPropMaxTriangles,
        DetailTier.StandardProp => StandardPropMaxTriangles,
        DetailTier.BackgroundDressing => BackgroundDressingMaxTriangles,
        _ => StandardPropMaxTriangles
    };

    public static int GetMaxTextureResolution(this DetailTier tier) => tier switch
    {
        DetailTier.Character => CharacterMaxTextureResolution,
        DetailTier.Weapon => WeaponMaxTextureResolution,
        DetailTier.HeroProp => HeroPropMaxTextureResolution,
        DetailTier.StandardProp => StandardPropMaxTextureResolution,
        DetailTier.BackgroundDressing => BackgroundDressingMaxTextureResolution,
        _ => StandardPropMaxTextureResolution
    };

    public static bool IsOverBudget(this DetailTier tier, int triangleCount) =>
        triangleCount > tier.GetMaxTriangles();
}
