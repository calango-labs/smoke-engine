using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Four (kx, kz, angular speed, amplitude) harmonics. The default disables displacement.
/// Opt-in mesh UVs carry depth in X and a surface or bed tag in Y.</summary>
public readonly record struct ViewportSwell(Vector4 First, Vector4 Second, Vector4 Third, Vector4 Fourth, float Seconds)
{
    /// <summary>Copy opaque HDR colour and depth for screen-space transmission.</summary>
    public bool Refraction { get; init; }

    /// <summary>Local waves as (world X, world Z, age in seconds, crest height in metres).</summary>
    public Vector4 Ripple0 { get; init; }
    public Vector4 Ripple1 { get; init; }
    public Vector4 Ripple2 { get; init; }
    public Vector4 Ripple3 { get; init; }
    public const float SurfaceTag = -4096f;
    public const float BedTag = -4094f;
}

/// <summary>Linear sky colors, hemisphere ambient fill, and radial/height fog parameters in world units.</summary>
public readonly record struct ViewportAtmosphere
{
    public ViewportAtmosphere(Vector3 horizonColor, Vector3 zenithColor, float fogStart, float fogEnd)
        : this(horizonColor, zenithColor, fogStart, fogEnd, Vector3.Zero, Vector3.Zero)
    {
    }

    public ViewportAtmosphere(Vector3 horizonColor, Vector3 zenithColor, float fogStart, float fogEnd,
        Vector3 skyAmbientColor, Vector3 groundAmbientColor, float heightFogBase = 0f, float heightFogDensity = 0f,
        float sunGlowIntensity = 0f, float exposure = 1f, bool toneMappingEnabled = false, float microBumpStrength = 0.08f,
        float vignetteIntensity = 0f, float dangerPulse = 0f, float cloudCoverage = 0f,
        float bloomIntensity = 0f, float bloomThreshold = 1.0f, float ambientOcclusionStrength = 0f, float ambientOcclusionRadius = 0.85f)
    {
        ValidateColor(horizonColor, nameof(horizonColor));
        ValidateColor(zenithColor, nameof(zenithColor));
        ValidateColor(skyAmbientColor, nameof(skyAmbientColor));
        ValidateColor(groundAmbientColor, nameof(groundAmbientColor));
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(fogStart);
        ArgumentOutOfRangeException.ThrowIfNotFinite(fogEnd);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(fogEnd, fogStart);
        ArgumentOutOfRangeException.ThrowIfNotFinite(heightFogBase);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(heightFogDensity);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(sunGlowIntensity);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(exposure);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(microBumpStrength);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(vignetteIntensity);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(dangerPulse);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(cloudCoverage);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(bloomIntensity);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(bloomThreshold);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(ambientOcclusionStrength);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(ambientOcclusionRadius);

        HorizonColor = horizonColor;
        ZenithColor = zenithColor;
        FogStart = fogStart;
        FogEnd = fogEnd;
        SkyAmbientColor = skyAmbientColor;
        GroundAmbientColor = groundAmbientColor;
        HasHemisphereAmbient = skyAmbientColor != Vector3.Zero || groundAmbientColor != Vector3.Zero;
        HeightFogBase = heightFogBase;
        HeightFogDensity = heightFogDensity;
        SunGlowIntensity = sunGlowIntensity;
        Exposure = exposure;
        ToneMappingEnabled = toneMappingEnabled;
        MicroBumpStrength = HasHemisphereAmbient ? microBumpStrength : 0f;
        VignetteIntensity = vignetteIntensity;
        DangerPulse = dangerPulse;
        CloudCoverage = cloudCoverage;
        BloomIntensity = bloomIntensity;
        BloomThreshold = bloomThreshold;
        AmbientOcclusionStrength = ambientOcclusionStrength;
        AmbientOcclusionRadius = ambientOcclusionRadius;
    }

    public Vector3 HorizonColor { get; }
    public Vector3 ZenithColor { get; }
    public float FogStart { get; }
    public float FogEnd { get; }
    public Vector3 SkyAmbientColor { get; }
    public Vector3 GroundAmbientColor { get; }
    public bool HasHemisphereAmbient { get; }
    public float HeightFogBase { get; }
    public float HeightFogDensity { get; }
    public float SunGlowIntensity { get; }
    public float Exposure { get; }
    public bool ToneMappingEnabled { get; }
    public float MicroBumpStrength { get; }
    public float VignetteIntensity { get; }
    public float DangerPulse { get; }
    public float CloudCoverage { get; }
    public float BloomIntensity { get; }
    public float BloomThreshold { get; }
    public float AmbientOcclusionStrength { get; }
    public float AmbientOcclusionRadius { get; }

    /// <summary>Returns a copy of this atmosphere with updated vignette and danger pulse values.</summary>
    public ViewportAtmosphere WithFeedback(float vignetteIntensity, float dangerPulse) =>
        new(HorizonColor, ZenithColor, FogStart, FogEnd, SkyAmbientColor, GroundAmbientColor,
            HeightFogBase, HeightFogDensity, SunGlowIntensity, Exposure, ToneMappingEnabled,
            MicroBumpStrength, Math.Clamp(vignetteIntensity, 0f, 1f), Math.Clamp(dangerPulse, 0f, 1f), CloudCoverage,
            BloomIntensity, BloomThreshold, AmbientOcclusionStrength, AmbientOcclusionRadius);

    /// <summary>
    /// Returns a copy with a game's lighting look applied on top of a preset: the sky and ground ambient scaled by
    /// <paramref name="ambientScale"/>, the height-fog density by <paramref name="heightFogScale"/>, the exposure by
    /// <paramref name="exposureScale"/>, and the ambient occlusion strength and radius replaced when given.
    /// </summary>
    public ViewportAtmosphere WithLighting(float ambientScale = 1f, float heightFogScale = 1f, float exposureScale = 1f,
        float? ambientOcclusionStrength = null, float? ambientOcclusionRadius = null) =>
        new(HorizonColor, ZenithColor, FogStart, FogEnd,
            Vector3.Clamp(SkyAmbientColor * ambientScale, Vector3.Zero, Vector3.One),
            Vector3.Clamp(GroundAmbientColor * ambientScale, Vector3.Zero, Vector3.One),
            HeightFogBase, HeightFogDensity * heightFogScale, SunGlowIntensity, Exposure * exposureScale, ToneMappingEnabled,
            MicroBumpStrength, VignetteIntensity, DangerPulse, CloudCoverage,
            BloomIntensity, BloomThreshold, ambientOcclusionStrength ?? AmbientOcclusionStrength,
            ambientOcclusionRadius ?? AmbientOcclusionRadius);

    /// <summary>
    /// Returns a copy with the sky palette replaced: the horizon and zenith colours, the sky ambient, and the height-fog
    /// density scaled by <paramref name="heightFogScale"/>. Used to give the night its own colours.
    /// </summary>
    public ViewportAtmosphere WithSkyPalette(Vector3 horizon, Vector3 zenith, Vector3 skyAmbient, float heightFogScale) =>
        new(horizon, zenith, FogStart, FogEnd, skyAmbient, GroundAmbientColor,
            HeightFogBase, HeightFogDensity * heightFogScale, SunGlowIntensity, Exposure, ToneMappingEnabled,
            MicroBumpStrength, VignetteIntensity, DangerPulse, CloudCoverage,
            BloomIntensity, BloomThreshold, AmbientOcclusionStrength, AmbientOcclusionRadius);

    /// <summary>Returns a copy with the ground ambient (the light the ground sends back up) replaced.</summary>
    public ViewportAtmosphere WithGroundAmbient(Vector3 groundAmbient) =>
        new(HorizonColor, ZenithColor, FogStart, FogEnd, SkyAmbientColor, groundAmbient,
            HeightFogBase, HeightFogDensity, SunGlowIntensity, Exposure, ToneMappingEnabled,
            MicroBumpStrength, VignetteIntensity, DangerPulse, CloudCoverage,
            BloomIntensity, BloomThreshold, AmbientOcclusionStrength, AmbientOcclusionRadius);

    /// <summary>Returns a copy of this atmosphere with updated radial fog start and end distances.</summary>
    public ViewportAtmosphere WithFogRange(float fogStart, float fogEnd) =>
        new(HorizonColor, ZenithColor, fogStart, fogEnd, SkyAmbientColor, GroundAmbientColor,
            HeightFogBase, HeightFogDensity, SunGlowIntensity, Exposure, ToneMappingEnabled,
            MicroBumpStrength, VignetteIntensity, DangerPulse, CloudCoverage,
            BloomIntensity, BloomThreshold, AmbientOcclusionStrength, AmbientOcclusionRadius);

    private static void ValidateColor(Vector3 color, string parameterName)
    {
        if (!(color.X is >= 0f and <= 1f && color.Y is >= 0f and <= 1f && color.Z is >= 0f and <= 1f))
            throw new ArgumentOutOfRangeException(parameterName, "Linear color components must be between zero and one.");
    }
}

