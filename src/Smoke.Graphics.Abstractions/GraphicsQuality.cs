namespace Smoke.Graphics.Abstractions;

/// <summary>Scalability tier for graphics quality presets and individual feature groups.</summary>
public enum GraphicsQualityLevel : byte
{
    Low = 0,
    Medium = 1,
    High = 2,
    Ultra = 3
}

/// <summary>Independent rendering feature groups controlled by <see cref="GraphicsQualitySettings"/>.</summary>
public enum GraphicsQualityGroup : byte
{
    Shadows = 0,
    PostProcess = 1,
    AntiAliasing = 2,
    Water = 3,
    ViewDistance = 4,
    Foliage = 5,
    Effects = 6
}

/// <summary>Inclusive minimum and maximum quality level constraint for a <see cref="GraphicsQualityGroup"/>.</summary>
public readonly record struct GraphicsQualityLock
{
    public GraphicsQualityLock(GraphicsQualityLevel minimum, GraphicsQualityLevel maximum)
    {
        if (!Enum.IsDefined(minimum))
            throw new ArgumentOutOfRangeException(nameof(minimum), minimum, "Invalid graphics quality level.");
        if (!Enum.IsDefined(maximum))
            throw new ArgumentOutOfRangeException(nameof(maximum), maximum, "Invalid graphics quality level.");
        if (minimum > maximum)
            throw new ArgumentOutOfRangeException(nameof(minimum), minimum,
                $"Minimum quality ({minimum}) cannot exceed maximum quality ({maximum}).");

        Minimum = minimum;
        Maximum = maximum;
    }

    public GraphicsQualityLevel Minimum { get; }
    public GraphicsQualityLevel Maximum { get; }

    public GraphicsQualityLevel Clamp(GraphicsQualityLevel level)
    {
        if (!Enum.IsDefined(level))
            throw new ArgumentOutOfRangeException(nameof(level), level, "Invalid graphics quality level.");
        if (level < Minimum)
            return Minimum;
        if (level > Maximum)
            return Maximum;
        return level;
    }
}

/// <summary>Per-group quality selections and internal render scale applied to an <see cref="IRenderSettings"/> target.</summary>
public readonly record struct GraphicsQualitySettings
{
    public const float MinRenderScale = 0.5f;
    public const float MaxRenderScale = 1.0f;

    public GraphicsQualitySettings() { }

    public GraphicsQualityLevel Shadows { get; init; } = GraphicsQualityLevel.High;
    public GraphicsQualityLevel PostProcess { get; init; } = GraphicsQualityLevel.High;
    public GraphicsQualityLevel AntiAliasing { get; init; } = GraphicsQualityLevel.High;
    public GraphicsQualityLevel Water { get; init; } = GraphicsQualityLevel.High;
    public GraphicsQualityLevel ViewDistance { get; init; } = GraphicsQualityLevel.High;
    public GraphicsQualityLevel Foliage { get; init; } = GraphicsQualityLevel.High;
    public GraphicsQualityLevel Effects { get; init; } = GraphicsQualityLevel.High;
    public float RenderScale { get; init; } = MaxRenderScale;

    public GraphicsQualityLevel GetGroup(GraphicsQualityGroup group) => group switch
    {
        GraphicsQualityGroup.Shadows => Shadows,
        GraphicsQualityGroup.PostProcess => PostProcess,
        GraphicsQualityGroup.AntiAliasing => AntiAliasing,
        GraphicsQualityGroup.Water => Water,
        GraphicsQualityGroup.ViewDistance => ViewDistance,
        GraphicsQualityGroup.Foliage => Foliage,
        GraphicsQualityGroup.Effects => Effects,
        _ => throw new ArgumentOutOfRangeException(nameof(group), group, "Invalid graphics quality group.")
    };

    public GraphicsQualitySettings WithGroup(GraphicsQualityGroup group, GraphicsQualityLevel level)
    {
        if (!Enum.IsDefined(level))
            throw new ArgumentOutOfRangeException(nameof(level), level, "Invalid graphics quality level.");

        return group switch
        {
            GraphicsQualityGroup.Shadows => this with { Shadows = level },
            GraphicsQualityGroup.PostProcess => this with { PostProcess = level },
            GraphicsQualityGroup.AntiAliasing => this with { AntiAliasing = level },
            GraphicsQualityGroup.Water => this with { Water = level },
            GraphicsQualityGroup.ViewDistance => this with { ViewDistance = level },
            GraphicsQualityGroup.Foliage => this with { Foliage = level },
            GraphicsQualityGroup.Effects => this with { Effects = level },
            _ => throw new ArgumentOutOfRangeException(nameof(group), group, "Invalid graphics quality group.")
        };
    }

    /// <summary>Returns the engine's baseline settings for the requested preset tier.</summary>
    public static GraphicsQualitySettings Preset(GraphicsQualityLevel level)
    {
        if (!Enum.IsDefined(level))
            throw new ArgumentOutOfRangeException(nameof(level), level, "Invalid graphics quality level.");

        var renderScale = level switch
        {
            GraphicsQualityLevel.Low => 0.75f,
            GraphicsQualityLevel.Medium => 0.9f,
            _ => MaxRenderScale
        };
        return new GraphicsQualitySettings
        {
            Shadows = level,
            PostProcess = level,
            AntiAliasing = level,
            Water = level,
            ViewDistance = level,
            Foliage = level,
            Effects = level,
            RenderScale = renderScale
        };
    }

    /// <summary>Suggests an initial preset from adapter capabilities without hard-coding vendor names.</summary>
    public static GraphicsQualityLevel SuggestPreset(GraphicsDeviceInfo? device)
    {
        if (device?.Capabilities is { } capabilities)
            return GraphicsHardwareTierEvaluator.Evaluate(in capabilities).RecommendedTier;
        return device is { IsDiscrete: true } ? GraphicsQualityLevel.High : GraphicsQualityLevel.Medium;
    }

    public void Validate()
    {
        ValidateLevel(Shadows, nameof(Shadows));
        ValidateLevel(PostProcess, nameof(PostProcess));
        ValidateLevel(AntiAliasing, nameof(AntiAliasing));
        ValidateLevel(Water, nameof(Water));
        ValidateLevel(ViewDistance, nameof(ViewDistance));
        ValidateLevel(Foliage, nameof(Foliage));
        ValidateLevel(Effects, nameof(Effects));

        if (!float.IsFinite(RenderScale) || RenderScale is < MinRenderScale or > MaxRenderScale)
            throw new ArgumentOutOfRangeException(nameof(RenderScale), RenderScale,
                $"RenderScale must be finite and between {MinRenderScale} and {MaxRenderScale}.");
    }

    private static void ValidateLevel(GraphicsQualityLevel level, string paramName)
    {
        if (!Enum.IsDefined(level))
            throw new ArgumentOutOfRangeException(paramName, level, "Invalid graphics quality level.");
    }
}

