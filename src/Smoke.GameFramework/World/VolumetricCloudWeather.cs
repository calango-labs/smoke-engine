using Smoke.Extensions;
using Smoke.Hosting;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.World;

/// <summary>How the weather shapes the volumetric cloud layer. The game supplies the layer and its tuning.</summary>
public sealed record VolumetricCloudSkyProfile
{
    /// <summary>The layer under a clear sky. Its coverage is the clear-sky coverage.</summary>
    public VolumetricCloudSettings Layer { get; init; } = new VolumetricCloudSettings().WithQuality(VolumetricCloudQuality.Light);

    /// <summary>Coverage under a fully overcast regime.</summary>
    public float OvercastCoverage { get; init; } = 0.97f;

    /// <summary>Length of the noise wind for each metre per second of surface wind.</summary>
    public float WindScale { get; init; } = 0.1f;

    public CloudWindSpeeds WindSpeeds { get; init; } = CloudWindSpeeds.Default;

    /// <summary>Density a fully condensed rain cell adds at its centre, through a cloud effector.</summary>
    public float RainCellPower { get; init; } = 0.8f;

    /// <summary>Radius of the cloud over a rain cell, in multiples of the cell's larger radius. A cumulonimbus is wider than its rain shaft.</summary>
    public float RainCellSpread { get; init; } = 3f;

    /// <summary>Smallest radius of the cloud over a rain cell, in metres.</summary>
    public float RainCellMinimumRadius { get; init; } = 1_000f;

    /// <summary>Time constant, in seconds, with which the coverage follows a change of regime or region.</summary>
    public float CoverageResponseSeconds { get; init; } = 20f;

    /// <summary>
    /// The least light on the clouds, in the units of the scene light. Between sunset and moonrise the scene light goes out, but a
    /// layer kilometres up still catches the twilight; without a floor it turns black against the sky.
    /// </summary>
    public DirectionalLight LeastLight { get; init; } = EnvironmentLightingPreset.NightGloom.Light;

    /// <summary>Share of the scene light the clouds take, so a strong sun on the ground does not burn the sky out.</summary>
    public float SceneLightScale { get; init; } = 1f;

    /// <summary>Linear colour of a lightning flash inside the cloud of a rain cell.</summary>
    public Vector3 LightningColor { get; init; } = new(0.72f, 0.8f, 1f);

    /// <summary>Intensity of the cloud light at the peak of a lightning stroke. 0 turns the flashes off.</summary>
    public float LightningIntensity { get; init; } = 16f;

    /// <summary>Reach of a lightning flash through the cloud, in metres.</summary>
    public float LightningRadius { get; init; } = 8_000f;

    /// <summary>How long a flash lasts, its strokes included, in seconds.</summary>
    public float LightningSeconds { get; init; } = 0.7f;

    /// <summary>
    /// Brightness of a flash, 0 to 1, <paramref name="elapsed"/> seconds after its strike. A flash is two or three strokes that
    /// each fade in a few tens of milliseconds; <paramref name="sequence"/> varies their timing from one strike to the next.
    /// </summary>
    public float LightningFlashAt(float elapsed, uint sequence)
    {
        if (!(elapsed >= 0f) || elapsed >= LightningSeconds)
            return 0f;
        var spread = (sequence * 2654435761u >> 8) / 16_777_216f;
        var second = LightningSeconds * (0.15f + 0.15f * spread);
        var third = LightningSeconds * (0.45f + 0.25f * spread);
        var brightness = Stroke(elapsed, 0f, 1f) + Stroke(elapsed, second, 0.75f);
        if (spread > 0.35f)
            brightness += Stroke(elapsed, third, 0.5f);
        return MathF.Min(brightness, 1f) * (1f - elapsed / LightningSeconds);

        static float Stroke(float elapsed, float start, float peak) =>
            elapsed >= start ? peak * MathF.Exp(-(elapsed - start) / 0.04f) : 0f;
    }