/// <summary>
/// Bundled directional light and atmosphere presets for different times of day.
/// </summary>
public readonly record struct EnvironmentLightingPreset(string Name, DirectionalLight Light, ViewportAtmosphere Atmosphere)
{
    /// <summary>Warm golden-hour sun with long shadows, amber horizon scattering and cool slate-blue sky/ground ambient.</summary>
    public static EnvironmentLightingPreset GoldenHour { get; } = new(
        "Golden Hour",
        new DirectionalLight(
            Vector3.Normalize(new Vector3(-0.62f, 0.44f, 0.65f)),
            new Vector3(1.00f, 0.76f, 0.48f),
            1.35f),
        new ViewportAtmosphere(
            horizonColor: new Vector3(0.42f, 0.30f, 0.22f),
            zenithColor: new Vector3(0.09f, 0.16f, 0.28f),
            fogStart: 12f,
            fogEnd: 36f,
            skyAmbientColor: new Vector3(0.28f, 0.32f, 0.40f),
            groundAmbientColor: new Vector3(0.16f, 0.13f, 0.10f),
            heightFogBase: -0.6f,
            heightFogDensity: 0.22f,
            sunGlowIntensity: 0.48f,
            exposure: 1.12f,
            toneMappingEnabled: true,
            vignetteIntensity: 0.14f,
            cloudCoverage: 0.45f,
            bloomIntensity: 0.40f,
            bloomThreshold: 0.88f,
            ambientOcclusionStrength: 0.65f,
            ambientOcclusionRadius: 0.85f));

    /// <summary>High daylight sun with crisp contrast, warm dry-earth bounce and light distant haze.</summary>
    public static EnvironmentLightingPreset DaylightScavenge { get; } = new(
        "Daylight",
        new DirectionalLight(
            Vector3.Normalize(new Vector3(-0.45f, 0.82f, 0.36f)),
            new Vector3(1.00f, 0.96f, 0.90f),
            1.18f),
        new ViewportAtmosphere(
            horizonColor: new Vector3(0.32f, 0.39f, 0.44f),
            zenithColor: new Vector3(0.09f, 0.18f, 0.32f),
            fogStart: 14f,
            fogEnd: 40f,
            skyAmbientColor: new Vector3(0.26f, 0.30f, 0.36f),
            groundAmbientColor: new Vector3(0.18f, 0.16f, 0.13f),
            heightFogBase: -0.9f,
            heightFogDensity: 0.12f,
            sunGlowIntensity: 0.25f,
            exposure: 1.05f,
            toneMappingEnabled: true,
            vignetteIntensity: 0.10f,
            cloudCoverage: 0.35f,
            bloomIntensity: 0.16f,
            bloomThreshold: 1.15f,
            ambientOcclusionStrength: 0.58f,
            ambientOcclusionRadius: 0.85f));

    /// <summary>Cold overcast dread with dense low-lying ground mist in trenches and muted directional light.</summary>
    public static EnvironmentLightingPreset OvercastDread { get; } = new(
        "Overcast",
        new DirectionalLight(
            Vector3.Normalize(new Vector3(-0.45f, 0.82f, 0.36f)),
            new Vector3(0.84f, 0.88f, 0.92f),
            0.95f),
        new ViewportAtmosphere(
            horizonColor: new Vector3(0.24f, 0.31f, 0.34f),
            zenithColor: new Vector3(0.085f, 0.15f, 0.22f),
            fogStart: 11f,
            fogEnd: 34f,
            skyAmbientColor: new Vector3(0.22f, 0.26f, 0.30f),
            groundAmbientColor: new Vector3(0.11f, 0.13f, 0.12f),
            heightFogBase: -0.4f,
            heightFogDensity: 0.35f,
            sunGlowIntensity: 0.12f,
            exposure: 1.0f,
            toneMappingEnabled: true,
            vignetteIntensity: 0.18f,
            cloudCoverage: 0.85f,
            bloomIntensity: 0.18f,
            bloomThreshold: 1.00f,
            ambientOcclusionStrength: 0.72f,
            ambientOcclusionRadius: 0.90f));

    /// <summary>Deep blue-black night moonlit gloom where danger and glowing outpost beacons stand out.</summary>
    public static EnvironmentLightingPreset NightGloom { get; } = new(
        "Night",
        new DirectionalLight(
            Vector3.Normalize(new Vector3(0.38f, 0.72f, -0.58f)),
            new Vector3(0.42f, 0.56f, 0.78f),
            0.48f),
        new ViewportAtmosphere(
            horizonColor: new Vector3(0.045f, 0.068f, 0.105f),
            zenithColor: new Vector3(0.012f, 0.020f, 0.042f),
            fogStart: 8.5f,
            fogEnd: 26f,
            skyAmbientColor: new Vector3(0.075f, 0.110f, 0.165f),
            groundAmbientColor: new Vector3(0.030f, 0.038f, 0.050f),
            heightFogBase: -0.3f,
            heightFogDensity: 0.42f,
            sunGlowIntensity: 0.18f,
            exposure: 1.15f,
            toneMappingEnabled: true,
            vignetteIntensity: 0.26f,
            cloudCoverage: 0.25f,
            bloomIntensity: 0.34f,
            bloomThreshold: 0.80f,
            ambientOcclusionStrength: 0.68f,
            ambientOcclusionRadius: 0.85f));

    /// <summary>
    /// Smoothly blends between two environment lighting presets using perceptual Oklab color interpolation and
    /// shortest-arc light direction blending.
    /// </summary>
    public static EnvironmentLightingPreset Lerp(EnvironmentLightingPreset from, EnvironmentLightingPreset to, float t, string name = "Blended")
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(t);
        var alpha = Math.Clamp(t, 0f, 1f);
        var lightDir = Vector3.Lerp(from.Light.DirectionToLight, to.Light.DirectionToLight, alpha);
        if (lightDir.LengthSquared() < 1e-6f)
            lightDir = to.Light.DirectionToLight;
        var lightColor = LinearColor.LerpOklab(new LinearColor(from.Light.Color), new LinearColor(to.Light.Color), alpha).ToVector3();
        var light = new DirectionalLight(lightDir, lightColor, float.Lerp(from.Light.Intensity, to.Light.Intensity, alpha));

        var a = from.Atmosphere;
        var b = to.Atmosphere;
        var atmosphere = new ViewportAtmosphere(
            horizonColor: LinearColor.LerpOklab(new LinearColor(a.HorizonColor), new LinearColor(b.HorizonColor), alpha).Clamp01().ToVector3(),
            zenithColor: LinearColor.LerpOklab(new LinearColor(a.ZenithColor), new LinearColor(b.ZenithColor), alpha).Clamp01().ToVector3(),
            fogStart: float.Lerp(a.FogStart, b.FogStart, alpha),
            fogEnd: float.Lerp(a.FogEnd, b.FogEnd, alpha),
            skyAmbientColor: LinearColor.LerpOklab(new LinearColor(a.SkyAmbientColor), new LinearColor(b.SkyAmbientColor), alpha).Clamp01().ToVector3(),
            groundAmbientColor: LinearColor.LerpOklab(new LinearColor(a.GroundAmbientColor), new LinearColor(b.GroundAmbientColor), alpha).Clamp01().ToVector3(),
            heightFogBase: float.Lerp(a.HeightFogBase, b.HeightFogBase, alpha),
            heightFogDensity: float.Lerp(a.HeightFogDensity, b.HeightFogDensity, alpha),
            sunGlowIntensity: float.Lerp(a.SunGlowIntensity, b.SunGlowIntensity, alpha),
            exposure: float.Lerp(a.Exposure, b.Exposure, alpha),
            toneMappingEnabled: alpha < 0.5f ? a.ToneMappingEnabled : b.ToneMappingEnabled,
            microBumpStrength: float.Lerp(a.MicroBumpStrength, b.MicroBumpStrength, alpha),
            vignetteIntensity: float.Lerp(a.VignetteIntensity, b.VignetteIntensity, alpha),
            dangerPulse: float.Lerp(a.DangerPulse, b.DangerPulse, alpha),
            cloudCoverage: float.Lerp(a.CloudCoverage, b.CloudCoverage, alpha),
            bloomIntensity: float.Lerp(a.BloomIntensity, b.BloomIntensity, alpha),
            bloomThreshold: float.Lerp(a.BloomThreshold, b.BloomThreshold, alpha),
            ambientOcclusionStrength: float.Lerp(a.AmbientOcclusionStrength, b.AmbientOcclusionStrength, alpha),
            ambientOcclusionRadius: float.Lerp(a.AmbientOcclusionRadius, b.AmbientOcclusionRadius, alpha));
        return new EnvironmentLightingPreset(name, light, atmosphere);
    }
}