/// <summary>
/// Configurable mapping from <see cref="GraphicsQualitySettings"/> and presets to <see cref="IRenderSettings"/>.
/// Supports overriding preset definitions, locking per-group bounds, and replacing per-group mappers.
/// </summary>
public sealed class GraphicsQualityProfile
{
    private const int LevelCount = 4;
    private const int GroupCount = 7;

    // Apply PostProcess (HdrEnabled) before AntiAliasing (TAA/MSAA) and Water (SSR depends on TAA).
    private static readonly GraphicsQualityGroup[] ApplyOrder =
    [
        GraphicsQualityGroup.Shadows,
        GraphicsQualityGroup.PostProcess,
        GraphicsQualityGroup.AntiAliasing,
        GraphicsQualityGroup.Water,
        GraphicsQualityGroup.ViewDistance,
        GraphicsQualityGroup.Foliage,
        GraphicsQualityGroup.Effects
    ];

    private readonly GraphicsQualitySettings[] _presets = new GraphicsQualitySettings[LevelCount];
    private readonly GraphicsQualityLock?[] _locks = new GraphicsQualityLock?[GroupCount];
    private readonly Action<GraphicsQualityLevel, IRenderSettings>?[] _mappers =
        new Action<GraphicsQualityLevel, IRenderSettings>?[GroupCount];

    public GraphicsQualityProfile()
    {
        for (var i = 0; i < LevelCount; i++)
            _presets[i] = GraphicsQualitySettings.Preset((GraphicsQualityLevel)i);
    }

    private GraphicsQualityProfile(
        GraphicsQualitySettings[] presets,
        GraphicsQualityLock?[] locks,
        Action<GraphicsQualityLevel, IRenderSettings>?[] mappers)
    {
        Array.Copy(presets, _presets, LevelCount);
        Array.Copy(locks, _locks, GroupCount);
        Array.Copy(mappers, _mappers, GroupCount);
    }

    public GraphicsQualitySettings GetPreset(GraphicsQualityLevel level)
    {
        if (!Enum.IsDefined(level))
            throw new ArgumentOutOfRangeException(nameof(level), level, "Invalid graphics quality level.");
        return _presets[(int)level];
    }

    public void SetPreset(GraphicsQualityLevel level, GraphicsQualitySettings settings)
    {
        if (!Enum.IsDefined(level))
            throw new ArgumentOutOfRangeException(nameof(level), level, "Invalid graphics quality level.");
        settings.Validate();
        _presets[(int)level] = settings;
    }

