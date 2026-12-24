using Smoke.Graphics.Abstractions;

namespace Smoke.World;

/// <summary>
/// Data-driven seasonal climate envelopes and weather regime tables for a world region.
/// </summary>
public readonly record struct RegionWeatherProfile(
    string ProfileId,
    ClimateProfile WetSeason,
    ClimateProfile DrySeason,
    WeatherRegimeProfile[] WetSeasonRegimes,
    WeatherRegimeProfile[] DrySeasonRegimes)
{
    public ClimateProfile GetClimate(bool isDrySeason) => isDrySeason ? DrySeason : WetSeason;

    public WeatherRegimeProfile[] GetRegimes(bool isDrySeason) =>
        isDrySeason ? DrySeasonRegimes : WetSeasonRegimes;
}

/// <summary>
/// Data-driven solar, atmospheric, fog, and color-grading configuration for a terrain biome.
/// </summary>
public readonly record struct TerrainBiomeProperties(
    string BiomeId,
    float LatitudeDegrees,
    float DeclinationDegrees,
    float FogStartMeters,
    float FogEndMeters,
    float SunScale,
    float AmbientScale,
    float HeightFogScale,
    float ExposureScale,
    float OcclusionStrength,
    float OcclusionRadius,
    ColorGrade ColorGrade,
    float ShadowDistanceMeters)
{
    public static TerrainBiomeProperties Default { get; } = new(
        BiomeId: "default",
        LatitudeDegrees: -4f,
        DeclinationDegrees: 12f,
        FogStartMeters: 160f,
        FogEndMeters: 900f,
        SunScale: 1.22f,
        AmbientScale: 2.0f,
        HeightFogScale: 0.55f,
        ExposureScale: 0.74f,
        OcclusionStrength: 1.0f,
        OcclusionRadius: 2.2f,
        // Film-like grade for ToneMapper.Hable: cool, slightly lifted shadows and cream highlights.
        ColorGrade: new(
            1.02f,
            1.05f,
            0f,
            new(0.91f, 0.985f, 1.01f),
            new(1.03f, 1.0f, 0.945f)),
        ShadowDistanceMeters: 220f);
}

/// <summary>
/// Data-driven procedural flora and ground-dressing distribution parameters per chunk.
/// </summary>
public readonly record struct FloraDistributionTable(
    int CellsPerAxis,
    float NoiseFrequency,
    float DensityThreshold,
    float MaxSlopeDegrees,
    float ExclusionCutoff,
    int Seed,
    float GrassWeight = 1f,
    float ShrubWeight = 1f,
    float RockWeight = 1f,
    float BranchWeight = 1f,
    float DebrisWeight = 1f,
    float MoundWeight = 1f)
{
    public static FloraDistributionTable Default { get; } = new(
        CellsPerAxis: 40,
        NoiseFrequency: 0.022f,
        DensityThreshold: 0.44f,
        MaxSlopeDegrees: 34f,
        ExclusionCutoff: 0.25f,
        Seed: 1847);
}