/// <summary>A mesh pose with positive scale applied before rotation and translation.</summary>
public readonly record struct ViewportMeshInstance(Vector3 Position, Quaternion Orientation, Vector3 Scale)
{
    /// <summary>Optional shared distance test applied before color and shadow submission.</summary>
    public MeshDistanceSelector? DistanceGroup { get; init; }

    /// <summary>Linear RGB multiplier for the mesh material, with components from zero to one.</summary>
    public Vector3 Tint { get; init; } = Vector3.One;

    /// <summary>Optional mesh-local dent evaluated by the instanced renderer.</summary>
    public MeshDent Dent { get; init; }

    /// <summary>Optional 1-based slot index (1..64) into the GPU 24-node volumetric deformation lattice SSBO.</summary>
    public byte DeformationLatticeSlot { get; init; }

    /// <summary>Six four-bit surface levels. Low to high are front, rear, left, right, top and bottom.</summary>
    public uint SurfaceDust { get; init; }

    /// <inheritdoc cref="SurfaceDust"/>
    public uint SurfaceStains { get; init; }

    /// <summary>Whether the renderer records draws for this instance.</summary>
    public bool Visible { get; init; } = true;

    /// <summary>Optional camera distance range for color draws and shadow casters.</summary>
    public MeshDistanceRange DrawDistance { get; init; }

    /// <summary>
    /// Instance opacity from zero to one: <c>1</c> renders normally, <c>0</c> skips the color pass while still casting
    /// directional shadows, and values in <c>(0, 1)</c> dissolve via screen-door dithering.
    /// </summary>
    public float Opacity { get; init; } = 1f;

    /// <summary>Whether the renderer includes this instance in directional shadow passes. Defaults to <c>true</c>.</summary>
    public bool CastsShadow { get; init; } = true;

    /// <summary>
    /// Optional packed flipbook atlas frame state (0 = disabled). Produced by <see cref="ParticleFlipbookConfig.PackFrame"/>
    /// and consumed by the instanced viewport shader when no <see cref="Dent"/> is active.
    /// </summary>
    public uint FlipbookFrame { get; init; }
}

