using Smoke.Extensions;
using Smoke.Hosting;
using Smoke.Graphics.Abstractions;

namespace Smoke.World;

/// <summary>How the weather and the hour thicken the volumetric fog. The game supplies the medium and its tuning.</summary>
public sealed record VolumetricFogProfile
{
    /// <summary>The fog of a dry, clear afternoon. Its density is the least the fog gets.</summary>
    public VolumetricFogSettings Medium { get; init; } = new();

    /// <summary>Extinction per metre that full rain over the camera adds.</summary>
    public float RainDensity { get; init; } = 0.01f;

    /// <summary>Extinction per metre that a fully overcast regime adds.</summary>
    public float OvercastDensity { get; init; } = 0.0015f;

    /// <summary>Extinction per metre that the morning mist adds at its peak.</summary>
    public float MorningMistDensity { get; init; } = 0.006f;

    /// <summary>Extra extinction per metre added by calm dawn valley-floor thermal inversion.</summary>
    public float InversionDensity { get; init; } = 0.014f;

    /// <summary>World-space altitude (meters) below which thermal inversion peaks.</summary>
    public float InversionCeilingMeters { get; init; } = 28f;

    /// <summary>Height range (meters) over which thermal inversion fades out above <see cref="InversionCeilingMeters"/>.</summary>
    public float InversionTransitionMeters { get; init; } = 16f;

    /// <summary>Hour of the day (0..24) when thermal inversion mist begins.</summary>
    public float InversionStartHour { get; init; } = 4.5f;

    /// <summary>Hour of the day (0..24) when thermal inversion mist dissipates.</summary>
    public float InversionEndHour { get; init; } = 8.0f;

    /// <summary>Wind speed (m/s) above which thermal inversion is fully dispersed.</summary>
    public float InversionMaxWindMps { get; init; } = 4.0f;

    /// <summary>Hour of the day, 0 to 24, at which the morning mist peaks.</summary>
    public float MorningMistHour { get; init; } = 6.5f;

    /// <summary>Hours from the peak at which the mist has fallen to 37%.</summary>
    public float MorningMistHours { get; init; } = 1.5f;

    /// <summary>Time constant, in seconds, with which the density follows the weather.</summary>
    public float ResponseSeconds { get; init; } = 8f;

    /// <summary>Extinction per metre at <paramref name="hours"/> under <paramref name="rain"/> and <paramref name="overcast"/>, both 0 to 1.</summary>
    public float DensityAt(float hours, float rain, float overcast)
    {
        var fromPeak = MathF.Abs(hours - MorningMistHour) % 24f;
        fromPeak = MathF.Min(fromPeak, 24f - fromPeak) / MorningMistHours;
        return Medium.Density
            + RainDensity * Math.Clamp(rain, 0f, 1f)
            + OvercastDensity * Math.Clamp(overcast, 0f, 1f)
            + MorningMistDensity * MathF.Exp(-fromPeak * fromPeak);
    }

    /// <summary>Extinction per metre including calm dawn valley-floor thermal inversion.</summary>
    public float DensityAt(float hours, float rain, float overcast, float cameraAltitudeMeters, float windSpeedMps)
    {
        var baseDensity = DensityAt(hours, rain, overcast);
        if (InversionDensity <= 0f || !float.IsFinite(cameraAltitudeMeters) || !float.IsFinite(windSpeedMps))
            return baseDensity;

        var wrappedHours = CyclicTime.Wrap(hours, 24f);
        if (wrappedHours < InversionStartHour || wrappedHours > InversionEndHour)
            return baseDensity;

        var windFactor = Math.Clamp(1f - MathF.Max(0f, windSpeedMps) / InversionMaxWindMps, 0f, 1f);
        if (windFactor <= 0f)
            return baseDensity;

        var altitudeFactor = cameraAltitudeMeters <= InversionCeilingMeters
            ? 1f
            : Math.Clamp(1f - (cameraAltitudeMeters - InversionCeilingMeters) / InversionTransitionMeters, 0f, 1f);
        if (altitudeFactor <= 0f)
            return baseDensity;

        var midHour = 0.5f * (InversionStartHour + InversionEndHour);
        var halfSpan = 0.5f * MathF.Max(0.01f, InversionEndHour - InversionStartHour);
        var normDist = MathF.Abs(wrappedHours - midHour) / halfSpan;
        var timeFactor = Math.Clamp(1f - normDist * normDist, 0f, 1f);

        return baseDensity + InversionDensity * windFactor * altitudeFactor * timeFactor;
    }
}

/// <summary>
/// Draws the volumetric fog when <see cref="Visible"/>, thicker under rain, under an overcast regime and in the morning mist.
/// Renderers without <see cref="IVolumetricFogRenderer"/> are left alone.
/// </summary>
public sealed partial class VolumetricFogSubsystem : GameSubsystem, IRenderSubsystem
{
    private readonly VolumetricFogProfile _profile;
    private IWeatherState _weather = null!;
    private float _density = float.NaN;

    public VolumetricFogSubsystem(VolumetricFogProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Medium.Validate();
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.RainDensity);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.OvercastDensity);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.MorningMistDensity);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.InversionDensity);
        ArgumentOutOfRangeException.ThrowIfNotFinite(profile.InversionCeilingMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(profile.InversionTransitionMeters);
        ArgumentOutOfRangeException.ThrowIfNotInRange(profile.InversionStartHour, 0f, 24f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(profile.InversionEndHour, 0f, 24f);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(profile.InversionMaxWindMps);
        ArgumentOutOfRangeException.ThrowIfNotInRange(profile.MorningMistHour, 0f, 24f);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(profile.MorningMistHours);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(profile.ResponseSeconds);
        _profile = profile;
    }

    /// <summary>Runs with the other atmosphere subsystems, after the weather has advanced.</summary>
    public override int ExecutionOrder => 47;

    public bool Visible { get; set; }

    protected override void OnInitialize() => _weather = Services.GetRequired<IWeatherState>();

    public void OnRender(in RenderStepContext context)
    {
        if (context.Renderer is not IVolumetricFogRenderer fog)
            return;
        if (!Visible)
        {
            fog.VolumetricFog = null;
            _density = float.NaN;
            return;
        }
        var target = _profile.DensityAt(
            _weather.TimeOfDayHours,
            _weather.RainIntensityAt(context.CameraEye),
            _weather.OvercastFactorAt(context.CameraEye),
            context.CameraEye.Y,
            _weather.WindSpeedMetersPerSecond);
        var deltaSeconds = MathF.Max(context.RenderDeltaSeconds, 0f);
        _density = float.IsNaN(_density)
            ? target
            : float.Lerp(_density, target, 1f - MathF.Exp(-deltaSeconds / _profile.ResponseSeconds));
        fog.VolumetricFog = _profile.Medium with { Density = _density };
    }
}
