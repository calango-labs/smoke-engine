using System.Text.Json.Serialization;

namespace Smoke.Assets.Staging;

/// <summary>
/// Art style presets used to classify staged 3D assets.
/// <see cref="StylizedHandPainted"/> (Painterly Sombrio / Estilizado Realista) is the official default art style.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArtStylePreset>))]
public enum ArtStylePreset
{
    GrittyPostApoc = 0,
    RealisticPbr,
    StylizedHandPainted,
    LowPolyFlat
}

public static class ArtStylePresetExtensions
{
    public const float PainterlyMinRoughness = 0.65f;
    public const float PainterlyMaxRoughness = 0.95f;

    public static (float Min, float Max) GetRoughnessRange(this ArtStylePreset style) => style switch
    {
        ArtStylePreset.StylizedHandPainted => (PainterlyMinRoughness, PainterlyMaxRoughness),
        ArtStylePreset.GrittyPostApoc => (0.25f, 0.92f),
        ArtStylePreset.RealisticPbr => (0.05f, 1.0f),
        ArtStylePreset.LowPolyFlat => (0.75f, 1.0f),
        _ => (PainterlyMinRoughness, PainterlyMaxRoughness)
    };
}