/// <summary>Primary directional light parameters in linear RGB and world/scene space.</summary>
public readonly record struct DirectionalLight
{
    /// <summary>Default daylight direction and neutral intensity matching Smoke's baseline lighting.</summary>
    public static DirectionalLight Default { get; } = new(
        Vector3.Normalize(new Vector3(-0.45f, 0.82f, 0.36f)),
        Vector3.One,
        1f);

    public DirectionalLight(Vector3 directionToLight, Vector3 color, float intensity = 1f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(directionToLight);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(color);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(intensity);

        DirectionToLight = Vector3.Normalize(directionToLight);
        Color = color;
        Intensity = intensity;
    }

    public Vector3 DirectionToLight { get; }
    public Vector3 Color { get; }
    public float Intensity { get; }
}

/// <summary>Angular beam shape evaluated for local spot lights.</summary>
public enum LocalLightBeamProfile : byte
{
    Circular = 0,
    Elliptical = 1,
    AutomotiveLowBeam = 2
}

/// <summary>Portable point or spot light in linear RGB and world-space coordinates.</summary>
public readonly record struct LocalLight
{
    private LocalLight(Vector3 position, Vector3 color, float intensity, float range,
        Vector3 direction, float innerCosine, float outerCosine, bool castsShadow)
    {
        Position = position;
        Color = color;
        Intensity = intensity;
        Range = range;
        Direction = direction;
        InnerCosine = innerCosine;
        OuterCosine = outerCosine;
        CastsShadow = castsShadow;
    }

    public Vector3 Position { get; }
    public Vector3 Color { get; }
    public float Intensity { get; }
    public float Range { get; }
    /// <summary>Normalized spot cone axis in world space, or <see cref="Vector3.Zero"/> for omnidirectional point lights.</summary>
    public Vector3 Direction { get; }
    public float InnerCosine { get; }
    /// <summary>Cosine of the outer spot cone half-angle, or <c>-1</c> for omnidirectional point lights.</summary>
    public float OuterCosine { get; }
    /// <summary>Whether this local light requests a dedicated shadow map layer (supported for priority spot lights).</summary>
    public bool CastsShadow { get; }
    /// <summary>
    /// Near plane of the spot shadow in metres, or 0 for the default. Occluders closer to the lamp than this cast no shadow:
    /// a lamp carried on the body passes its carrier's arms and weapon.
    /// </summary>
    public float ShadowNearMeters { get; private init; }
    /// <summary>Local beam profile (<see cref="LocalLightBeamProfile.Circular"/> for point and legacy spot lights).</summary>
    public LocalLightBeamProfile BeamProfile { get; private init; }
    /// <summary>Normalized reference up axis for elliptical spotlights (orthogonalized against <see cref="Direction"/>).</summary>
    public Vector3 UpAxis { get; private init; }
    /// <summary>Horizontal inner cone tangent for elliptical spotlights (0 for circular lights).</summary>
    public float InnerHorizontalTangent { get; private init; }
    /// <summary>Horizontal outer cone tangent for elliptical spotlights (0 for circular lights).</summary>
    public float OuterHorizontalTangent { get; private init; }
    /// <summary>Vertical inner cone tangent for elliptical spotlights (0 for circular lights).</summary>
    public float InnerVerticalTangent { get; private init; }
    /// <summary>Vertical outer cone tangent for elliptical spotlights (0 for circular lights).</summary>
    public float OuterVerticalTangent { get; private init; }

    /// <summary>Creates an omnidirectional point light with smooth distance attenuation up to <paramref name="range"/>.</summary>
    public static LocalLight Point(Vector3 position, Vector3 color, float intensity, float range)
    {
        ValidateCommon(position, color, intensity, range);
        return new LocalLight(position, color, intensity, range, Vector3.Zero, 1f, -1f, false);
    }

    /// <summary>Creates a directional spot light with inner and outer cone falloff angles in radians.</summary>
    public static LocalLight Spot(Vector3 position, Vector3 direction, Vector3 color, float intensity, float range,
        float innerConeRadians, float outerConeRadians, bool castsShadow = false, float shadowNearMeters = 0f)
    {
        ValidateCommon(position, color, intensity, range);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(direction);
        if (!float.IsFinite(innerConeRadians) || innerConeRadians <= 0f || innerConeRadians >= MathF.PI)
            throw new ArgumentOutOfRangeException(nameof(innerConeRadians), "Inner cone angle must lie in (0, pi).");
        if (!float.IsFinite(outerConeRadians) || outerConeRadians < innerConeRadians || outerConeRadians >= MathF.PI)
            throw new ArgumentOutOfRangeException(nameof(outerConeRadians), "Outer cone angle must lie in [innerConeRadians, pi).");
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(shadowNearMeters);

        return new LocalLight(position, color, intensity, range, Vector3.Normalize(direction),
            MathF.Cos(innerConeRadians), MathF.Cos(outerConeRadians), castsShadow) { ShadowNearMeters = shadowNearMeters };
    }

    /// <summary>
    /// Creates an oriented elliptical spot light with independent horizontal and vertical half-angle cones.
    /// When <paramref name="beamProfile"/> is <see cref="LocalLightBeamProfile.AutomotiveLowBeam"/>, applies a smooth
    /// horizon cutoff above the optical axis to concentrate energy on the road ahead.
    /// </summary>
    public static LocalLight EllipticalSpot(
        Vector3 position,
        Vector3 direction,
        Vector3 upAxis,
        Vector3 color,
        float intensity,
        float range,
        float innerHorizontalRadians,
        float outerHorizontalRadians,
        float innerVerticalRadians,
        float outerVerticalRadians,
        LocalLightBeamProfile beamProfile = LocalLightBeamProfile.Elliptical,
        bool castsShadow = false,
        float shadowNearMeters = 0f)
    {
        ValidateCommon(position, color, intensity, range);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(direction);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(upAxis);
        if (beamProfile == LocalLightBeamProfile.Circular)
            throw new ArgumentOutOfRangeException(nameof(beamProfile), "Use Spot for circular beam profiles.");
        const float maxHalfAngle = 1.45f; // ~83 deg half-angle keeps tan finite and positive
        if (!float.IsFinite(innerHorizontalRadians) || innerHorizontalRadians <= 0f || innerHorizontalRadians >= maxHalfAngle)
            throw new ArgumentOutOfRangeException(nameof(innerHorizontalRadians), "Horizontal inner half-angle must lie in (0, 1.45).");
        if (!float.IsFinite(outerHorizontalRadians) || outerHorizontalRadians < innerHorizontalRadians || outerHorizontalRadians >= maxHalfAngle)
            throw new ArgumentOutOfRangeException(nameof(outerHorizontalRadians), "Horizontal outer half-angle must lie in [inner, 1.45).");
        if (!float.IsFinite(innerVerticalRadians) || innerVerticalRadians <= 0f || innerVerticalRadians >= maxHalfAngle)
            throw new ArgumentOutOfRangeException(nameof(innerVerticalRadians), "Vertical inner half-angle must lie in (0, 1.45).");
        if (!float.IsFinite(outerVerticalRadians) || outerVerticalRadians < innerVerticalRadians || outerVerticalRadians >= maxHalfAngle)
            throw new ArgumentOutOfRangeException(nameof(outerVerticalRadians), "Vertical outer half-angle must lie in [inner, 1.45).");
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(shadowNearMeters);

        var forward = Vector3.Normalize(direction);
        var upNorm = Vector3.Normalize(upAxis);
        var right = Vector3.Cross(forward, upNorm);
        if (right.LengthSquared() < 1e-6f)
        {
            var fallbackUp = MathF.Abs(Vector3.Dot(forward, Vector3.UnitY)) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
            right = Vector3.Cross(forward, fallbackUp);
        }
        var orthoUp = Vector3.Normalize(Vector3.Cross(Vector3.Normalize(right), forward));
        var boundingOuter = MathF.Max(outerHorizontalRadians, outerVerticalRadians);
        var boundingInner = MathF.Min(innerHorizontalRadians, innerVerticalRadians);

        return new LocalLight(position, color, intensity, range, forward,
            MathF.Cos(boundingInner), MathF.Cos(boundingOuter), castsShadow)
        {
            ShadowNearMeters = shadowNearMeters,
            BeamProfile = beamProfile,
            UpAxis = orthoUp,
            InnerHorizontalTangent = MathF.Tan(innerHorizontalRadians),
            OuterHorizontalTangent = MathF.Tan(outerHorizontalRadians),
            InnerVerticalTangent = MathF.Tan(innerVerticalRadians),
            OuterVerticalTangent = MathF.Tan(outerVerticalRadians)
        };
    }

    private static void ValidateCommon(Vector3 position, Vector3 color, float intensity, float range)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(color);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(intensity);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(range);
    }
}

