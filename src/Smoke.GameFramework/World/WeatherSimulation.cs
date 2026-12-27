using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.World;

/// <summary>
/// Allocation-free dynamic time-of-day, temperature, multi-cell rainfall, soil saturation, and wind-vector simulation
/// driven by caller-supplied <see cref="ClimateProfile"/> and <see cref="WeatherRegimeProfile"/> data.
/// </summary>
public struct WeatherSimulation
{
    private const int WindDriftSeed = 401;
    private const int WindGustSeed = 709;
    private const int MaxRegimes = 32;
    private const float MaxWindTurnRadiansPerSecond = 0.056f;

    private ClimateProfile _climate;
    private WeatherRegimeProfile[] _regimes;
    private float _windAngleRadians;
    private float _gustClockSeconds;
    private bool _diurnalShowers;
    private RainCellField _rainCells;
    private SoilSaturationTracker _soilSaturation;
    private float _rainCooling;
    private byte? _overrideRegimeId;
    private Vector3 _cloudReferencePosition;

    public float TimeOfDayHours { get; private set; }
    public byte ActiveRegimeId { get; private set; }
    public byte BaseRegimeId { get; private set; }
    public float AmbientTemperatureC { get; private set; }
    public float RainIntensity { get; private set; }
    public Vector3 WindDirectionNormalized { get; private set; }
    public float WindSpeedMetersPerSecond { get; private set; }
    public float WindGustFactor { get; private set; }
    public readonly float WindAngleRadians => _windAngleRadians;
    public ViewportRainCloud RainCloud { get; private set; }
    public readonly ClimateProfile Climate => _climate;
    public readonly bool HasRegimeOverride => _overrideRegimeId.HasValue;
    public readonly float SoilSaturation01 => _soilSaturation.Saturation01;
    public readonly int ActiveRainCellCount => _rainCells.ActiveCount;
    public readonly LightningStrike LatestLightning => _rainCells.LatestLightning;

    public static WeatherSimulation Create(
        in ClimateProfile climate,
        ReadOnlySpan<WeatherRegimeProfile> regimes,
        float initialTimeOfDayHours = 14.0f,
        byte initialRegimeId = 0,
        bool diurnalShowers = false)
    {
        var sim = new WeatherSimulation
        {
            _climate = climate,
            _regimes = BuildRegimeTable(regimes),
            _windAngleRadians = climate.PrevailingWindAngleRadians,
            _gustClockSeconds = float.IsFinite(initialTimeOfDayHours) ? MathF.Max(0f, initialTimeOfDayHours) * 25f : 0f,
            BaseRegimeId = initialRegimeId,
            _diurnalShowers = diurnalShowers
        };
        sim.SetTimeOfDayHours(initialTimeOfDayHours);
        return sim;
    }

    public void SetClimateProfile(in ClimateProfile climate)
    {
        _climate = climate;
        RecalculateAtmosphere();
    }

    public void SetRegimeProfiles(ReadOnlySpan<WeatherRegimeProfile> regimes)
    {
        _regimes = BuildRegimeTable(regimes);
        RecalculateAtmosphere();
    }

    public void SetBaseRegime(byte regimeId)
    {
        BaseRegimeId = regimeId;
        if (!IsPrecipitationRegime(regimeId) && !_diurnalShowers)
            _rainCells.Clear();
        RecalculateAtmosphere();
        if (!IsPrecipitationRegime(ActiveRegimeId) && RainIntensity <= 0.001f)
            _rainCells.Clear();
        UpdateRainCloud();
    }

    public void SetRegimeOverride(byte? regimeId)
    {
        _overrideRegimeId = regimeId;
        RecalculateAtmosphere();
        if (regimeId is { } id && !IsPrecipitationRegime(id))
            _rainCells.Clear();
        UpdateRainCloud();
    }

    public void SetDiurnalShowers(bool enabled)
    {
        if (enabled == _diurnalShowers)
            return;
        _diurnalShowers = enabled;
        RecalculateAtmosphere();
    }

    public void SetTimeOfDayHours(float hours)
    {
        if (!float.IsFinite(hours))
            return;
        TimeOfDayHours = CyclicTime.Wrap(hours, 24f);
        RecalculateAtmosphere();
    }

    public void ConfigureRainRegion(Vector2 anchor, Vector2 size, float cloudAltitudeMeters)
    {
        _cloudReferencePosition = new Vector3(anchor.X, 0f, anchor.Y);
        _rainCells.ConfigureBounds(anchor, size, cloudAltitudeMeters);
        UpdateRainCloud(syncImmediate: true);
    }

    public void RestoreState(float timeOfDayHours, byte baseRegimeId, float windAngleRadians)
    {
        _windAngleRadians = float.IsFinite(windAngleRadians) ? windAngleRadians : 0f;
        _gustClockSeconds = float.IsFinite(timeOfDayHours) ? MathF.Max(0f, timeOfDayHours) * 25f : 0f;
        BaseRegimeId = HasDefinedRegime(baseRegimeId) ? baseRegimeId : _climate.DryClearRegimeId;
        SetTimeOfDayHours(timeOfDayHours);
    }

