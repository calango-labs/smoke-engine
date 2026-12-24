using Smoke.Hosting;
using Smoke.Persistence;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.World;

/// <summary>
/// Configuration options for <see cref="WeatherModule"/>. Supply game-specific climate curves,
/// regime tables, day length, rain region bounds, and an optional <see cref="SolarLightingProfile"/>.
/// </summary>
public sealed class WeatherOptions
{
    public float InitialTimeOfDayHours { get; set; } = 14.0f;
    public byte InitialRegimeId { get; set; }
    public float DayLengthRealSeconds { get; set; } = 300f;
    public bool DiurnalShowersEnabled { get; set; } = true;
    public bool TimeLocked { get; set; }
    public float LockedHour { get; set; } = 17.0f;

    public ClimateProfile Climate { get; set; } = new(
        PreDawnMinTempC: 15.0f,
        AfternoonMaxTempC: 33.0f,
        ClearWindSpeedMps: 2.5f);

    public WeatherRegimeProfile[] Regimes { get; set; } =
    [
        new(0, TemperatureOffsetC: 0f, RainIntensity: 0f, WindSpeedOffsetMps: 0f, OvercastFactor: 0f, IsPrecipitation: false),
        new(1, TemperatureOffsetC: -2.5f, RainIntensity: 0f, WindSpeedOffsetMps: 1.3f, OvercastFactor: 0.8f, IsPrecipitation: false),
        new(2, TemperatureOffsetC: -6.0f, RainIntensity: 0.75f, WindSpeedOffsetMps: 3.3f, OvercastFactor: 0.9f, IsPrecipitation: true),
        new(3, TemperatureOffsetC: -14.0f, RainIntensity: 0.45f, WindSpeedOffsetMps: 5.3f, OvercastFactor: 0.85f, IsPrecipitation: true),
        new(4, TemperatureOffsetC: -3.55f, RainIntensity: 0.18f, WindSpeedOffsetMps: 1.8f, OvercastFactor: 0.72f, IsPrecipitation: true)
    ];

    public Vector2? RainRegionAnchor { get; set; }
    public Vector2 RainRegionSize { get; set; } = new(760f, 570f);
    public float RainCloudAltitudeMeters { get; set; } = 360f;
    public SolarLightingProfile? Lighting { get; set; }

    internal WeatherOptions Snapshot()
    {
        var copy = (WeatherOptions)MemberwiseClone();
        copy.Regimes = (WeatherRegimeProfile[])Regimes.Clone();
        return copy;
    }
}

/// <summary>
/// Mutable weather service wrapping <see cref="WeatherSimulation"/> and exposed via
/// <see cref="IWeatherState"/> and <see cref="IWeatherController"/>.
/// </summary>
public sealed class WeatherService : IWeatherController
{
    private WeatherSimulation _simulation;
    private WeatherRegimeProfile[] _regimes;

    public WeatherService(WeatherOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _regimes = options.Regimes;
        _simulation = WeatherSimulation.Create(
            options.Climate,
            _regimes,
            options.InitialTimeOfDayHours,
            options.InitialRegimeId,
            options.DiurnalShowersEnabled && !options.TimeLocked);

        if (options.RainRegionAnchor is { } anchor)
            _simulation.ConfigureRainRegion(anchor, options.RainRegionSize, options.RainCloudAltitudeMeters);
    }

    public ReadOnlySpan<WeatherRegimeProfile> Regimes => _regimes;
    public ref readonly WeatherSimulation Simulation => ref _simulation;

    public float TimeOfDayHours => _simulation.TimeOfDayHours;
    public byte ActiveRegimeId => _simulation.ActiveRegimeId;
    public byte BaseRegimeId => _simulation.BaseRegimeId;
    public float AmbientTemperatureC => _simulation.AmbientTemperatureC;
    public float RainIntensity => _simulation.RainIntensity;
    public Vector3 WindDirectionNormalized => _simulation.WindDirectionNormalized;
    public float WindSpeedMetersPerSecond => _simulation.WindSpeedMetersPerSecond;
    public float WindGustFactor => _simulation.WindGustFactor;
    public float WindAngleRadians => _simulation.WindAngleRadians;
    public bool HasRegimeOverride => _simulation.HasRegimeOverride;
    public ViewportRainCloud RainCloud => _simulation.RainCloud;
    public float SoilSaturation01 => _simulation.SoilSaturation01;
    public int ActiveRainCellCount => _simulation.ActiveRainCellCount;
    public LightningStrike LatestLightning => _simulation.LatestLightning;

