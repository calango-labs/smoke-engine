using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed partial class VulkanViewportRenderer
{
    private float[]? _rainOcclusion;
    private int _rainOcclusionResolution;
    private readonly int[] _rainOcclusionSlotVersions = new int[MaxFramesInFlight];
    private int _rainOcclusionVersion;
    private bool _hasRainOcclusion;
    private Vector3 _rainOcclusionCenter;
    private ViewportSurfaceWetness _surfaceWetness;

    internal bool HasRainOcclusionAllocation => _rainOcclusion is not null;

    /// <inheritdoc />
    public ViewportSurfaceWetness SurfaceWetness
    {
        get => _surfaceWetness;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value.Wetness);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Wetness, 1f);
            ArgumentOutOfRangeException.ThrowIfNegative(value.Puddles);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Puddles, 1f);
            _surfaceWetness = value;
        }
    }

    /// <inheritdoc />
    public void SetRainOcclusion(ReadOnlySpan<float> heights, Vector3 center)
    {
        if (heights.IsEmpty)
        {
            _hasRainOcclusion = false;
            return;
        }
        var resolution = RainOcclusionLayout.ResolutionForCellCount(heights.Length);
        if (resolution == 0)
            throw new ArgumentOutOfRangeException(nameof(heights), heights.Length,
                "Rain occlusion height map length must be the square of a power-of-two resolution between 16 and 1024.");
        if (_rainOcclusion is null || _rainOcclusion.Length != heights.Length)
            _rainOcclusion = new float[heights.Length];
        heights.CopyTo(_rainOcclusion);
        _rainOcclusionResolution = resolution;
        _rainOcclusionCenter = center;
        _hasRainOcclusion = true;
        _rainOcclusionVersion++;
    }

    private void CreateRainOcclusionBuffers()
    {
        // Bind a 4-byte open placeholder until a game supplies a rain occlusion map.
        for (var slot = 0; slot < MaxFramesInFlight; slot++)
        {
            _rainOcclusionRing.AcquireMappedSpan(slot, 1, out _)[0] = RainOcclusionLayout.Open;
            _rainOcclusionSlotVersions[slot] = -1;
        }
    }

    /// <inheritdoc />
    public float CoveredSkyLight
    {
        get => _coveredSkyLight;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNotNormalized(value);
            _coveredSkyLight = value;
        }
    }

    private float _coveredSkyLight = 0.85f;

    /// <summary>Copies the map into this frame's slot when it changed, and writes the wetness and sky cover uniforms.</summary>
    private void WriteSurfaceWetness(ref SceneUniforms uniforms)
    {
        var wetness = _surfaceWetness;
        if (!_hasRainOcclusion && !wetness.IsActive)
            return;
        var slot = _frameIndex;
        var resolution = _rainOcclusionResolution;
        if (_hasRainOcclusion && _rainOcclusion is { } occlusion && _rainOcclusionSlotVersions[slot] != _rainOcclusionVersion)
        {
            var cellCount = resolution * resolution;
            var dst = _rainOcclusionRing.AcquireMappedSpan(slot, cellCount, out var grew);
            if (grew)
                _shadowDescriptors.UpdateStorageBuffer(slot, 11, _rainOcclusionRing.GetBuffer(slot).Handle, _rainOcclusionRing.GetByteLength(slot));
            occlusion.AsSpan().CopyTo(dst);
            _rainOcclusionSlotVersions[slot] = _rainOcclusionVersion;
        }
        uniforms.SurfaceWetness = new Vector4(wetness.Wetness, wetness.Puddles,
            _hasRainOcclusion ? RainOcclusionLayout.CellSize : 0f, _coveredSkyLight);
        // Outside the window the map holds other cells, so the shader leaves those surfaces exposed.
        if (_hasRainOcclusion && resolution > 0)
        {
            var (originX, originZ) = RainOcclusionLayout.WindowOrigin(_rainOcclusionCenter, resolution);
            uniforms.RainOcclusion = new Vector4(originX * RainOcclusionLayout.CellSize, originZ * RainOcclusionLayout.CellSize,
                resolution * RainOcclusionLayout.CellSize, Math.Clamp(wetness.Rain, 0f, 1f));
        }
        else
        {
            uniforms.RainOcclusion = new Vector4(0f, 0f, 0f, Math.Clamp(wetness.Rain, 0f, 1f));
        }
    }
}
