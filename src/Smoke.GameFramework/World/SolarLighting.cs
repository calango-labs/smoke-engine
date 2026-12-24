using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.World;

/// <summary>
/// Data-driven solar path, preset palette, cloud wind drift, and look adjustments for
/// <see cref="SolarLighting"/> and <see cref="AtmosphereLightingController"/>.
/// </summary>
public sealed class SolarLightingProfile
{
    public static SolarLightingProfile Default { get; } = new();

    public float LatitudeDegrees { get; init; } = -4f;
    public float DeclinationDegrees { get; init; } = 12f;
    public EnvironmentLightingPreset Daylight { get; init; } = EnvironmentLightingPreset.DaylightScavenge;
    public EnvironmentLightingPreset GoldenHour { get; init; } = EnvironmentLightingPreset.GoldenHour;
    public EnvironmentLightingPreset Night { get; init; } = EnvironmentLightingPreset.NightGloom;
    public EnvironmentLightingPreset Overcast { get; init; } = EnvironmentLightingPreset.OvercastDread;
    public ColorGrade NightGrade { get; init; } = new(
        0.42f, 1.05f, 0f, new Vector3(0.70f, 0.92f, 1.38f), new Vector3(0.84f, 0.97f, 1.18f));
    public Vector2 CloudDirection { get; init; } = Vector2.Normalize(new Vector2(-0.8f, 0.6f));
    public float CloudBaseSpeed { get; init; } = 40f;
    public byte ClearRegimeId { get; init; }
    public byte OvercastRegimeId { get; init; } = 1;
    public byte DefaultStormRegimeId { get; init; } = 2;
    public Func<ViewportAtmosphere, ViewportAtmosphere>? AtmosphereAdjuster { get; init; }
    public Func<DirectionalLight, DirectionalLight>? LightAdjuster { get; init; }
}

/// <summary>
/// Reusable solar trajectory, mood weighting, and atmosphere preset blending utilities.
/// </summary>
public static class SolarLighting
{
    private const float DegreesToRadians = MathF.PI / 180f;

    public static Vector3 SunDirection(float hours, float latitudeDegrees, float declinationDegrees) =>
        SolarPosition.Direction(hours, latitudeDegrees, declinationDegrees);

    public static float SunElevationDegrees(float hours, float latitudeDegrees, float declinationDegrees) =>
        MathF.Asin(Math.Clamp(SunDirection(hours, latitudeDegrees, declinationDegrees).Y, -1f, 1f)) / DegreesToRadians;

    public static float AfternoonHourAtElevation(
        float latitudeDegrees,
        float declinationDegrees,
        float elevationDegrees = 8f)
    {
        var best = 17f;
        var bestError = float.MaxValue;
        for (var hours = 12f; hours <= 19f; hours += 0.01f)
        {
            var error = MathF.Abs(SunElevationDegrees(hours, latitudeDegrees, declinationDegrees) - elevationDegrees);
            if (error < bestError)
            {
                bestError = error;
                best = hours;
            }
        }
        return best;
    }

    public static float NightWeight(float elevationDegrees) =>
        1f - ScalarMath.SmoothStep(-11f, -4f, elevationDegrees);

    public static (float Day, float Golden, float Night) MoodWeights(float elevationDegrees)
    {
        if (elevationDegrees >= 45f)
            return (1f, 0f, 0f);
        if (elevationDegrees >= 12f)
        {
            var day = ScalarMath.SmoothStep(12f, 45f, elevationDegrees);
            return (day, 1f - day, 0f);
        }
        if (elevationDegrees >= 0f)
            return (0f, 1f, 0f);
        var night = ScalarMath.SmoothStep(0f, -8f, elevationDegrees);
        return (0f, 1f - night, night);
    }