    public void Lock(
        GraphicsQualityGroup group,
        GraphicsQualityLevel minimum = GraphicsQualityLevel.Low,
        GraphicsQualityLevel maximum = GraphicsQualityLevel.Ultra)
    {
        var index = ValidateGroup(group);
        _locks[index] = new GraphicsQualityLock(minimum, maximum);
    }

    public void Lock(GraphicsQualityGroup group, GraphicsQualityLevel exactLevel) =>
        Lock(group, exactLevel, exactLevel);

    public void ClearLock(GraphicsQualityGroup group)
    {
        var index = ValidateGroup(group);
        _locks[index] = null;
    }

    public GraphicsQualityLock? GetLock(GraphicsQualityGroup group) =>
        _locks[ValidateGroup(group)];

    public void Map(GraphicsQualityGroup group, Action<GraphicsQualityLevel, IRenderSettings> mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        var index = ValidateGroup(group);
        _mappers[index] = mapper;
    }

    public void ClearMap(GraphicsQualityGroup group)
    {
        var index = ValidateGroup(group);
        _mappers[index] = null;
    }

    /// <summary>Validates <paramref name="requested"/> and clamps every group against configured locks.</summary>
    public GraphicsQualitySettings Resolve(GraphicsQualitySettings requested)
    {
        requested.Validate();
        var resolved = requested;
        for (var i = 0; i < ApplyOrder.Length; i++)
        {
            var group = ApplyOrder[i];
            if (_locks[(int)group] is { } constraint)
                resolved = resolved.WithGroup(group, constraint.Clamp(resolved.GetGroup(group)));
        }
        return resolved;
    }