    public byte RegimeAt(Vector3 position) => _simulation.RegimeAt(position);
    public float RainIntensityAt(Vector3 position) => _simulation.RainIntensityAt(position);
    public float AmbientTemperatureAt(Vector3 position) => _simulation.AmbientTemperatureAt(position);
    public float OvercastFactorAt(Vector3 position) => _simulation.OvercastFactorAt(position);
    public bool IsPrecipitationRegime(byte regimeId) => _simulation.IsPrecipitationRegime(regimeId);
    public float SampleCloudDensityAt(Vector3 position) => _simulation.SampleCloudDensityAt(position);
    public float SampleAtmosphereAt(Vector3 position) => _simulation.SampleAtmosphereAt(position);
    public int CopyRainCells(Span<RainCell> destination) => _simulation.CopyRainCells(destination);

    public void SetTimeOfDayHours(float hours) => _simulation.SetTimeOfDayHours(hours);
    public void SetBaseRegime(byte regimeId) => _simulation.SetBaseRegime(regimeId);
    public void SetRegimeOverride(byte? regimeId) => _simulation.SetRegimeOverride(regimeId);
    public void SetClimateProfile(in ClimateProfile profile) => _simulation.SetClimateProfile(in profile);

    public void SetRegimeProfiles(ReadOnlySpan<WeatherRegimeProfile> profiles)
    {
        _regimes = profiles.ToArray();
        _simulation.SetRegimeProfiles(_regimes);
    }

    public void SetDiurnalShowers(bool enabled) => _simulation.SetDiurnalShowers(enabled);

    public void ConfigureRainRegion(Vector2 anchor, Vector2 size, float cloudAltitudeMeters) =>
        _simulation.ConfigureRainRegion(anchor, size, cloudAltitudeMeters);

    public void Step(float simulationDeltaSeconds, float dayLengthRealSeconds) =>
        _simulation.Step(simulationDeltaSeconds, dayLengthRealSeconds);

    public void RestoreState(float timeOfDayHours, byte baseRegimeId, float windAngleRadians) =>
        _simulation.RestoreState(timeOfDayHours, baseRegimeId, windAngleRadians);

    public void RestoreRainCells(ReadOnlySpan<RainCell> cells) => _simulation.RestoreRainCells(cells);
    public void RestoreSoilSaturation(float saturation01) => _simulation.RestoreSoilSaturation(saturation01);
    public bool TrySpawnRainCell(Vector2 center, Vector2 radii, float peakIntensity,
        float nucleationSeconds = 45f, float matureSeconds = 180f, float dissipationSeconds = 40f, bool startMature = false) =>
        _simulation.TrySpawnRainCell(center, radii, peakIntensity, nucleationSeconds, matureSeconds, dissipationSeconds, startMature);
    public bool TryPollDistantThunder(Vector3 listenerPosition, float deltaSeconds,
        out Vector3 thunderOrigin, out float distanceMeters, out float delaySeconds) =>
        _simulation.TryPollDistantThunder(listenerPosition, deltaSeconds, out thunderOrigin, out distanceMeters, out delaySeconds);
}

