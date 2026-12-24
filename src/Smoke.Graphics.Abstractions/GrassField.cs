using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Look of a GPU grass field. Colours are linear RGB.</summary>
public sealed record GrassFieldStyle
{
    public Vector3 RootColor { get; init; } = new(0.020f, 0.036f, 0.012f);
    /// <summary>Mid-blade colour in the tri-tone vertical gradient (Root → Mid → Tip). When null, blends RootColor and TipColor.</summary>
    public Vector3? MidColor { get; init; }
    public Vector3 TipColor { get; init; } = new(0.18f, 0.28f, 0.06f);
    /// <summary>Tip colour of the dry patches; the field drifts between it and <see cref="TipColor"/>.</summary>
    public Vector3 DryColor { get; init; } = new(0.30f, 0.23f, 0.085f);
    public Vector3 BlossomColor { get; init; } = new(0.62f, 0.60f, 0.50f);
    public Vector3 AccentBlossomColor { get; init; } = new(0.62f, 0.14f, 0.04f);
    public float BladeHeight { get; init; } = 0.36f;
    public float BladeWidth { get; init; } = 0.017f;
    /// <summary>Distance between blades beside the camera. It doubles with every ring.</summary>
    public float Spacing { get; init; } = 0.048f;
    /// <summary>Share 0-1 of the dry patches in the field.</summary>
    public float DryShare { get; init; } = 0.26f;
    /// <summary>Share 0-1 of flowering stems inside a flower patch.</summary>
    public float BlossomShare { get; init; } = 0.04f;
    /// <summary>Spatial clumping pull in metres that gathers blades into organic tufts.</summary>
    public float ClumpStrength { get; init; } = 0.42f;
    /// <summary>View-space edge thickening factor (0 disables; 1 matches Ghost of Tsushima / GrassFlow).</summary>
    public float ViewSpaceThicken { get; init; } = 0.85f;
    /// <summary>Normal rotation fraction of PI across the blade width for per-pixel spherical rounding (0..0.5).</summary>
    public float NormalRounding { get; init; } = 0.30f;
    /// <summary>View-dependent backlit subsurface scattering strength.</summary>
    public float Translucency { get; init; } = 0.60f;
    /// <summary>Specular sheen intensity on bent upper blades along wind waves.</summary>
    public float SpecularStrength { get; init; } = 0.38f;
    /// <summary>Blinn-Phong specular exponent for tip sheen.</summary>
    public float SpecularPower { get; init; } = 72f;
    /// <summary>Softens directional shadows near the root of each blade to avoid harsh black patches.</summary>
    public float ShadowSoftness { get; init; } = 0.30f;
    /// <summary>Root-to-tip ambient occlusion strength.</summary>
    public float AmbientOcclusion { get; init; } = 0.72f;
    /// <summary>Macro gust wave bend multiplier.</summary>
    public float WindGustStrength { get; init; } = 1.65f;
    /// <summary>High-frequency per-blade and tip flutter strength.</summary>
    public float WindFlutterStrength { get; init; } = 0.12f;
    /// <summary>Whether near-camera LOD0 blades cast directional shadows into cascade 0.</summary>
    public bool CastShadows { get; init; } = true;
    /// <summary>
    /// Rough share 0-1 of the field that opens onto bare soil with lone tussocks. The terrain under the field takes the same
    /// value (<see cref="MeshMaterial.SplatBareGround"/>), so its grass layer gives way to soil in the same places.
    /// </summary>
    public float BareGround { get; init; }

    public Vector3 EffectiveMidColor => MidColor ?? Vector3.Lerp(RootColor, TipColor, 0.48f);

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotInRange(BladeHeight, 0.05f, 3f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(BladeWidth, 0.002f, 0.15f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(Spacing, 0.03f, 0.5f);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(DryShare);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(BlossomShare);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(BareGround);
        ArgumentOutOfRangeException.ThrowIfNotInRange(ClumpStrength, 0f, 2f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(ViewSpaceThicken, 0f, 2f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(NormalRounding, 0f, 0.5f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(Translucency, 0f, 2f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(SpecularStrength, 0f, 1.5f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(SpecularPower, 4f, 256f);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(ShadowSoftness);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(AmbientOcclusion);
        ArgumentOutOfRangeException.ThrowIfNotInRange(WindGustStrength, 0f, 4f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(WindFlutterStrength, 0f, 1f);
        ValidateColor(RootColor, nameof(RootColor));
        if (MidColor is { } mid)
            ValidateColor(mid, nameof(MidColor));
        ValidateColor(TipColor, nameof(TipColor));
        ValidateColor(DryColor, nameof(DryColor));
        ValidateColor(BlossomColor, nameof(BlossomColor));
        ValidateColor(AccentBlossomColor, nameof(AccentBlossomColor));
    }

    private static void ValidateColor(Vector3 color, string name)
    {
        ArgumentOutOfRangeException.ThrowIfNotInRange(color.X, 0f, 1f, name);
        ArgumentOutOfRangeException.ThrowIfNotInRange(color.Y, 0f, 1f, name);
        ArgumentOutOfRangeException.ThrowIfNotInRange(color.Z, 0f, 1f, name);
    }
}

/// <summary>
/// Grass over a heightfield that starts at the world origin. The renderer places the blades on the GPU every frame, so its cost
/// follows the camera and not the size of the world.
/// </summary>
/// <param name="Heights">Row-major 16-bit heights, <paramref name="Width"/> by <paramref name="Depth"/>.</param>
/// <param name="Cover">Row-major grass cover, 0-255, on a square grid of <paramref name="CoverSize"/> samples.</param>
public sealed record GrassFieldDescription(
    GrassFieldStyle Style,
    ReadOnlyMemory<ushort> Heights, int Width, int Depth, Vector2 HeightStep, float MinHeight, float HeightRange,
    ReadOnlyMemory<byte> Cover, int CoverSize, float CoverStep)
{
    /// <summary>The most objects that can push the blades aside at once.</summary>
    public const int MaxInteractors = 8;

    public void Validate()
    {
        Style.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(Width, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(Depth, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(CoverSize, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(Heights.Length, Width * Depth);
        ArgumentOutOfRangeException.ThrowIfLessThan(Cover.Length, CoverSize * CoverSize);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(HeightStep.X);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(HeightStep.Y);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(CoverStep);
        ArgumentOutOfRangeException.ThrowIfNotFinite(MinHeight);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(HeightRange);
    }
}