    /// <summary>Resolves and applies a preset level to <paramref name="renderer"/>, returning the effective settings.</summary>
    public GraphicsQualitySettings Apply(IRenderSettings renderer, GraphicsQualityLevel presetLevel)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        return Apply(renderer, GetPreset(presetLevel));
    }

    /// <summary>Resolves locks and applies every quality group plus render scale to <paramref name="renderer"/>.</summary>
    public GraphicsQualitySettings Apply(IRenderSettings renderer, GraphicsQualitySettings requested)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        var resolved = Resolve(requested);
        for (var i = 0; i < ApplyOrder.Length; i++)
        {
            var group = ApplyOrder[i];
            var level = resolved.GetGroup(group);
            var mapper = _mappers[(int)group];
            if (mapper is not null)
                mapper(level, renderer);
            else
                ApplyDefaultGroup(group, level, renderer);
        }
        renderer.RenderScale = resolved.RenderScale;
        return resolved;
    }

    /// <summary>Creates an independent copy so callers can freeze options before starting a runtime session.</summary>
    public GraphicsQualityProfile Clone() => new(_presets, _locks, _mappers);

    /// <summary>Applies the engine's built-in mapping for a single quality group.</summary>
    public static void ApplyDefaultGroup(
        GraphicsQualityGroup group,
        GraphicsQualityLevel level,
        IRenderSettings renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (!Enum.IsDefined(level))
            throw new ArgumentOutOfRangeException(nameof(level), level, "Invalid graphics quality level.");

        switch (group)
        {
            case GraphicsQualityGroup.Shadows:
                switch (level)
                {
                    case GraphicsQualityLevel.Low:
                        renderer.ShadowsEnabled = false;
                        renderer.ShadowCascadeCount = 1;
                        renderer.ShadowMapSize = 512;
                        renderer.ShadowDistance = 40f;
                        renderer.ShadowPenumbraDegrees = 0f;
                        renderer.UseCoarseDistantTerrainShadows = true;
                        break;
                    case GraphicsQualityLevel.Medium:
                        renderer.ShadowsEnabled = true;
                        renderer.ShadowCascadeCount = 2;
                        renderer.ShadowMapSize = 1024;
                        renderer.ShadowDistance = 80f;
                        renderer.ShadowPenumbraDegrees = 0f;
                        renderer.UseCoarseDistantTerrainShadows = true;
                        break;
                    case GraphicsQualityLevel.High:
                        renderer.ShadowsEnabled = true;
                        renderer.ShadowCascadeCount = 3;
                        renderer.ShadowMapSize = 2048;
                        renderer.ShadowDistance = 140f;
                        renderer.ShadowPenumbraDegrees = 0.35f;
                        renderer.UseCoarseDistantTerrainShadows = false;
                        break;
                    case GraphicsQualityLevel.Ultra:
                        renderer.ShadowsEnabled = true;
                        renderer.ShadowCascadeCount = 4;
                        renderer.ShadowMapSize = 2048;
                        renderer.ShadowDistance = 220f;
                        renderer.ShadowPenumbraDegrees = 0.55f;
                        renderer.UseCoarseDistantTerrainShadows = false;
                        break;
                }
                break;

            case GraphicsQualityGroup.PostProcess:
                switch (level)
                {
                    case GraphicsQualityLevel.Low:
                        renderer.HdrEnabled = false;
                        renderer.PostProcessingEnabled = false;
                        renderer.BloomEnabled = false;
                        renderer.AmbientOcclusionEnabled = false;
                        break;
                    case GraphicsQualityLevel.Medium:
                        renderer.HdrEnabled = true;
                        renderer.PostProcessingEnabled = true;
                        renderer.BloomEnabled = true;
                        renderer.AmbientOcclusionEnabled = false;
                        break;
                    case GraphicsQualityLevel.High:
                    case GraphicsQualityLevel.Ultra:
                        renderer.HdrEnabled = true;
                        renderer.PostProcessingEnabled = true;
                        renderer.BloomEnabled = true;
                        renderer.AmbientOcclusionEnabled = true;
                        break;
                }
                break;

            case GraphicsQualityGroup.AntiAliasing:
                switch (level)
                {
                    case GraphicsQualityLevel.Low:
                        renderer.TemporalAntiAliasingEnabled = false;
                        renderer.MsaaSampleCount = 1;
                        break;
                    case GraphicsQualityLevel.Medium:
                        renderer.TemporalAntiAliasingEnabled = true;
                        renderer.MsaaSampleCount = 1;
                        break;
                    case GraphicsQualityLevel.High:
                        renderer.TemporalAntiAliasingEnabled = true;
                        renderer.MsaaSampleCount = 2;
                        break;
                    case GraphicsQualityLevel.Ultra:
                        renderer.TemporalAntiAliasingEnabled = true;
                        renderer.MsaaSampleCount = 4;
                        break;
                }
                break;

            case GraphicsQualityGroup.Water:
                switch (level)
                {
                    case GraphicsQualityLevel.Low:
                        renderer.ScreenSpaceReflectionsEnabled = false;
                        renderer.Swell = renderer.Swell with { Refraction = false };
                        break;
                    case GraphicsQualityLevel.Medium:
                        renderer.ScreenSpaceReflectionsEnabled = false;
                        renderer.Swell = renderer.Swell with { Refraction = true };
                        break;
                    case GraphicsQualityLevel.High:
                    case GraphicsQualityLevel.Ultra:
                        renderer.ScreenSpaceReflectionsEnabled = true;
                        renderer.Swell = renderer.Swell with { Refraction = true };
                        break;
                }
                break;

            case GraphicsQualityGroup.ViewDistance:
                switch (level)
                {
                    case GraphicsQualityLevel.Low:
                        renderer.SimplifyDistantTerrain = true;
                        renderer.UniversalDitherFadeMeters = 12f;
                        break;
                    case GraphicsQualityLevel.Medium:
                        renderer.SimplifyDistantTerrain = true;
                        renderer.UniversalDitherFadeMeters = 8f;
                        break;
                    case GraphicsQualityLevel.High:
                        renderer.SimplifyDistantTerrain = false;
                        renderer.UniversalDitherFadeMeters = 4f;
                        break;
                    case GraphicsQualityLevel.Ultra:
                        renderer.SimplifyDistantTerrain = false;
                        renderer.UniversalDitherFadeMeters = 0f;
                        break;
                }
                break;

            case GraphicsQualityGroup.Foliage:
                renderer.CullUnexpandedGrassCards = level is GraphicsQualityLevel.Low or GraphicsQualityLevel.Medium;
                break;

            case GraphicsQualityGroup.Effects:
                switch (level)
                {
                    case GraphicsQualityLevel.Low:
                        renderer.SpecularLightingEnabled = false;
                        renderer.SkyIrradianceEnabled = false;
                        break;
                    case GraphicsQualityLevel.Medium:
                        renderer.SpecularLightingEnabled = true;
                        renderer.SkyIrradianceEnabled = false;
                        break;
                    case GraphicsQualityLevel.High:
                    case GraphicsQualityLevel.Ultra:
                        renderer.SpecularLightingEnabled = true;
                        renderer.SkyIrradianceEnabled = true;
                        break;
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(group), group, "Invalid graphics quality group.");
        }
    }

    private static int ValidateGroup(GraphicsQualityGroup group)
    {
        if (!Enum.IsDefined(group))
            throw new ArgumentOutOfRangeException(nameof(group), group, "Invalid graphics quality group.");
        return (int)group;
    }
}