/// <summary>
/// Steps the selected <see cref="IWeatherController"/> on fixed simulation updates and persists its state
/// through <see cref="ISaveParticipant"/>.
/// </summary>
public sealed partial class WeatherSubsystem(WeatherOptions options)
    : GameSubsystem, ISaveParticipant
{
    private IWeatherController service = null!;

    protected override void OnRegisterServices(GameServiceRegistry services)
    {
        if (services.Contains<IWeatherController>() || services.Contains<IWeatherState>())
            return;

        var simulation = new WeatherService(options);
        services.TryAdd<IWeatherController>(simulation);
        services.TryAdd<IWeatherState>(simulation);
    }

    protected override void OnInitialize()
    {
        service = Services.GetRequired<IWeatherController>();
        if (!ReferenceEquals(service, Services.GetRequired<IWeatherState>()))
            throw new InvalidOperationException("WeatherSubsystem requires one weather provider. Use UseWeatherController.");
    }

    public override int ExecutionOrder => 40;
    public string SectionId => "framework.weather";
    public uint SchemaVersion => 2;

    public bool TimeLocked { get; set; } = options.TimeLocked;
    public float LockedHour { get; set; } = options.LockedHour;

    public void SetTimeLock(bool locked, float? lockedHour = null)
    {
        TimeLocked = locked;
        if (lockedHour is { } hour)
        {
            LockedHour = hour;
            if (locked)
                service.SetTimeOfDayHours(hour);
        }
    }

    protected override void OnFixedUpdate(in FixedStepContext step)
    {
        service.SetDiurnalShowers(options.DiurnalShowersEnabled && !TimeLocked);
        service.Step(step.StepSecondsF, options.DayLengthRealSeconds);
        if (TimeLocked)
            service.SetTimeOfDayHours(LockedHour);
    }

    public void WriteState(BinaryWriter writer)
    {
        writer.Write(service.TimeOfDayHours);
        writer.Write(service.BaseRegimeId);
        writer.Write(service.WindAngleRadians);
        writer.Write(TimeLocked);
        writer.Write(LockedHour);
        writer.Write(service.SoilSaturation01);
        Span<RainCell> cells = stackalloc RainCell[RainCellField.MaxRainCells];
        var cellCount = service.CopyRainCells(cells);
        writer.Write(cellCount);
        for (var i = 0; i < cellCount; i++)
        {
            ref readonly var c = ref cells[i];
            writer.Write(c.Center.X);
            writer.Write(c.Center.Y);
            writer.Write(c.Radii.X);
            writer.Write(c.Radii.Y);
            writer.Write(c.CloudBaseAltitude);
            writer.Write((byte)c.Phase);
            writer.Write(c.PhaseElapsedSeconds);
            writer.Write(c.PhaseDurationSeconds);
            writer.Write(c.CloudDensity);
            writer.Write(c.PeakIntensity);
            writer.Write(c.CurrentIntensity);
            writer.Write(c.ThunderCooldownSeconds);
        }
    }

    public void ReadState(BinaryReader reader, uint schemaVersion)
    {
        var hours = reader.ReadSingle();
        var baseRegimeId = reader.ReadByte();
        var windAngle = reader.ReadSingle();
        if (schemaVersion >= 1)
        {
            TimeLocked = reader.ReadBoolean();
            LockedHour = reader.ReadSingle();
        }
        service.RestoreState(hours, baseRegimeId, windAngle);
        if (schemaVersion >= 2)
        {
            service.RestoreSoilSaturation(reader.ReadSingle());
            var count = Math.Clamp(reader.ReadInt32(), 0, RainCellField.MaxRainCells);
            Span<RainCell> cells = stackalloc RainCell[RainCellField.MaxRainCells];
            for (var i = 0; i < count; i++)
            {
                cells[i] = new RainCell
                {
                    Center = new Vector2(reader.ReadSingle(), reader.ReadSingle()),
                    Radii = new Vector2(reader.ReadSingle(), reader.ReadSingle()),
                    CloudBaseAltitude = reader.ReadSingle(),
                    Phase = (RainCellPhase)reader.ReadByte(),
                    PhaseElapsedSeconds = reader.ReadSingle(),
                    PhaseDurationSeconds = reader.ReadSingle(),
                    CloudDensity = reader.ReadSingle(),
                    PeakIntensity = reader.ReadSingle(),
                    CurrentIntensity = reader.ReadSingle(),
                    ThunderCooldownSeconds = reader.ReadSingle()
                };
            }
            service.RestoreRainCells(cells[..count]);
        }
        else
        {
            service.RestoreSoilSaturation(0f);
            service.RestoreRainCells([]);
        }
    }
}

/// <summary>
/// Applies <see cref="AtmosphereLightingController"/> to the active <see cref="IViewportRenderer"/>
/// during <see cref="GameHost.RenderFrame"/> using the registered <see cref="IWeatherState"/>.
/// </summary>
public sealed partial class AtmosphereLightingSubsystem(
    WeatherRegimeProfile[] regimes,
    SolarLightingProfile lightingProfile) : GameSubsystem, IRenderSubsystem
{
    private IWeatherState weather = null!;
    protected override void OnInitialize() => weather = Services.GetRequired<IWeatherState>();

    private AtmosphereLightingController? _controller;
    private IViewportRenderer? _initializedRenderer;

    public override int ExecutionOrder => 45;

    public void OnRender(in RenderStepContext context)
    {
        if (_controller is null || !ReferenceEquals(_initializedRenderer, context.Renderer))
        {
            _controller = AtmosphereLightingController.Create(context.Renderer, lightingProfile, regimes);
            _initializedRenderer = context.Renderer;
        }

        _controller.Apply(context.Renderer, weather, context.CameraEye, context.RenderDeltaSeconds, context.CameraSubmersionMeters);
    }
}

/// <summary>
/// Composable data-driven weather plugin registering <see cref="IWeatherState"/>,
/// <see cref="IWeatherController"/>, <see cref="WeatherSubsystem"/>, and optional
/// <see cref="AtmosphereLightingSubsystem"/>.
/// </summary>
public sealed class WeatherModule(WeatherOptions options) : IGameModule
{
    public void Configure(GameHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var configuration = options.Snapshot();
        builder.TryAddSubsystem(new WeatherSubsystem(configuration));
        if (configuration.Lighting is { } lighting)
            builder.TryAddSubsystem(new AtmosphereLightingSubsystem(configuration.Regimes, lighting));
    }
}

/// <summary>Builder extensions for adding <see cref="WeatherModule"/> to a <see cref="GameHostBuilder"/>.</summary>
public static class WeatherHostBuilderExtensions
{
    /// <summary>Selects one borrowed provider for simulation, presentation and persistence.</summary>
    public static GameHostBuilder UseWeatherController(this GameHostBuilder builder, IWeatherController controller) =>
        builder.UseService<IWeatherState>(controller).UseService(controller);

    public static GameHostBuilder AddWeather(this GameHostBuilder builder, Action<WeatherOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new WeatherOptions();
        configure?.Invoke(options);
        return builder.AddModule(new WeatherModule(options));
    }
}
