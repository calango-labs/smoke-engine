using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.UI;

/// <summary>
/// Headless, allocation-free per-frame controller for a 3D diegetic UI quad in world space.
/// Owns or wraps a <see cref="UIDrawList"/> and bridges <see cref="UICanvas"/> / <see cref="UIScreen"/>
/// drawing and 3D raycast hit testing with <see cref="WorldSpaceUISurface"/> submission.
/// </summary>
public sealed class WorldSpaceUIQuad
{
    private Vector3 _position;
    private Quaternion _orientation;
    private float _widthMeters;
    private float _heightMeters;
    private float _pixelWidth;
    private float _pixelHeight;
    private float _emissiveIntensity;

    public WorldSpaceUIQuad(
        Vector3 position,
        Quaternion orientation,
        float widthMeters,
        float heightMeters,
        float pixelWidth,
        float pixelHeight,
        UIDrawList? drawList = null,
        int maxGlyphs = 1024,
        int maxPanels = 128,
        int scratchCapacity = 128,
        bool depthTestEnabled = true,
        WorldSpaceUIBillboardMode billboardMode = WorldSpaceUIBillboardMode.None,
        bool doubleSided = true,
        float emissiveIntensity = 1f)
    {
        Position = position;
        Orientation = orientation;
        WidthMeters = widthMeters;
        HeightMeters = heightMeters;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        DepthTestEnabled = depthTestEnabled;
        BillboardMode = billboardMode;
        DoubleSided = doubleSided;
        EmissiveIntensity = emissiveIntensity;
        DrawList = drawList ?? new UIDrawList(maxGlyphs, maxPanels, scratchCapacity);
    }

    public UIDrawList DrawList { get; }

    public Vector3 Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotFinite(value);
            _position = value;
        }
    }

    public Quaternion Orientation
    {
        get => _orientation;
        set
        {
            var lenSq = value.LengthSquared();
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) ||
                !float.IsFinite(value.Z) || !float.IsFinite(value.W) ||
                !float.IsFinite(lenSq) || lenSq <= 1e-12f)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Orientation quaternion must be finite and non-zero.");
            }
            _orientation = Quaternion.Normalize(value);
        }
    }

    public float WidthMeters
    {
        get => _widthMeters;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(value);
            _widthMeters = value;
        }
    }

    public float HeightMeters
    {
        get => _heightMeters;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(value);
            _heightMeters = value;
        }
    }

    public float PixelWidth
    {
        get => _pixelWidth;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(value);
            _pixelWidth = value;
        }
    }

    public float PixelHeight
    {
        get => _pixelHeight;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(value);
            _pixelHeight = value;
        }
    }

    public bool DepthTestEnabled { get; set; }
    public WorldSpaceUIBillboardMode BillboardMode { get; set; }
    public bool DoubleSided { get; set; }

    public float EmissiveIntensity
    {
        get => _emissiveIntensity;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(value);
            _emissiveIntensity = value;
        }
    }

    /// <summary>Logical pixel bounds of this surface from <c>(0, 0)</c> to <c>(PixelWidth, PixelHeight)</c>.</summary>
    public UIRect SurfaceRect => new(0f, 0f, _pixelWidth, _pixelHeight);

    /// <summary>Clears <see cref="DrawList"/> and returns a <see cref="UICanvas"/> targeting this 3D surface.</summary>
    public UICanvas BeginCanvas(MsdfFontAtlasSet fonts, UITheme? theme = null)
    {
        ArgumentNullException.ThrowIfNull(fonts);
        DrawList.Begin();
        return new UICanvas(DrawList, fonts, theme);
    }

    /// <summary>Lays out and draws a retained <see cref="UIScreen"/> into this surface's pixel bounds.</summary>
    public void DrawScreen(UIScreen screen, MsdfFontAtlasSet fonts, UITheme? theme = null)
    {
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentNullException.ThrowIfNull(fonts);
        screen.Layout(SurfaceRect);
        DrawList.Begin();
        screen.Draw(DrawList, fonts, theme);
    }

    /// <summary>Creates an immutable <see cref="WorldSpaceUISurface"/> snapshot for renderer submission.</summary>
    public WorldSpaceUISurface ToSurface() => new(
        _position,
        _orientation,
        _widthMeters,
        _heightMeters,
        _pixelWidth,
        _pixelHeight,
        DrawList,
        DepthTestEnabled,
        BillboardMode,
        DoubleSided,
        _emissiveIntensity);

    public bool TryRaycast(Ray3 ray, out WorldSpaceUIHit hit, bool includeBackFace = false) =>
        ToSurface().TryRaycast(ray, out hit, includeBackFace);

    public bool TryRaycast(Ray3 ray, Vector3 cameraEye, Vector3 cameraUp, out WorldSpaceUIHit hit, bool includeBackFace = false) =>
        ToSurface().TryRaycast(ray, cameraEye, cameraUp, out hit, includeBackFace);

    public bool TryRaycast(Ray3 ray, in Camera3D camera, out WorldSpaceUIHit hit, bool includeBackFace = false) =>
        ToSurface().TryRaycast(ray, in camera, out hit, includeBackFace);

    /// <summary>
    /// Casts a picking ray from normalized screen coordinates <c>(0, 0)</c> top-left to <c>(1, 1)</c> bottom-right
    /// through <paramref name="camera"/> and tests intersection against this world-space UI quad.
    /// </summary>
    public bool TryScreenRay(
        in Camera3D camera,
        float aspect,
        Vector2 normalizedScreenUv,
        out WorldSpaceUIHit hit,
        bool includeBackFace = false)
    {
        var ray = WorldSpaceUISurface.CreateScreenRay(in camera, aspect, normalizedScreenUv);
        return ToSurface().TryRaycast(ray, in camera, out hit, includeBackFace);
    }
}