/// <summary>Typed handle identifying a static resident mesh batch owned by an <see cref="IViewportRenderer"/>.</summary>
public readonly record struct MeshBatchHandle(int Value)
{
    public static MeshBatchHandle Invalid => default;
    public bool IsValid => Value > 0;
}

/// <summary>Typed handle identifying a GPU-skinned mesh batch owned by an <see cref="IViewportRenderer"/>.</summary>
public readonly record struct SkinnedBatchHandle(int Value)
{
    public static SkinnedBatchHandle Invalid => default;
    public bool IsValid => Value > 0;
}

/// <summary>Renderer quality, lighting, shadow, and post-processing settings.</summary>
public interface IRenderSettings
{
    bool FrustumCullingEnabled { get; set; }
    bool OcclusionCullingEnabled { get => false; set { } }
    bool GpuInstancingEnabled { get; set; }
    bool FrontToBackSortingEnabled { get => true; set { } }
    bool DepthPrePassEnabled { get => true; set { } }
    bool AsyncPipelineCompilationEnabled { get => false; set { } }
    bool HostImageCopyEnabled { get => true; set { } }
    TextureMipStreamingSettings MipStreaming { get => default; set { } }
    bool GpuDrivenCullingEnabled { get => false; set { } }
    bool ShadowsEnabled { get; set; }
    int ShadowCascadeCount { get; set; }
    ShadowCascadeUpdatePolicy ShadowCascadePolicy { get => default; set { } }
    /// <summary>Uses reduced-resolution shadow geometry for resident streamed terrain in only the outermost directional cascade.</summary>
    bool UseCoarseDistantTerrainShadows { get => false; set { } }
    float ShadowDistance { get; set; }
    /// <summary>
    /// Angular radius in degrees of the light that casts the directional shadows: the penumbra hardens where a shadow meets its
    /// caster and widens with the distance from it. 0 keeps a fixed filter width.
    /// </summary>
    float ShadowPenumbraDegrees { get => 0f; set { } }
    int ShadowMapSize { get => 2048; set { } }
    int MsaaSampleCount { get; set; }
    int ActiveMsaaSampleCount { get; }
    bool TemporalAntiAliasingEnabled { get => true; set { } }
    bool PostProcessingEnabled { get; set; }
    bool AmbientOcclusionEnabled { get; set; }
    /// <summary>Reduces layer sampling for distant terrain splats, with a transition from 90 to 150 world metres.</summary>
    bool SimplifyDistantTerrain { get => false; set { } }
    bool CullUnexpandedGrassCards { get => false; set { } }
    ScreenSizeCullingPolicy ScreenSizeCulling { get => default; set { } }
    /// <summary>Width in metres of the dissolve at the limits of <see cref="ViewportMeshInstance.DrawDistance"/>. Zero switches at once.</summary>
    float UniversalDitherFadeMeters { get => 0f; set { } }