    public static DirectionalLight ComputeLight(
        float hours,
        float overcastFactor,
        SolarLightingProfile? profile = null)
    {
        profile ??= SolarLightingProfile.Default;
        var sun = SunDirection(hours, profile.LatitudeDegrees, profile.DeclinationDegrees);
        var elevation = MathF.Asin(Math.Clamp(sun.Y, -1f, 1f)) / DegreesToRadians;
        var (day, golden, _) = MoodWeights(elevation);

        var dayLight = profile.Daylight.Light;
        var goldenLight = profile.GoldenHour.Light;
        var moonLight = profile.Night.Light;
        var goldenShare = day + golden > 1e-5f ? golden / (day + golden) : 1f;
        var sunColor = LinearColor.LerpOklab(new LinearColor(dayLight.Color), new LinearColor(goldenLight.Color), goldenShare).ToVector3();
        var sunIntensity = float.Lerp(dayLight.Intensity, goldenLight.Intensity, goldenShare);

        var sunFade = ScalarMath.SmoothStep(-2f, 5f, elevation);
        var moonFade = 1f - ScalarMath.SmoothStep(-12f, -4f, elevation);
        var intensity = sunFade * sunIntensity + moonFade * moonLight.Intensity;
        var color = sunColor;
        if (moonFade > 0f)
        {
            color = sunFade > 0f
                ? LinearColor.LerpOklab(new LinearColor(sunColor), new LinearColor(moonLight.Color), moonFade / (sunFade + moonFade)).ToVector3()
                : moonLight.Color;
        }
        var direction = elevation > -3f
            ? Vector3.Normalize(new Vector3(sun.X, MathF.Max(sun.Y, 0.02f), sun.Z))
            : moonLight.DirectionToLight;

        var overcast = Math.Clamp(overcastFactor, 0f, 1f) * sunFade;
        if (overcast > 0f)
        {
            var overcastLight = profile.Overcast.Light;
            color = LinearColor.LerpOklab(new LinearColor(color), new LinearColor(overcastLight.Color), overcast).ToVector3();
            intensity = float.Lerp(intensity, overcastLight.Intensity, overcast);
        }

        return new DirectionalLight(direction, color, intensity);
    }

    /// <summary>
    /// The light of <see cref="ComputeLight"/> for volumetric clouds, which have no other: intensity 1 is full daylight, the moon is
    /// the least there is at dusk, and the sun stays above the angle at which the cloud shader cuts it off along a visible line.
    /// </summary>
    public static DirectionalLight ComputeCloudLight(float hours, float overcastFactor, SolarLightingProfile? profile = null)
    {
        profile ??= SolarLightingProfile.Default;
        var light = CloudLight(ComputeLight(hours, overcastFactor, profile), profile.Night.Light);
        return new DirectionalLight(light.DirectionToLight, light.Color, light.Intensity / profile.Daylight.Light.Intensity);
    }

    /// <summary>
    /// <paramref name="light"/> for volumetric clouds: never weaker than <paramref name="least"/>, whose colour it takes on as it
    /// fades, and high enough that the cloud shader does not cut it off along a visible line.
    /// </summary>
    public static DirectionalLight CloudLight(in DirectionalLight light, in DirectionalLight least)
    {
        var direction = light.DirectionToLight;
        direction.Y = MathF.Max(direction.Y, 0.075f);
        var fade = least.Intensity > 0f ? Math.Clamp(1f - light.Intensity / least.Intensity, 0f, 1f) : 0f;
        return new DirectionalLight(
            Vector3.Normalize(direction),
            Vector3.Lerp(light.Color, least.Color, fade),
            MathF.Max(light.Intensity, least.Intensity));
    }

    public static EnvironmentLightingPreset ComputeBlendedPreset(
        float elevationDegrees,
        float overcastFactor,
        SolarLightingProfile? profile = null)
    {
        profile ??= SolarLightingProfile.Default;
        var (day, golden, night) = MoodWeights(elevationDegrees);
        var goldenShare = day + golden > 1e-5f ? golden / (day + golden) : 1f;
        var preset = EnvironmentLightingPreset.Lerp(profile.Daylight, profile.GoldenHour, goldenShare);
        if (night > 0f)
            preset = EnvironmentLightingPreset.Lerp(preset, profile.Night, night);
        var overcast = Math.Clamp(overcastFactor, 0f, 1f) * (1f - night);
        if (overcast > 0f)
            preset = EnvironmentLightingPreset.Lerp(preset, profile.Overcast, overcast);
        return preset;
    }

    public static ViewportAtmosphere ApplyNightPalette(ViewportAtmosphere atmosphere, float elevationDegrees, float overcast)
    {
        var weight = NightWeight(elevationDegrees);
        if (weight <= 0f)
            return atmosphere;

        var grey = new Vector3(0.30f, 0.59f, 0.11f);
        var haze = new Vector3(0.007f, 0.012f, 0.024f);
        var navy = new Vector3(0.010f, 0.020f, 0.055f);
        haze = Vector3.Lerp(haze, new Vector3(Vector3.Dot(haze, grey)), overcast * 0.55f);
        navy = Vector3.Lerp(navy, new Vector3(Vector3.Dot(navy, grey)), overcast * 0.45f);
        var horizon = Vector3.Lerp(atmosphere.HorizonColor, haze, weight);
        var zenith = Vector3.Lerp(atmosphere.ZenithColor, navy, weight);
        var skyAmbient = Vector3.Lerp(atmosphere.SkyAmbientColor, new Vector3(0.0525f, 0.0805f, 0.1645f), weight * 0.8f);
        var groundAmbient = Vector3.Lerp(atmosphere.GroundAmbientColor, new Vector3(0.034f, 0.052f, 0.105f), weight);
        return atmosphere.WithSkyPalette(horizon, zenith, skyAmbient, 1f + 1.2f * weight).WithGroundAmbient(groundAmbient);
    }
}