    /// <summary>Where a flash lights the cloud of a rain cell: over the strike, at the height of the cell's cloud.</summary>
    public Vector3 LightningPosition(Vector3 strike) => new(strike.X, RainCellCloudHeight, strike.Z);

    private float RainCellCloudHeight => Layer.Floor + (Layer.Ceiling - Layer.Floor) * 0.3f;

    /// <summary>
    /// The effector that builds the cloud over a rain cell: centred in the lower third of the layer above the cell, sized from its
    /// radii, and as strong as the cell has condensed. Returns false for a cell with nothing to show.
    /// </summary>
    public bool TryGetRainCellEffector(in RainCell cell, out VolumetricCloudEffector effector)
    {
        var power = cell.IsActive ? Math.Clamp(cell.CloudDensity, 0f, 1f) * RainCellPower : 0f;
        if (power <= 0.001f)
        {
            effector = default;
            return false;
        }
        var radius = MathF.Max(MathF.Max(cell.Radii.X, cell.Radii.Y) * RainCellSpread, RainCellMinimumRadius);
        effector = new VolumetricCloudEffector(new Vector3(cell.Center.X, RainCellCloudHeight, cell.Center.Y), radius, power);
        return true;
    }

    /// <summary>The layer at an overcast factor in [0, 1], between the clear and the overcast coverage.</summary>
    public VolumetricCloudSettings LayerAt(float overcast) =>
        Layer with { Coverage = float.Lerp(Layer.Coverage, OvercastCoverage, Math.Clamp(overcast, 0f, 1f)) };
}

/// <summary>
/// Draws the volumetric cloud layer when <see cref="Visible"/>, with the coverage of the regime over the camera and the drift of
/// the surface wind, and a dense cloud builds over each rain cell. Lightning lights the cloud of its cell from inside. The noise is
/// loaded the first time the layer is shown, so a game that never shows it never reads it. This subsystem owns the renderer's cloud
/// effectors and cloud lights, and lights the clouds with the scene light, never weaker than <see cref="VolumetricCloudSkyProfile.LeastLight"/>.
/// Renderers without <see cref="IVolumetricCloudRenderer"/> are left alone.
/// </summary>
public sealed partial class VolumetricCloudSubsystem : GameSubsystem, IRenderSubsystem
{
    private readonly VolumetricCloudSkyProfile _profile;
    private readonly Func<VolumetricCloudNoise> _loadNoise;
    private readonly CloudWindController _wind = new();
    private IWeatherState _weather = null!;
    private VolumetricCloudNoise? _noise;
    private IVolumetricCloudRenderer? _noiseOwner;
    private float _overcast = float.NaN;
    private int _effectorCount;
    private uint _lightningSequence;
    private bool _lightningSeen;
    private float _flashElapsed = float.PositiveInfinity;
    private Vector3 _flashPosition;
    private uint _flashSequence;
    private bool _flashLit;

    /// <summary>Accepts a field prepared during loading, for example by <see cref="CloudField.Generate"/>.</summary>
    public VolumetricCloudSubsystem(VolumetricCloudSkyProfile profile, VolumetricCloudNoise field)
        : this(profile, () => field)
    {
        ArgumentNullException.ThrowIfNull(field);
        field.Validate();
    }