    /// <summary>
    /// Fraction of the output size the 3D scene renders at, clamped to [0.5, 1]; the result is upsampled to the output.
    /// Overlays and UI stay at the output size. Lower it where the display has far more pixels than the GPU can shade.
    /// </summary>
    float RenderScale { get => 1f; set { } }
    DynamicRenderScaleSettings DynamicRenderScale { get => default; set { } }
    ViewportUpscalerMode UpscalerMode { get => ViewportUpscalerMode.Fsr1; set { } }
    /// <summary>Sharpening, 0 to 1, after upscaling and after temporal anti-aliasing. <see cref="ViewportUpscalerMode.Bilinear"/> sharpens only what it upscales.</summary>
    float UpscalerSharpness { get => 0.5f; set { } }
    bool BloomEnabled { get; set; }
    /// <summary>Enables 16-bit float HDR scene rendering. False selects linear RGBA8, clips highlights and disables temporal AA because motion codes require floating-point alpha.</summary>
    bool HdrEnabled { get => true; set { } }
    /// <summary>Enables specular surface lighting. False uses diffuse lighting without environment reflections or clearcoat.</summary>
    bool SpecularLightingEnabled { get => true; set { } }
    bool VSyncEnabled { get => true; set { } }
    float BackdropBlur { get => 0f; set { } }
    ViewportAtmosphere? Atmosphere { get; set; }
    DirectionalLight Light { get; set; }
    void SetLocalLights(ReadOnlySpan<LocalLight> lights);
    /// <summary>Colour grading after tone mapping (<see cref="ColorGrade.None"/> disables it).</summary>
    ColorGrade ColorGrade { get => ColorGrade.None; set { } }
    bool ColorGradingLut3DEnabled { get => false; set { } }
    /// <summary>Curve that brings the scene into display range; it also sets the space <see cref="ColorGrade"/> works in.</summary>
    ToneMapper ToneMapper { get => ToneMapper.Aces; set { } }
    AutoExposureSettings AutoExposure { get => default; set { } }
    /// <summary>Diffuse sky irradiance (spherical harmonics) instead of the two-colour hemisphere ambient.</summary>
    bool SkyIrradianceEnabled { get => false; set { } }
    /// <summary>Wind over the ground for foliage that carries a wind weight: any-length direction and 0-1 strength.</summary>
    Vector2 WindDirection { get => Vector2.UnitX; set { } }
    /// <summary>Optional displacement of tagged surface vertices and lighting of the bed.</summary>
    ViewportSwell Swell { get => default; set { } }
    float WindStrength { get => 0f; set { } }
    /// <summary>Cloud shadows on the ground: strength 0-1 and the drift of the cloud field in metres.</summary>
    float CloudShadowStrength { get => 0f; set { } }
    Vector2 CloudShadowDrift { get => Vector2.Zero; set { } }
    ViewportRainCloud RainCloud { get => default; set { } }
    void SetRainCells(ReadOnlySpan<Vector4> cells, float cloudBaseAltitudeMeters = 360f, float hazeLuminance = 0.2f) { }
    /// <summary>Covers the terrain with GPU-placed grass, or removes it with null. False when the renderer cannot draw it.</summary>
    bool SetGrassField(GrassFieldDescription? field) => false;
    /// <summary>Spheres (xyz centre, w radius) that push the grass aside, up to <see cref="GrassFieldDescription.MaxInteractors"/>.</summary>
    void SetGrassInteractors(ReadOnlySpan<Vector4> spheres) { }
    /// <summary>Configures or clears the optional compute-backed GPU particle simulation pass.</summary>
    bool SetGpuParticleSystem(GpuParticleSystemDescription? description) => false;
    /// <summary>Queues an immediate burst of particles for the active GPU particle simulation pass.</summary>
    void EmitGpuParticleBurst(in GpuParticleBurst burst) { }
    /// <summary>Advances the active GPU particle simulation by <paramref name="deltaSeconds"/> on the next rendered frame.</summary>
    void StepGpuParticles(float deltaSeconds) { }
    /// <summary>How wet exposed surfaces are; see <see cref="ViewportSurfaceWetness"/>.</summary>
    ViewportSurfaceWetness SurfaceWetness { get => default; set { } }
    /// <summary>
    /// Sets a square height map around the given centre using <see cref="RainOcclusionLayout"/>.
    /// Each side must satisfy <see cref="RainOcclusionLayout.IsValidResolution"/>. An empty span clears the map.
    /// </summary>
    void SetRainOcclusion(ReadOnlySpan<float> heights, Vector3 center) { }
    /// <summary>
    /// Sets the ripples and foam drawn on water surfaces, <see cref="WaterRippleLayout.CellCount"/> cells laid out as
    /// <see cref="WaterRippleLayout"/> describes, with the window's low corner at the given world XZ. An empty span clears them.
    /// </summary>
    void SetWaterRipples(ReadOnlySpan<uint> cells, Vector2 origin) { }
    /// <summary>
    /// Share of the sky's diffuse and reflected light left on a surface under full cover in the rain occlusion map, 0 to 1. A
    /// covered surface near open cells, such as a doorway or a porch, gets more. 1 lights covered surfaces like open ones.
    /// </summary>
    float CoveredSkyLight { get => 1f; set { } }
    /// <summary>
    /// Smooth surfaces such as puddles, water, glass and car paint reflect what stands on screen, traced against last frame's
    /// resolved colour and depth. Needs temporal anti-aliasing; elsewhere the environment map alone is reflected.
    /// </summary>
    bool ScreenSpaceReflectionsEnabled { get => false; set { } }
    /// <summary>
    /// How long the shutter stays open for motion blur, in seconds; 0 turns it off. The blur follows the camera and moving objects
    /// and is the same length at any frame rate. Needs temporal anti-aliasing and <see cref="ActiveMsaaSampleCount"/> 1, because
    /// the motion of each object does not survive a multisample resolve.
    /// </summary>
    float MotionBlurSeconds { get => 0f; set { } }
    /// <summary>
    /// Optional camera and per-object motion blur configuration (disabled by default). Provides shutter duration,
    /// intensity scaling, maximum velocity clamp, and sample count control.
    /// </summary>
    MotionBlurSettings MotionBlur { get => default; set { } }
    /// <summary>
    /// Optional depth-of-field post-processing settings (disabled by default). Computes a depth-based Circle of Confusion
    /// and gathers out-of-focus foreground and background regions before bloom and tone mapping.
    /// </summary>
    DepthOfFieldSettings DepthOfField { get => default; set { } }
    /// <summary>
    /// Thin haze between the camera and <see cref="ViewportAtmosphere.FogStart"/>, as optical depth at
    /// <see cref="ViewportAtmosphere.FogEnd"/>. It separates near, middle and far ground; 0, the default, leaves the air clear
    /// until the fog starts.
    /// </summary>
    float AerialHaze { get => 0f; set { } }
    /// <summary>
    /// Height in metres between the deepest and the highest point of the terrain splat layers, read from the alpha of their albedo
    /// array. Near the camera the ground gets parallax and shades itself; 0, the default, draws it flat.
    /// </summary>
    float TerrainReliefMeters { get => 0f; set { } }
}