    public readonly int CopyRainCells(Span<RainCell> destination) => _rainCells.CopyCells(destination);

    public void RestoreRainCells(ReadOnlySpan<RainCell> cells)
    {
        _rainCells.RestoreCells(cells);
        UpdateRainCloud(syncImmediate: false);
    }

    public void RestoreSoilSaturation(float saturation01) =>
        _soilSaturation.Restore(saturation01);

    public bool TrySpawnRainCell(
        Vector2 center,
        Vector2 radii,
        float peakIntensity,
        float nucleationSeconds = 45f,
        float matureSeconds = 180f,
        float dissipationSeconds = 40f,
        bool startMature = false)
    {
        var spawned = _rainCells.TrySpawnCell(center, radii, peakIntensity, nucleationSeconds, matureSeconds, dissipationSeconds, startMature);
        if (spawned)
            UpdateRainCloud(syncImmediate: false);
        return spawned;
    }

    public bool TryPollDistantThunder(
        Vector3 listenerPosition,
        float deltaSeconds,
        out Vector3 thunderOrigin,
        out float distanceMeters,
        out float delaySeconds)
    {
        _cloudReferencePosition = listenerPosition;
        return _rainCells.TryPollDistantThunder(listenerPosition, deltaSeconds, out thunderOrigin, out distanceMeters, out delaySeconds);
    }

    public void Step(float simulationDeltaSeconds, float dayLengthRealSeconds = 600f)
    {
        if (!float.IsFinite(simulationDeltaSeconds) || simulationDeltaSeconds <= 0f)
            return;
        if (!float.IsFinite(dayLengthRealSeconds) || dayLengthRealSeconds <= 0f)
            dayLengthRealSeconds = 600f;

        TimeOfDayHours = CyclicTime.Advance(TimeOfDayHours, simulationDeltaSeconds, dayLengthRealSeconds, 24f);

        _gustClockSeconds += simulationDeltaSeconds;
        var driftNoise = Noise2D.Sample(_gustClockSeconds * 0.045f, 1.37f, WindDriftSeed);
        // Turning at a limited rate also brings a restored angle or a new climate back to the prevailing wind without a jump.
        _windAngleRadians = AngleMath.TurnToward(
            _windAngleRadians,
            _climate.PrevailingWindAngleRadians + driftNoise * _climate.WindSwingRadians,
            simulationDeltaSeconds * MaxWindTurnRadiansPerSecond);
        if (_windAngleRadians < 0f)
            _windAngleRadians += MathF.Tau;

        RecalculateAtmosphere(syncImmediate: true);

        var windVelocityXZ = new Vector2(WindDirectionNormalized.X, WindDirectionNormalized.Z) * WindSpeedMetersPerSecond;
        var syncPrimary = RainIntensity > 0.001f;
        var allowSpawning = _rainCells.HasConfiguredBounds && !_overrideRegimeId.HasValue;
        _rainCells.Step(simulationDeltaSeconds, windVelocityXZ, RainIntensity, allowSpawning, syncPrimary);
        _soilSaturation.Step(simulationDeltaSeconds, RainIntensity, AmbientTemperatureC, WindSpeedMetersPerSecond);
        UpdateRainCloud(syncImmediate: false);
    }

    public readonly float RainIntensityAt(Vector3 position)
    {
        if (!_rainCells.HasConfiguredBounds && _rainCells.ActiveCount == 0)
            return RainIntensity;
        return _rainCells.SampleRainIntensity(position);
    }

    public readonly float SampleCloudDensityAt(Vector3 position) =>
        _rainCells.SampleCloudDensity(position);

    public readonly float SampleAtmosphereAt(Vector3 position)
    {
        if (!_rainCells.HasConfiguredBounds && _rainCells.ActiveCount == 0)
            return RainIntensity;
        return _rainCells.SampleAtmosphere(position);
    }

    public readonly float AmbientTemperatureAt(Vector3 position)
    {
        if (RainIntensity > 0f)
        {
            return Math.Clamp(
                AmbientTemperatureC - _rainCooling * (1f - Math.Clamp(RainIntensityAt(position) / RainIntensity, 0f, 1f)),
                _climate.MinTempC,
                _climate.MaxTempC);
        }

        var cloudCooling = _rainCells.SampleCloudDensity(position) * 2.2f;
        return Math.Clamp(AmbientTemperatureC - cloudCooling, _climate.MinTempC, _climate.MaxTempC);
    }

    public readonly byte RegimeAt(Vector3 position)
    {
        var localRain = RainIntensityAt(position);
        if (localRain < 0.025f)
        {
            return RainIntensity > 0f
                ? _climate.DryClearRegimeId
                : ActiveRegimeId;
        }
        return localRain < 0.26f ? _climate.LightRainRegimeId : ActiveRegimeId;
    }