/// <summary>
/// Precomputed atmosphere lookup indexed by elevation bucket and regime ID so per-frame updates
/// allocate nothing.
/// </summary>
public sealed class AtmosphereTable
{
    public const float MinElevationDegrees = -12f;
    public const float MaxElevationDegrees = 80f;
    public const float StepDegrees = 0.5f;

    private readonly ViewportAtmosphere[][] _byRegimeId;

    public AtmosphereTable(
        float fogStart,
        float fogEnd,
        ReadOnlySpan<float> overcastByRegimeId,
        SolarLightingProfile? profile = null,
        Func<ViewportAtmosphere, ViewportAtmosphere>? adjust = null)
    {
        profile ??= SolarLightingProfile.Default;
        var effectiveAdjust = adjust ?? profile.AtmosphereAdjuster;
        var entries = (int)MathF.Round((MaxElevationDegrees - MinElevationDegrees) / StepDegrees) + 1;
        var regimeCount = Math.Max(overcastByRegimeId.Length, 1);
        _byRegimeId = new ViewportAtmosphere[regimeCount][];

        for (var r = 0; r < regimeCount; r++)
        {
            var overcast = r < overcastByRegimeId.Length ? overcastByRegimeId[r] : 0f;
            var row = new ViewportAtmosphere[entries];
            for (var i = 0; i < entries; i++)
            {
                var elevation = MinElevationDegrees + i * StepDegrees;
                var atmosphere = SolarLighting.ComputeBlendedPreset(elevation, overcast, profile)
                    .Atmosphere.WithFogRange(fogStart, fogEnd);
                atmosphere = SolarLighting.ApplyNightPalette(atmosphere, elevation, overcast);
                row[i] = effectiveAdjust is null ? atmosphere : effectiveAdjust(atmosphere);
            }
            _byRegimeId[r] = row;
        }
    }

    public ViewportAtmosphere Get(float elevationDegrees, int regimeId)
    {
        var row = _byRegimeId[(uint)regimeId < (uint)_byRegimeId.Length ? regimeId : 0];
        var index = (int)MathF.Round((Math.Clamp(elevationDegrees, MinElevationDegrees, MaxElevationDegrees) - MinElevationDegrees) / StepDegrees);
        return row[Math.Min(index, row.Length - 1)];
    }
}

/// <summary>
/// Applies <see cref="SolarLighting"/> and <see cref="AtmosphereTable"/> to an <see cref="IViewportRenderer"/>
/// from an <see cref="IWeatherState"/> without allocating on the hot path.
/// </summary>
public sealed class AtmosphereLightingController
{
    private readonly SolarLightingProfile _profile;
    private readonly AtmosphereTable _table;
    private readonly float[] _overcastByRegime;
    private readonly ColorGrade _dayGrade;
    private ViewportAtmosphere? _applied;
    private Vector2 _cloudDrift;
    private float _rainAtmosphere;
    private byte _rainRegimeId;

    private AtmosphereLightingController(
        SolarLightingProfile profile,
        AtmosphereTable table,
        float[] overcastByRegime,
        ColorGrade dayGrade)
    {
        _profile = profile;
        _table = table;
        _overcastByRegime = overcastByRegime;
        _dayGrade = dayGrade;
        _rainRegimeId = profile.DefaultStormRegimeId;
    }

    public static AtmosphereLightingController Create(
        IViewportRenderer renderer,
        SolarLightingProfile profile,
        ReadOnlySpan<WeatherRegimeProfile> regimes)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(profile);

        var maxId = 0;
        for (var i = 0; i < regimes.Length; i++)
        {
            if (regimes[i].Id > maxId)
                maxId = regimes[i].Id;
        }

        var overcastByRegime = new float[Math.Max(maxId + 1, 1)];
        for (var i = 0; i < regimes.Length; i++)
            overcastByRegime[regimes[i].Id] = regimes[i].OvercastFactor;