/// <summary>Camera and 3D static/skinned mesh batch submission contract.</summary>
public interface ISceneRenderQueue
{
    public const int MaxDeformationLatticeSlots = 64;

    void SetDeformationLattice(int slot, in MeshDeformationLattice lattice) { }
    void ClearDeformationLattice(int slot) { }
    void SetBatchPreview(string name, Vector3 boundsMin, Vector3 boundsMax) { }
    /// <summary>
    /// Updates the world bounds given to <see cref="SetBatchPreview"/> after the scene grew. Directional shadows cover what lies inside them.
    /// </summary>
    void SetSceneBounds(Vector3 boundsMin, Vector3 boundsMax) { }
    void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default);
    void SetOccluders(ReadOnlySpan<OccluderBox> occluders) { }
    void SetReflectionProbes(ReadOnlySpan<ReflectionProbe> probes) { }
    void SetLightProbeVolume(LightProbeVolume? volume) { }
    void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax);
    void SetMeshInstance(int index, ViewportMeshInstance instance);
    void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance);
    void SetCamera(in Camera3D camera);
    void ClearCustomCamera();

    MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
        ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default);
    MeshBatchHandle AddMeshBatchSharedMaterials(MeshBatchHandle sourceBatch, MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses) =>
        AddMeshBatch(mesh, poses);
    /// <summary>Assigns or clears alternate static geometry used only by the outermost directional shadow cascade.</summary>
    bool SetDistantShadowMesh(MeshBatchHandle batch, MeshData? mesh) => false;
    void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance);
    /// <summary>Updates bind-space morph target weights for a mesh batch created from a mesh with morph targets.</summary>
    void SetMeshBatchMorphWeights(MeshBatchHandle batch, ReadOnlySpan<float> weights) { }
    /// <summary>Sets the optional draw range for a grass card batch's color-only instances.</summary>
    void SetGrassCardCullRange(MeshBatchHandle batch, MeshDistanceRange range) { }
    /// <summary>
    /// Replaces every pose of a batch, keeping its mesh, textures and GPU buffers (any length, empty included). Returns false
    /// when the renderer cannot do it in place; the caller then removes and adds the batch again.
    /// </summary>
    bool ReplaceMeshBatchInstances(MeshBatchHandle batch, ReadOnlySpan<ViewportMeshInstance> poses) => false;
    bool RemoveMeshBatch(MeshBatchHandle batch);

    SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax,
        ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default);
    SkinnedBatchHandle AddSkinnedMeshBatchSharedMaterials(SkinnedBatchHandle sourceBatch, SkinnedMeshData mesh,
        ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax) =>
        AddSkinnedMeshBatch(mesh, poses, boundsMin, boundsMax);
    void SetSkinnedMeshPalettes(SkinnedBatchHandle batch, ReadOnlySpan<Matrix4x4> palettes);
    /// <summary>Updates bind-space morph target weights for a skinned mesh batch created from a mesh with morph targets.</summary>
    void SetSkinnedMeshMorphWeights(SkinnedBatchHandle batch, ReadOnlySpan<float> weights) { }
    void SetSkinnedMeshInstance(SkinnedBatchHandle batch, int index, ViewportMeshInstance instance);
    /// <summary>
    /// Replaces every pose and the bounds of a skinned batch, keeping its mesh and textures. Palettes of existing poses stay, and new ones
    /// start at identity. Returns false when the renderer cannot do it in place; the caller then removes and adds the batch again.
    /// </summary>
    bool ReplaceSkinnedMeshBatchInstances(SkinnedBatchHandle batch, ReadOnlySpan<ViewportMeshInstance> poses,
        Vector3 boundsMin, Vector3 boundsMax) => false;
    bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batch);
    void SetDebugDrawList(DebugDrawList? debugDrawList) { }
}