    public VolumetricCloudSubsystem(VolumetricCloudSkyProfile profile, Func<VolumetricCloudNoise> loadNoise)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(loadNoise);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(profile.OvercastCoverage);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.WindScale);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(profile.CoverageResponseSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.RainCellPower);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(profile.RainCellSpread);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.RainCellMinimumRadius);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.LightningColor);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.LightningIntensity);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(profile.LightningRadius);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(profile.LightningSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.LeastLight.Color);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.LeastLight.Intensity);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(profile.SceneLightScale);
        _profile = profile;
        _loadNoise = loadNoise;
    }

    /// <summary>Runs after <see cref="AtmosphereLightingSubsystem"/>, which sets the sun the clouds are lit by.</summary>
    public override int ExecutionOrder => 46;

    public bool Visible { get; set; }

    protected override void OnInitialize() => _weather = Services.GetRequired<IWeatherState>();

    public void OnRender(in RenderStepContext context)
    {
        if (context.Renderer is not IVolumetricCloudRenderer clouds)
            return;
        if (!Visible)
        {
            clouds.VolumetricClouds = null;
            clouds.VolumetricCloudSun = null;
            SetRainCellEffectors(clouds, []);
            SetLightning(clouds, 0f);
            return;
        }
        if (!ReferenceEquals(_noiseOwner, clouds))
        {
            clouds.SetVolumetricCloudNoise(_noise ??= _loadNoise());
            _noiseOwner = clouds;
        }

        var deltaSeconds = MathF.Max(context.RenderDeltaSeconds, 0f);
        var overcast = _weather.OvercastFactorAt(context.CameraEye);
        _overcast = float.IsNaN(_overcast)
            ? overcast
            : float.Lerp(_overcast, overcast, 1f - MathF.Exp(-deltaSeconds / _profile.CoverageResponseSeconds));
        var layer = _profile.LayerAt(_overcast);
        var direction = _weather.WindDirectionNormalized;
        var wind = new Vector2(direction.X, direction.Z) * (_weather.WindSpeedMetersPerSecond * _profile.WindScale);
        clouds.VolumetricCloudDrift = _wind.Advance(in layer, wind, _profile.WindSpeeds, deltaSeconds);
        clouds.VolumetricClouds = layer;
        var light = context.Renderer.Light;
        clouds.VolumetricCloudSun = SolarLighting.CloudLight(
            new DirectionalLight(light.DirectionToLight, light.Color, light.Intensity * _profile.SceneLightScale), _profile.LeastLight);

        Span<RainCell> cells = stackalloc RainCell[RainCellField.MaxRainCells];
        Span<VolumetricCloudEffector> effectors = stackalloc VolumetricCloudEffector[RainCellField.MaxRainCells];
        var cellCount = _weather.ActiveRainCellCount > 0 ? _weather.CopyRainCells(cells) : 0;
        var count = 0;
        for (var i = 0; i < cellCount; i++)
        {
            if (_profile.TryGetRainCellEffector(in cells[i], out var effector))
                effectors[count++] = effector;
        }
        SetRainCellEffectors(clouds, effectors[..count]);

        // A strike from before the first frame, such as one restored with a save, does not flash.
        var strike = _weather.LatestLightning;
        if (_lightningSeen && strike.Sequence != _lightningSequence)
        {
            _flashElapsed = 0f;
            _flashPosition = _profile.LightningPosition(strike.Origin);
            _flashSequence = strike.Sequence;
        }
        else
            _flashElapsed += deltaSeconds;
        _lightningSequence = strike.Sequence;
        _lightningSeen = true;
        SetLightning(clouds, _profile.LightningFlashAt(_flashElapsed, _flashSequence));
    }

    // The flash is the only cloud light this subsystem sets; once it fades, the list is cleared once and then left alone.
    private void SetLightning(IVolumetricCloudRenderer clouds, float brightness)
    {
        var intensity = _profile.LightningIntensity * brightness;
        if (intensity > 0f)
        {
            Span<VolumetricCloudLight> light = [new VolumetricCloudLight(_flashPosition, _profile.LightningRadius, _profile.LightningColor, intensity)];
            clouds.SetVolumetricCloudLights(light);
            _flashLit = true;
        }
        else if (_flashLit)
        {
            clouds.SetVolumetricCloudLights([]);
            _flashLit = false;
        }
    }

    // Rain cells are the only effectors this subsystem sets; with none, the list is cleared once and then left alone.
    private void SetRainCellEffectors(IVolumetricCloudRenderer clouds, ReadOnlySpan<VolumetricCloudEffector> effectors)
    {
        if (effectors.Length == 0 && _effectorCount == 0)
            return;
        clouds.SetVolumetricCloudEffectors(effectors);
        _effectorCount = effectors.Length;
    }
}