    public readonly float OvercastFactorAt(Vector3 position)
    {
        var regimeOvercast = GetRegimeProfile(RegimeAt(position)).OvercastFactor;
        var cloudDensity = _rainCells.SampleCloudDensity(position);
        return MathF.Max(regimeOvercast, cloudDensity * 0.85f);
    }

    public readonly bool IsPrecipitationRegime(byte regimeId) =>
        GetRegimeProfile(regimeId).IsPrecipitation;

    public readonly float GetOvercastFactor(byte regimeId) =>
        GetRegimeProfile(regimeId).OvercastFactor;

    private readonly bool HasDefinedRegime(byte regimeId) =>
        _regimes is not null && regimeId < _regimes.Length && _regimes[regimeId].Id == regimeId;

    private readonly WeatherRegimeProfile GetRegimeProfile(byte regimeId)
    {
        if (_regimes is not null && regimeId < _regimes.Length)
            return _regimes[regimeId];
        return default;
    }

    private void RecalculateAtmosphere(bool syncImmediate = true)
    {
        var regimeId = BaseRegimeId;
        var allowShowers = _diurnalShowers;
        if (_overrideRegimeId is { } overrideId)
        {
            regimeId = overrideId;
            allowShowers = false;
        }

        var shower = allowShowers && _climate.DiurnalShowerEnabled && regimeId == _climate.DryClearRegimeId
            ? ScalarMath.SmoothStep(_climate.DiurnalShowerStartHour, _climate.DiurnalShowerPeakHour, TimeOfDayHours) *
              (1f - ScalarMath.SmoothStep(_climate.DiurnalShowerFadeStartHour, _climate.DiurnalShowerEndHour, TimeOfDayHours))
            : 0f;

        ActiveRegimeId = shower > 0.1f ? _climate.DiurnalShowerRegimeId : regimeId;

        var phase = ((TimeOfDayHours - _climate.DiurnalMinHour) / 24f) * (2f * MathF.PI);
        var diurnalFactor = (1f - MathF.Cos(phase)) * 0.5f;
        var baseTempC = _climate.PreDawnMinTempC + diurnalFactor * (_climate.AfternoonMaxTempC - _climate.PreDawnMinTempC);

        var regimeProfile = GetRegimeProfile(regimeId);
        var conditionOffsetC = regimeProfile.TemperatureOffsetC;
        AmbientTemperatureC = Math.Clamp(
            baseTempC + conditionOffsetC + _climate.DiurnalShowerTempOffsetC * shower,
            _climate.MinTempC,
            _climate.MaxTempC);

        _rainCooling = regimeProfile.IsPrecipitation
            ? conditionOffsetC
            : _climate.DiurnalShowerTempOffsetC * shower;

        RainIntensity = regimeProfile.IsPrecipitation || regimeProfile.RainIntensity > 0f
            ? regimeProfile.RainIntensity
            : (regimeId == _climate.DryClearRegimeId ? _climate.DiurnalShowerRainIntensity * shower : 0f);

        var baseWindSpeed = _climate.ClearWindSpeedMps + regimeProfile.WindSpeedOffsetMps + shower * _climate.DiurnalShowerWindOffsetMps;
        var gust01 = Noise2D.Fbm01(_gustClockSeconds * 0.14f, regimeId * 3.1f + 0.5f, WindGustSeed, octaves: 3);
        WindGustFactor = gust01;
        WindSpeedMetersPerSecond = MathF.Max(0.4f, baseWindSpeed * (0.85f + 0.45f * gust01));
        WindDirectionNormalized = Vector3.Normalize(new Vector3(MathF.Cos(_windAngleRadians), 0f, MathF.Sin(_windAngleRadians)));
        UpdateRainCloud(syncImmediate);
    }

    private void UpdateRainCloud(bool syncImmediate = false)
    {
        if (syncImmediate)
        {
            var drift = new Vector2(WindDirectionNormalized.X, WindDirectionNormalized.Z) * 150f;
            _rainCells.SyncImmediateRegime(drift, RainIntensity, IsPrecipitationRegime(ActiveRegimeId) || RainIntensity > 0.001f);
        }

        RainCloud = _rainCells.TryGetDominantCloud(_cloudReferencePosition, out var cloud)
            ? cloud
            : default;
    }

    private static WeatherRegimeProfile[] BuildRegimeTable(ReadOnlySpan<WeatherRegimeProfile> regimes)
    {
        var maxId = 0;
        for (var i = 0; i < regimes.Length; i++)
        {
            if (regimes[i].Id > maxId)
                maxId = regimes[i].Id;
        }

        var length = Math.Clamp(maxId + 1, 1, MaxRegimes);
        var table = new WeatherRegimeProfile[length];
        for (var i = 0; i < regimes.Length; i++)
        {
            var r = regimes[i];
            if (r.Id < table.Length)
                table[r.Id] = r;
        }
        return table;
    }
}