        var atmosphere = renderer.Atmosphere ?? profile.GoldenHour.Atmosphere;
        var table = new AtmosphereTable(atmosphere.FogStart, atmosphere.FogEnd, overcastByRegime, profile, profile.AtmosphereAdjuster);
        return new AtmosphereLightingController(profile, table, overcastByRegime, renderer.ColorGrade);
    }

    public void Apply(
        IViewportRenderer renderer,
        IWeatherState weather,
        Vector3 eye,
        float deltaSeconds,
        float submersion = 0f)
    {
        var cloudDir = _profile.CloudDirection;
        _cloudDrift += cloudDir * ((_profile.CloudBaseSpeed + weather.WindSpeedMetersPerSecond) * MathF.Max(deltaSeconds, 0f));
        renderer.CloudShadowDrift = _cloudDrift;
        renderer.WindDirection = cloudDir;
        renderer.WindStrength = Math.Clamp(0.20f + weather.WindSpeedMetersPerSecond / 10f, 0.20f, 1f);

        var cloud = weather.RainCloud;
        var hours = weather.TimeOfDayHours;
        if (weather.IsPrecipitationRegime(weather.ActiveRegimeId))
            _rainRegimeId = weather.ActiveRegimeId;

        var targetAtmosphere = weather.SampleAtmosphereAt(eye);
        _rainAtmosphere = float.Lerp(_rainAtmosphere, targetAtmosphere,
            1f - MathF.Exp(-1.4f * Math.Clamp(deltaSeconds, 0f, 0.10f)));
        var wetness = Math.Clamp(_rainAtmosphere / 0.75f, 0f, 1f);
        wetness += 0.5f * wetness * (1f - wetness);
        renderer.CloudShadowStrength = float.Lerp(0.45f, 0.12f, wetness);

        var dryRegime = weather.ActiveRegimeId == _profile.OvercastRegimeId
            ? _profile.OvercastRegimeId
            : _profile.ClearRegimeId;
        var dryOvercast = (uint)dryRegime < (uint)_overcastByRegime.Length ? _overcastByRegime[dryRegime] : 0f;
        var elevation = SolarLighting.SunElevationDegrees(hours, _profile.LatitudeDegrees, _profile.DeclinationDegrees);

        var light = AdjustLight(SolarLighting.ComputeLight(hours, dryOvercast, _profile));
        var atmosphere = _table.Get(elevation, dryRegime);

        if (cloud.IsActive || _rainAtmosphere > 0.0005f)
        {
            var stormOvercast = (uint)_rainRegimeId < (uint)_overcastByRegime.Length ? _overcastByRegime[_rainRegimeId] : 0.9f;
            var storm = _table.Get(elevation, _rainRegimeId);
            var stormAtmosphere = RainAtmosphere(in storm);
            var stormLight = AdjustLight(SolarLighting.ComputeLight(hours, stormOvercast, _profile));
            var darkness = float.Lerp(0.30f, 0.92f, SolarLighting.MoodWeights(elevation).Night);
            stormLight = new DirectionalLight(stormLight.DirectionToLight, stormLight.Color, stormLight.Intensity * darkness);

            var wetLook = new EnvironmentLightingPreset("Rain", stormLight, stormAtmosphere);
            var clearLook = new EnvironmentLightingPreset("Dry", light, atmosphere);
            var hazeColor = Vector3.Lerp(atmosphere.HorizonColor, stormAtmosphere.HorizonColor,
                0.45f + 0.5f * cloud.Intensity);
            cloud = cloud with { HazeLuminance = Vector3.Dot(hazeColor, new Vector3(0.2126f, 0.7152f, 0.0722f)) };
            var blended = EnvironmentLightingPreset.Lerp(clearLook, wetLook, wetness);
            light = blended.Light;
            atmosphere = blended.Atmosphere;
        }

        renderer.RainCloud = submersion > 0f ? default : cloud;
        if (submersion <= 0f && weather.ActiveRainCellCount > 0)
        {
            Span<RainCell> activeCells = stackalloc RainCell[RainCellField.MaxRainCells];
            Span<Vector4> packedCells = stackalloc Vector4[ViewportRainCloud.MaxCells];
            var rawCount = weather.CopyRainCells(activeCells);
            var packedCount = 0;
            var cloudAltitude = cloud.IsActive ? cloud.BaseAltitude : 360f;
            for (var i = 0; i < rawCount && packedCount < packedCells.Length; i++)
            {
                ref readonly var cell = ref activeCells[i];
                var density = cell.Phase == RainCellPhase.Nucleating
                    ? Math.Clamp(cell.CloudDensity * 0.45f, 0f, 0.45f)
                    : Math.Clamp(MathF.Max(cell.CurrentIntensity, cell.CloudDensity * 0.4f), 0f, 1f);
                var radius = MathF.Max(cell.Radii.X, cell.Radii.Y);
                if (radius <= 0f || density <= 0.001f)
                    continue;
                packedCells[packedCount++] = ViewportRainCloud.PackCell(cell.Center, radius, density);
                if (packedCount == 1 && !cloud.IsActive)
                    cloudAltitude = cell.CloudBaseAltitude;
            }
            var hazeLum = cloud.HazeLuminance > 0f
                ? cloud.HazeLuminance
                : Vector3.Dot(atmosphere.HorizonColor, new Vector3(0.2126f, 0.7152f, 0.0722f));
            renderer.SetRainCells(packedCells[..packedCount], cloudAltitude, hazeLum);
        }
        else
        {
            renderer.SetRainCells([]);
        }
        renderer.Light = light;

        if (submersion > 0f)
        {
            var visibility = float.Lerp(30f, 13f, Math.Clamp(submersion / 9f, 0f, 1f));
            var ambient = atmosphere.SkyAmbientColor * new Vector3(0.30f, 0.61f, 0.56f);
            var waterColor = new Vector3(0.028f, 0.096f, 0.090f) * (0.34f + 0.66f * Math.Clamp(light.DirectionToLight.Y * 2f, 0f, 1f));
            atmosphere = new ViewportAtmosphere(waterColor, waterColor * 1.35f, 0.4f, visibility,
                ambient, ambient * 0.6f, exposure: atmosphere.Exposure, toneMappingEnabled: atmosphere.ToneMappingEnabled,
                microBumpStrength: atmosphere.MicroBumpStrength, vignetteIntensity: 0.15f);
            var daylight = renderer.Light;
            renderer.Light = new DirectionalLight(daylight.DirectionToLight,
                daylight.Color * new Vector3(0.42f, 0.73f, 0.63f), daylight.Intensity);
        }

        var night = SolarLighting.NightWeight(elevation);
        var nightGrade = _profile.NightGrade;
        renderer.ColorGrade = new ColorGrade(
            float.Lerp(_dayGrade.Saturation, nightGrade.Saturation, night),
            float.Lerp(_dayGrade.Contrast, nightGrade.Contrast, night),
            float.Lerp(_dayGrade.Olive, nightGrade.Olive, night),
            Vector3.Lerp(_dayGrade.ShadowTint, nightGrade.ShadowTint, night),
            Vector3.Lerp(_dayGrade.HighlightTint, nightGrade.HighlightTint, night));

        if (_applied != atmosphere)
        {
            renderer.Atmosphere = atmosphere;
            _applied = atmosphere;
        }
    }

    private DirectionalLight AdjustLight(DirectionalLight light) =>
        _profile.LightAdjuster is { } adjuster ? adjuster(light) : light;

    private const float RainExposureLift = 1.3f;

    private static ViewportAtmosphere RainAtmosphere(in ViewportAtmosphere source)
    {
        var luminance = new Vector3(0.2126f, 0.7152f, 0.0722f);
        var slate = new Vector3(0.56f, 0.58f, 0.60f);
        var horizon = slate * Vector3.Dot(source.HorizonColor, luminance);
        var zenith = Vector3.Lerp(slate * Vector3.Dot(source.ZenithColor, luminance), horizon * 0.65f, 0.6f);
        return new ViewportAtmosphere(horizon, zenith, source.FogStart * 0.36f, source.FogEnd * 0.58f,
            source.SkyAmbientColor, source.GroundAmbientColor * 0.92f,
            source.HeightFogBase, source.HeightFogDensity * 1.65f, source.SunGlowIntensity * 0.22f,
            // Without the sun the scene is lit by the sky alone; a camera opens up for it.
            source.Exposure * RainExposureLift,
            source.ToneMappingEnabled, source.MicroBumpStrength, source.VignetteIntensity, source.DangerPulse,
            cloudCoverage: 1f, bloomIntensity: source.BloomIntensity * 0.60f, bloomThreshold: source.BloomThreshold,
            ambientOcclusionStrength: source.AmbientOcclusionStrength, ambientOcclusionRadius: source.AmbientOcclusionRadius);
    }
}
