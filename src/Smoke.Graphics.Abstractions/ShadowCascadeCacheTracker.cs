using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Configuration for staggered cascade shadow map updates in <see cref="IRenderSettings.ShadowCascadePolicy"/>.
/// Nearest cascade (index 0) updates every frame while distant cascades update at configurable frame cadences
/// or immediately on light/camera/scene invalidations.
/// </summary>
public readonly record struct ShadowCascadeUpdatePolicy
{
    public bool StaggeredUpdatesEnabled { get; init; }
    public int FarCascadeInterval { get; init; } = 2;
    public int OutermostCascadeInterval { get; init; } = 4;
    public float MaxLightAngleDeltaDegrees { get; init; } = 0.5f;
    public float MaxCameraShiftFraction { get; init; } = 0.15f;

    public ShadowCascadeUpdatePolicy()
    {
    }

    public static ShadowCascadeUpdatePolicy Disabled => new() { StaggeredUpdatesEnabled = false };
    public static ShadowCascadeUpdatePolicy Default => new() { StaggeredUpdatesEnabled = true };

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(FarCascadeInterval, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(OutermostCascadeInterval, 1);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(MaxLightAngleDeltaDegrees);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(MaxCameraShiftFraction);
    }
}

/// <summary>
/// Allocation-free per-cascade cache tracker deciding which directional shadow cascades must re-render on a frame.
/// </summary>
public sealed class ShadowCascadeCacheTracker
{
    private readonly bool[] _valid = new bool[ShadowCascadeFitter.MaxCascades];
    private readonly Vector3[] _cachedWorldEye = new Vector3[ShadowCascadeFitter.MaxCascades];

    private ShadowCascadeUpdatePolicy _policy = ShadowCascadeUpdatePolicy.Disabled;
    private uint _frameCounter;
    private Vector3 _lastLightDirection;
    private int _lastCascadeCount;
    private float _lastShadowDistance;
    private int _lastShadowMapSize;
    private bool _lastCoarseDistantTerrain;

    public ShadowCascadeUpdatePolicy Policy => _policy;
    public uint RenderedCascadesTotal { get; private set; }
    public uint SkippedCascadesTotal { get; private set; }

    public void Configure(ShadowCascadeUpdatePolicy policy)
    {
        if (policy.StaggeredUpdatesEnabled)
            policy.Validate();
        _policy = policy;
        InvalidateAll();
        RenderedCascadesTotal = 0;
        SkippedCascadesTotal = 0;
        _frameCounter = 0;
    }

    public void InvalidateAll()
    {
        Array.Clear(_valid);
    }

    public uint BeginFrame(
        Vector3 lightDirectionToLight,
        Vector3 worldEye,
        ReadOnlySpan<float> cascadeWorldRadii,
        int cascadeCount,
        float shadowDistance,
        int shadowMapSize,
        bool coarseDistantTerrain)
    {
        var count = Math.Clamp(cascadeCount, 0, ShadowCascadeFitter.MaxCascades);
        if (count == 0)
            return 0u;

        if (!_policy.StaggeredUpdatesEnabled)
        {
            Array.Fill(_valid, true, 0, count);
            RenderedCascadesTotal += (uint)count;
            _frameCounter++;
            return (1u << count) - 1u;
        }

        var normalizedLight = lightDirectionToLight.LengthSquared() > 1e-8f
            ? Vector3.Normalize(lightDirectionToLight)
            : Vector3.UnitY;

        if (count != _lastCascadeCount ||
            MathF.Abs(shadowDistance - _lastShadowDistance) > 1e-3f ||
            shadowMapSize != _lastShadowMapSize ||
            coarseDistantTerrain != _lastCoarseDistantTerrain)
        {
            InvalidateAll();
        }
        else if (_lastLightDirection.LengthSquared() > 1e-8f)
        {
            var cosThreshold = MathF.Cos(Math.Clamp(_policy.MaxLightAngleDeltaDegrees, 0f, 180f) * (MathF.PI / 180f));
            if (Vector3.Dot(normalizedLight, _lastLightDirection) < cosThreshold)
                InvalidateAll();
        }

        _lastLightDirection = normalizedLight;
        _lastCascadeCount = count;
        _lastShadowDistance = shadowDistance;
        _lastShadowMapSize = shadowMapSize;
        _lastCoarseDistantTerrain = coarseDistantTerrain;

        var dirtyMask = 0u;
        for (var c = 0; c < count; c++)
        {
            var interval = ResolveCascadeInterval(c, count);
            var phase = c switch { 0 => 0u, 1 => 0u, 2 => 1u, _ => 3u };
            var scheduleDue = interval <= 1 || ((_frameCounter + phase) % (uint)interval) == 0u;

            var cameraMovedTooFar = false;
            if (_valid[c] && c < cascadeWorldRadii.Length && cascadeWorldRadii[c] > 0f)
            {
                var maxShift = cascadeWorldRadii[c] * _policy.MaxCameraShiftFraction;
                if (Vector3.DistanceSquared(worldEye, _cachedWorldEye[c]) > maxShift * maxShift)
                    cameraMovedTooFar = true;
            }

            if (!_valid[c] || scheduleDue || cameraMovedTooFar)
            {
                dirtyMask |= 1u << c;
                _valid[c] = true;
                _cachedWorldEye[c] = worldEye;
                RenderedCascadesTotal++;
            }
            else
            {
                SkippedCascadesTotal++;
            }
        }

        _frameCounter++;
        return dirtyMask;
    }

    private int ResolveCascadeInterval(int cascadeIndex, int cascadeCount)
    {
        if (cascadeIndex == 0)
            return 1;
        if (cascadeIndex == cascadeCount - 1 && cascadeCount >= 3)
            return Math.Max(1, _policy.OutermostCascadeInterval);
        return Math.Max(1, _policy.FarCascadeInterval);
    }
}