/// <summary>2D and world-space 3D MSDF UI and overlay submission contract.</summary>
public interface IUIRenderer
{
    void SetOverlayRectangles(ReadOnlyMemory<ViewportOverlayRectangle> rectangles) { }
    void SetUIFontAtlases(MsdfFontAtlasSet atlases);
    void SetUIImage(RgbaTextureImage? image) { }
    void SetUISpriteAtlas(RgbaTextureImage? image) { }
    void SetUIDrawList(UIDrawList? drawList);
    /// <summary>Submits world-space 3D UI surfaces rendered into the HDR scene pass. Pass an empty span to clear.</summary>
    void SetWorldSpaceUISurfaces(ReadOnlySpan<WorldSpaceUISurface> surfaces) { }
}

/// <summary>Snapshot of the current opt-in frame readback state reported by an <see cref="IFrameCapture"/> backend.</summary>
public readonly record struct FrameReadbackState(
    bool IsSupported,
    bool IsEnabled,
    bool IsRequestPending,
    bool HasSubmittedCapture,
    bool IsCaptureReady,
    ulong CapturedPresentedFrame,
    uint CapturedWidth,
    uint CapturedHeight,
    TextureColorSpace CapturedColorSpace = TextureColorSpace.Srgb);

/// <summary>Frame readback and screenshot capture contract.</summary>
public interface IFrameCapture
{
    bool FrameReadbackSupported => false;
    bool FrameReadbackEnabled { get => false; set { } }
    FrameReadbackState GetFrameReadbackState() => default;
    void RequestFrameReadback() { }
    bool TryReadCapturedFrame(out RgbaTextureImage image, TimeSpan timeout = default)
    {
        image = default;
        return false;
    }
    void SaveScreenshot(string filePath) { }
}

/// <summary>Graphics-API-agnostic viewport renderer contract shared by runtime applications, demos, and tools.</summary>
public interface IViewportRenderer : IRenderSettings, ISceneRenderQueue, IUIRenderer, IFrameCapture, IMaterialShaderRegistry, IDisposable
{
    /// <summary>The name of the graphics device.</summary>
    string DeviceName { get; }
    /// <summary>Resolve the rendering adapter on the renderer thread, even before the first frame.</summary>
    GraphicsDeviceInfo? GetSelectedDevice() => null;
    /// <summary>The name that the backend gives to the format of the window surface, for reports. Null until the surface exists.</summary>
    string? SurfaceFormat => null;
    /// <summary>The width of the render output in pixels.</summary>
    uint Width { get; }
    /// <summary>The height of the render output in pixels.</summary>
    uint Height { get; }
    /// <summary>The number of frames presented, not counting loading frames.</summary>
    ulong PresentedFrameCount { get; }
    /// <summary>The name of the current mesh or batch preview, for diagnostics.</summary>
    string MeshName { get; }

    /// <summary>True while the first scene is still uploading behind a loading screen; the host skips application updates.</summary>
    bool IsLoadingScene => false;
    /// <summary>0 to 1 progress of the first-scene upload.</summary>
    float SceneLoadingProgress => 1f;

    /// <summary>Keeps the loading screen active while the application prepares CPU-side scene data before registering GPU batches.</summary>
    void SetExternalSceneLoading(bool active, float progress = 0f) { }

    /// <summary>Renders and presents one frame for a drawable size in pixels. The runtime calls this. Games submit their work in Game.Draw.</summary>
    /// <exception cref="GraphicsDeviceLostException">The device is gone. The renderer can only be disposed.</exception>
    void RenderFrame(uint width, uint height);
}

/// <summary>Optional renderer-thread grouping of mesh additions. End before drawing, replacing or retiring any mesh.</summary>
public interface IMeshUploadBatch
{
    void BeginMeshUploads();
    /// <summary>Completes all uploads in the group. Call in a finally block even when an addition fails.</summary>
    void EndMeshUploads();
}

/// <summary>Optional hot-reload capability for reloading compiled SPIR-V shaders from disk at runtime.</summary>
public interface IViewportShaderHotReload
{
    /// <summary>Default disk directory containing compiled SPIR-V files during development, if present.</summary>
    string? DefaultShaderDirectory => null;
    /// <summary>Reloads graphics and compute pipelines using SPIR-V files in <paramref name="shaderDirectory"/> where present.</summary>
    bool ReloadShaders(string shaderDirectory);
}
