using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.World;

/// <summary>Data-driven description of a single atmospheric weather regime.</summary>
public readonly record struct WeatherRegimeProfile(
    byte Id,
    float TemperatureOffsetC,
    float RainIntensity,
    float WindSpeedOffsetMps,
    float OvercastFactor,
    bool IsPrecipitation);

/// <summary>
/// Data-driven diurnal climate envelope and optional afternoon convective shower curve
/// consumed by <see cref="WeatherSimulation"/>.
/// </summary>
public readonly record struct ClimateProfile(
    float PreDawnMinTempC,
    float AfternoonMaxTempC,
    float ClearWindSpeedMps,
    float MinTempC = 2f,
    float MaxTempC = 42f,
    float DiurnalMinHour = 3.5f,
    bool DiurnalShowerEnabled = true,
    float DiurnalShowerStartHour = 15.75f,
    float DiurnalShowerPeakHour = 16.0f,
    float DiurnalShowerFadeStartHour = 16.65f,
    float DiurnalShowerEndHour = 16.95f,
    byte DiurnalShowerRegimeId = 2,
    float DiurnalShowerRainIntensity = 0.75f,
    float DiurnalShowerTempOffsetC = -6.0f,
    float DiurnalShowerWindOffsetMps = 3.3f,
    byte DryClearRegimeId = 0,
    byte OvercastRegimeId = 1,
    byte LightRainRegimeId = 4)
{
    /// <summary>
    /// The direction on the XZ plane that the wind blows toward on average. Keep it in step with
    /// <see cref="SolarLightingProfile.CloudDirection"/>, the steady direction that grass, foliage and water are animated along.
    /// </summary>
    public float PrevailingWindAngleRadians { get; init; } = 2.4980915f;

    /// <summary>How far the wind wanders to either side of the prevailing direction.</summary>
    public float WindSwingRadians { get; init; } = 0.43633232f;
}

/// <summary>
/// Read-only view of active world time, weather regime, wind, temperature, soil saturation, and localized rainfall.
/// Registered as a framework service by <see cref="WeatherModule"/>.
/// </summary>
public interface IWeatherState
{
    float TimeOfDayHours { get; }
    byte ActiveRegimeId { get; }
    byte BaseRegimeId { get; }
    float AmbientTemperatureC { get; }
    float RainIntensity { get; }
    Vector3 WindDirectionNormalized { get; }
    float WindSpeedMetersPerSecond { get; }
    float WindGustFactor { get; }
    float WindAngleRadians { get; }
    bool HasRegimeOverride { get; }
    ViewportRainCloud RainCloud { get; }
    float SoilSaturation01 => 0f;
    int ActiveRainCellCount => RainCloud.IsActive ? 1 : 0;

    byte RegimeAt(Vector3 position);
    float RainIntensityAt(Vector3 position);
    float AmbientTemperatureAt(Vector3 position);
    float OvercastFactorAt(Vector3 position);
    bool IsPrecipitationRegime(byte regimeId);
    float SampleCloudDensityAt(Vector3 position) => RainIntensityAt(position) > 0f ? 1f : 0f;
    float SampleAtmosphereAt(Vector3 position) =>
        RainCloud.IsActive ? RainRegion.SampleAtmosphere(RainCloud, position) : RainIntensity;
    int CopyRainCells(Span<RainCell> destination) => 0;
    /// <summary>The last lightning a rain cell struck, seen at once wherever it is; its thunder arrives later.</summary>
    LightningStrike LatestLightning => default;
}

/// <summary>Mutable weather control contract exposed by <see cref="WeatherModule"/>.</summary>
public interface IWeatherController : IWeatherState
{
    void SetTimeOfDayHours(float hours);
    void SetBaseRegime(byte regimeId);
    void SetRegimeOverride(byte? regimeId);
    void SetClimateProfile(in ClimateProfile profile);
    void SetRegimeProfiles(ReadOnlySpan<WeatherRegimeProfile> profiles);
    void SetDiurnalShowers(bool enabled);
    void ConfigureRainRegion(Vector2 anchor, Vector2 size, float cloudAltitudeMeters);
    void Step(float simulationDeltaSeconds, float dayLengthRealSeconds);
    void RestoreState(float timeOfDayHours, byte baseRegimeId, float windAngleRadians);
    void RestoreRainCells(ReadOnlySpan<RainCell> cells) { }
    void RestoreSoilSaturation(float saturation01) { }
    bool TrySpawnRainCell(Vector2 center, Vector2 radii, float peakIntensity,
        float nucleationSeconds = 45f, float matureSeconds = 180f, float dissipationSeconds = 40f, bool startMature = false) => false;
    bool TryPollDistantThunder(Vector3 listenerPosition, float deltaSeconds,
        out Vector3 thunderOrigin, out float distanceMeters, out float delaySeconds)
    {
        thunderOrigin = default;
        distanceMeters = 0f;
        delaySeconds = 0f;
        return false;
    }
}
