using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.World;

/// <summary>Lifecycle phase of a convective rain cell.</summary>
public enum RainCellPhase : byte
{
    Inactive = 0,
    Nucleating = 1,
    Mature = 2,
    Dissipating = 3
}

/// <summary>Single drifting convective rain cell with progressive cloud condensation and radial rainfall profile.</summary>
public struct RainCell
{
    public Vector2 Center;
    public Vector2 Radii;
    public float CloudBaseAltitude;
    public RainCellPhase Phase;
    public float PhaseElapsedSeconds;
    public float PhaseDurationSeconds;
    public float CloudDensity;
    public float PeakIntensity;
    public float CurrentIntensity;
    public float ThunderCooldownSeconds;

    public readonly bool IsActive =>
        Phase != RainCellPhase.Inactive && (CloudDensity > 0.001f || CurrentIntensity > 0.001f);

    public readonly ViewportRainCloud ToViewportRainCloud()
    {
        if (!IsActive)
            return default;

        var development = Phase == RainCellPhase.Nucleating
            ? Math.Clamp(CloudDensity * 0.45f, 0f, 0.45f)
            : ScalarMath.SmoothStep(0f, 0.75f, CurrentIntensity);

        return new ViewportRainCloud(
            Center,
            Radii * float.Lerp(0.55f, 1f, development),
            CloudBaseAltitude + 100f * (1f - development),
            CurrentIntensity);
    }
}

[InlineArray(RainCellField.MaxRainCells)]
internal struct RainCellBuffer
{
    private RainCell _element0;
}

/// <summary>A lightning strike of a rain cell. <paramref name="Sequence"/> counts strikes from 1; 0 means none yet.</summary>
public readonly record struct LightningStrike(Vector3 Origin, uint Sequence);

internal struct PendingThunderStrike
{
    public Vector3 Origin;
    public float DelayRemainingSeconds;
    public float TotalDelaySeconds;
    public float DistanceMeters;
    public bool Active;
}

[InlineArray(RainCellField.MaxPendingThunder)]
internal struct PendingThunderBuffer
{
    private PendingThunderStrike _element0;
}

/// <summary>
/// Allocation-free fixed-capacity pool of up to 12 mobile convective rain cells advected by wind,
/// with 3-phase lifecycle (Nucleation -&gt; Maturation -&gt; Dissipation), radial rainfall zones, and distant thunder cues.
/// </summary>
public struct RainCellField
{
    public const int MaxRainCells = 12;
    internal const int MaxPendingThunder = 8;

    private const float CoreRadiusSquared = 0.36f;
    private const float RingRadiusSquared = 0.72f;
    private const float HazeRadiusSquared = 2.02f;
    private const float SpeedOfSoundMetersPerSecond = 343f;

    private RainCellBuffer _cells;
    private PendingThunderBuffer _pendingThunder;
    private Vector2 _anchor;
    private Vector2 _defaultRadii;
    private float _defaultAltitude;
    private Vector2 _worldMin;
    private Vector2 _worldMax;
    private uint _spawnNonce;
    private float _ambientSpawnCooldown;
    private bool _hasAnchorCellPlaced;
    private LightningStrike _latestLightning;

    public bool HasConfiguredBounds { get; private set; }

    /// <summary>The last lightning a mature cell struck. Its light is seen at once; its thunder is polled later.</summary>
    public readonly LightningStrike LatestLightning => _latestLightning;

    public readonly int ActiveCount
    {
        get
        {
            var count = 0;
            ReadOnlySpan<RainCell> cells = _cells;
            for (var i = 0; i < MaxRainCells; i++)
            {
                if (cells[i].IsActive)
                    count++;
            }
            return count;
        }
    }

    public void ConfigureBounds(
        Vector2 anchor,
        Vector2 cellRadii,
        float cloudAltitudeMeters,
        Vector2? worldMin = null,
        Vector2? worldMax = null)
    {
        _anchor = anchor;
        _defaultRadii = new Vector2(MathF.Max(10f, cellRadii.X), MathF.Max(10f, cellRadii.Y));
        _defaultAltitude = cloudAltitudeMeters;
        _worldMin = worldMin ?? Vector2.Zero;
        _worldMax = worldMax ?? new Vector2(5000f, 5000f);
        HasConfiguredBounds = true;
        _hasAnchorCellPlaced = false;
    }

    public void Clear()
    {
        Span<RainCell> cells = _cells;
        cells.Clear();
        Span<PendingThunderStrike> strikes = _pendingThunder;
        strikes.Clear();
        _hasAnchorCellPlaced = false;
    }

    public bool TrySpawnCell(
        Vector2 center,
        Vector2 radii,
        float peakIntensity,
        float nucleationSeconds = 45f,
        float matureSeconds = 180f,
        float dissipationSeconds = 40f,
        bool startMature = false)
    {
        var clampedPeak = Math.Clamp(peakIntensity, 0.05f, 1f);
        var slot = FindFreeSlot();
        if (slot < 0)
            return false;

        Span<RainCell> cells = _cells;
        if (startMature)
        {
            cells[slot] = new RainCell
            {
                Center = center,
                Radii = new Vector2(MathF.Max(10f, radii.X), MathF.Max(10f, radii.Y)),
                CloudBaseAltitude = _defaultAltitude,
                Phase = RainCellPhase.Mature,
                PhaseElapsedSeconds = 0f,
                PhaseDurationSeconds = MathF.Max(5f, matureSeconds),
                CloudDensity = 1f,
                PeakIntensity = clampedPeak,
                CurrentIntensity = clampedPeak,
                ThunderCooldownSeconds = 12f
            };
        }
        else
        {
            cells[slot] = new RainCell
            {
                Center = center,
                Radii = new Vector2(MathF.Max(10f, radii.X), MathF.Max(10f, radii.Y)),
                CloudBaseAltitude = _defaultAltitude,
                Phase = RainCellPhase.Nucleating,
                PhaseElapsedSeconds = 0f,
                PhaseDurationSeconds = Math.Clamp(nucleationSeconds, 30f, 90f),
                CloudDensity = 0.02f,
                PeakIntensity = clampedPeak,
                CurrentIntensity = 0f,
                ThunderCooldownSeconds = 14f
            };
        }

        return true;
    }

    /// <summary>
    /// Synchronizes the primary anchor cell when a precipitation regime is activated or deactivated immediately,
    /// without advancing simulation time.
    /// </summary>
    public void SyncImmediateRegime(Vector2 windDrift, float targetIntensity, bool isPrecipitationActive)
    {
        if (!HasConfiguredBounds)
            return;

        if (!isPrecipitationActive || targetIntensity <= 0.001f)
        {
            if (_hasAnchorCellPlaced)
            {
                Span<RainCell> clearCells = _cells;
                clearCells[0] = default;
                _hasAnchorCellPlaced = false;
            }
            return;
        }

        Span<RainCell> cells = _cells;
        ref var primary = ref cells[0];
        if (!_hasAnchorCellPlaced || primary.Phase == RainCellPhase.Inactive)
        {
            primary = new RainCell
            {
                Center = _anchor + windDrift,
                Radii = _defaultRadii,
                CloudBaseAltitude = _defaultAltitude,
                Phase = RainCellPhase.Mature,
                PhaseElapsedSeconds = 0f,
                PhaseDurationSeconds = 240f,
                CloudDensity = 1f,
                PeakIntensity = Math.Clamp(targetIntensity, 0.01f, 1f),
                CurrentIntensity = Math.Clamp(targetIntensity, 0.01f, 1f),
                ThunderCooldownSeconds = 10f
            };
            _hasAnchorCellPlaced = true;
        }
        else if (primary.Phase == RainCellPhase.Mature)
        {
            primary.PeakIntensity = Math.Clamp(targetIntensity, 0.01f, 1f);
            primary.CurrentIntensity = primary.PeakIntensity;
        }
    }

    public void Step(
        float deltaSeconds,
        Vector2 windVelocityXZ,
        float globalTargetIntensity,
        bool allowSpawning,
        bool syncPrimaryToTargetIntensity)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            return;

        Span<RainCell> cells = _cells;
        for (var i = 0; i < MaxRainCells; i++)
        {
            ref var cell = ref cells[i];
            if (cell.Phase == RainCellPhase.Inactive)
                continue;

            cell.Center += windVelocityXZ * deltaSeconds;
            WrapWithinWorld(ref cell.Center);
            cell.PhaseElapsedSeconds += deltaSeconds;

            switch (cell.Phase)
            {
                case RainCellPhase.Nucleating:
                    {
                        var dur = MathF.Max(1f, cell.PhaseDurationSeconds);
                        var t = Math.Clamp(cell.PhaseElapsedSeconds / dur, 0f, 1f);
                        cell.CloudDensity = ScalarMath.SmoothStep(0f, 1f, t);
                        cell.CurrentIntensity = 0f;
                        if (t >= 1f)
                        {
                            var overshoot = MathF.Max(0f, cell.PhaseElapsedSeconds - dur);
                            cell.Phase = RainCellPhase.Mature;
                            cell.PhaseElapsedSeconds = overshoot;
                            cell.PhaseDurationSeconds = 180f;
                            cell.CloudDensity = 1f;
                            var ramp = Math.Clamp(overshoot / 15f, 0f, 1f);
                            cell.CurrentIntensity = float.Lerp(cell.PeakIntensity * 0.15f, cell.PeakIntensity, ramp);
                        }
                        break;
                    }

                case RainCellPhase.Mature:
                    {
                        if (i == 0 && _hasAnchorCellPlaced && syncPrimaryToTargetIntensity && globalTargetIntensity > 0.001f)
                        {
                            cell.PeakIntensity = Math.Clamp(globalTargetIntensity, 0.01f, 1f);
                            cell.CurrentIntensity = cell.PeakIntensity;
                        }
                        else
                        {
                            var ramp = Math.Clamp(cell.PhaseElapsedSeconds / 15f, 0f, 1f);
                            cell.CurrentIntensity = float.Lerp(cell.CurrentIntensity, cell.PeakIntensity, Math.Max(ramp, deltaSeconds * 0.25f));
                        }

                        cell.CloudDensity = 1f;
                        if (cell.CurrentIntensity >= 0.35f)
                            cell.ThunderCooldownSeconds = MathF.Max(0f, cell.ThunderCooldownSeconds - deltaSeconds);

                        if (!(i == 0 && _hasAnchorCellPlaced && syncPrimaryToTargetIntensity) &&
                            cell.PhaseElapsedSeconds >= cell.PhaseDurationSeconds)
                        {
                            cell.Phase = RainCellPhase.Dissipating;
                            cell.PhaseElapsedSeconds = 0f;
                            cell.PhaseDurationSeconds = 45f;
                        }
                        break;
                    }

                case RainCellPhase.Dissipating:
                    {
                        var dur = MathF.Max(1f, cell.PhaseDurationSeconds);
                        var t = Math.Clamp(cell.PhaseElapsedSeconds / dur, 0f, 1f);
                        var fade = 1f - ScalarMath.SmoothStep(0f, 1f, t);
                        cell.CurrentIntensity = cell.PeakIntensity * fade;
                        cell.CloudDensity = fade;
                        if (t >= 1f)
                            cell = default;
                        break;
                    }
            }
        }

        if (allowSpawning && HasConfiguredBounds && globalTargetIntensity > 0.05f)
        {
            _ambientSpawnCooldown -= deltaSeconds;
            if (_ambientSpawnCooldown <= 0f)
            {
                _ambientSpawnCooldown = 18f;
                if (ActiveCount < 6)
                {
                    _spawnNonce++;
                    var h1 = Noise2D.HashCell01((int)_spawnNonce, 17, 613);
                    var h2 = Noise2D.HashCell01((int)_spawnNonce, 53, 941);
                    var h3 = Noise2D.HashCell01((int)_spawnNonce, 89, 317);
                    var span = Vector2.Max(_worldMax - _worldMin, new Vector2(1000f, 1000f));
                    var center = _worldMin + new Vector2(h1 * span.X, h2 * span.Y);
                    var radii = _defaultRadii * float.Lerp(0.75f, 1.25f, h3);
                    var nucSeconds = 30f + h3 * 60f;
                    var peak = Math.Clamp(globalTargetIntensity * float.Lerp(0.65f, 1.05f, h1), 0.15f, 1f);
                    _ = TrySpawnCell(center, radii, peak, nucleationSeconds: nucSeconds, startMature: false);
                }
            }
        }

        StrikeLightning();
    }

    // A mature cell raining hard enough strikes when its cooldown runs out. The thunder waits for a listener to time it.
    private void StrikeLightning()
    {
        Span<RainCell> cells = _cells;
        Span<PendingThunderStrike> strikes = _pendingThunder;
        for (var i = 0; i < MaxRainCells; i++)
        {
            ref var cell = ref cells[i];
            if (cell.Phase != RainCellPhase.Mature || cell.CurrentIntensity < 0.35f || cell.ThunderCooldownSeconds > 0f)
                continue;

            var h = Noise2D.HashCell01((int)MathF.Floor(cell.Center.X), (int)MathF.Floor(cell.Center.Y), 977);
            cell.ThunderCooldownSeconds = 16f + h * 18f;

            var origin = new Vector3(cell.Center.X, cell.CloudBaseAltitude, cell.Center.Y);
            _latestLightning = new LightningStrike(origin, _latestLightning.Sequence + 1);
            for (var s = 0; s < MaxPendingThunder; s++)
            {
                if (!strikes[s].Active)
                {
                    strikes[s] = new PendingThunderStrike { Origin = origin, DelayRemainingSeconds = float.NaN, Active = true };
                    break;
                }
            }
        }
    }

    public readonly float SampleRainIntensity(Vector3 position)
    {
        var maxRain = 0f;
        ReadOnlySpan<RainCell> cells = _cells;
        for (var i = 0; i < MaxRainCells; i++)
        {
            ref readonly var cell = ref cells[i];
            if (!cell.IsActive || cell.CurrentIntensity <= 0.0001f)
                continue;

            var dSq = NormalizedDistanceSquared(in cell, position);
            if (dSq >= 1f)
                continue;

            var radial = EvaluateRadialRainProfile(dSq);
            var local = cell.CurrentIntensity * radial;
            if (local > maxRain)
                maxRain = local;
        }
        return maxRain;
    }

    public readonly float SampleCloudDensity(Vector3 position)
    {
        var maxDensity = 0f;
        ReadOnlySpan<RainCell> cells = _cells;
        for (var i = 0; i < MaxRainCells; i++)
        {
            ref readonly var cell = ref cells[i];
            if (!cell.IsActive || cell.CloudDensity <= 0.0001f)
                continue;

            var dSq = NormalizedDistanceSquared(in cell, position);
            if (dSq >= HazeRadiusSquared)
                continue;

            var falloff = 1f - ScalarMath.SmoothStep(CoreRadiusSquared, HazeRadiusSquared, dSq);
            var local = cell.CloudDensity * falloff;
            if (local > maxDensity)
                maxDensity = local;
        }
        return maxDensity;
    }

    public readonly float SampleAtmosphere(Vector3 position)
    {
        var maxAtmosphere = 0f;
        ReadOnlySpan<RainCell> cells = _cells;
        for (var i = 0; i < MaxRainCells; i++)
        {
            ref readonly var cell = ref cells[i];
            if (!cell.IsActive)
                continue;

            var dSq = NormalizedDistanceSquared(in cell, position);
            if (dSq >= HazeRadiusSquared)
                continue;

            var influence = 1f - ScalarMath.SmoothStep(CoreRadiusSquared, HazeRadiusSquared, dSq);
            var rainfall = EvaluateRadialRainProfile(dSq);
            var strength = MathF.Max(cell.CurrentIntensity, cell.CloudDensity * 0.35f);
            var local = strength * float.Lerp(rainfall, influence, 0.55f);
            if (local > maxAtmosphere)
                maxAtmosphere = local;
        }
        return maxAtmosphere;
    }

    public readonly bool TryGetDominantCloud(Vector3 referencePosition, out ViewportRainCloud cloud)
    {
        cloud = default;
        var bestScore = -1f;
        ReadOnlySpan<RainCell> cells = _cells;
        for (var i = 0; i < MaxRainCells; i++)
        {
            ref readonly var cell = ref cells[i];
            if (!cell.IsActive)
                continue;

            var dist = Vector2.Distance(new Vector2(referencePosition.X, referencePosition.Z), cell.Center);
            var proximity = 1f / (1f + dist * 0.001f);
            var strength = MathF.Max(cell.CurrentIntensity, cell.CloudDensity * 0.35f);
            // Bias slightly toward slot 0 when active near the reference point for anchor stability.
            var anchorBonus = i == 0 ? 1.15f : 1f;
            var score = strength * proximity * anchorBonus;
            if (score > bestScore)
            {
                bestScore = score;
                cloud = cell.ToViewportRainCloud();
            }
        }
        return cloud.IsActive;
    }

    public bool TryPollDistantThunder(
        Vector3 listenerPosition,
        float deltaSeconds,
        out Vector3 thunderOrigin,
        out float distanceMeters,
        out float delaySeconds)
    {
        thunderOrigin = default;
        distanceMeters = 0f;
        delaySeconds = 0f;
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            return false;

        Span<PendingThunderStrike> strikes = _pendingThunder;

        // Advance pending strikes and emit the first one whose acoustic wave arrived. A strike is timed against the first
        // listener that polls after it.
        var emitted = false;
        for (var s = 0; s < MaxPendingThunder; s++)
        {
            ref var strike = ref strikes[s];
            if (!strike.Active)
                continue;

            if (float.IsNaN(strike.DelayRemainingSeconds))
            {
                strike.DistanceMeters = Vector3.Distance(listenerPosition, strike.Origin);
                strike.TotalDelaySeconds = strike.DistanceMeters / SpeedOfSoundMetersPerSecond;
                strike.DelayRemainingSeconds = strike.TotalDelaySeconds;
            }
            strike.DelayRemainingSeconds -= deltaSeconds;
            if (!emitted && strike.DelayRemainingSeconds <= 0f)
            {
                thunderOrigin = strike.Origin;
                distanceMeters = strike.DistanceMeters;
                delaySeconds = strike.TotalDelaySeconds;
                strike = default;
                emitted = true;
            }
        }

        return emitted;
    }

    public readonly int CopyCells(Span<RainCell> destination)
    {
        var written = 0;
        ReadOnlySpan<RainCell> cells = _cells;
        for (var i = 0; i < MaxRainCells && written < destination.Length; i++)
        {
            if (cells[i].IsActive)
                destination[written++] = cells[i];
        }
        return written;
    }

    public void RestoreCells(ReadOnlySpan<RainCell> savedCells)
    {
        Span<RainCell> cells = _cells;
        cells.Clear();
        Span<PendingThunderStrike> strikes = _pendingThunder;
        strikes.Clear();
        var count = Math.Min(savedCells.Length, MaxRainCells);
        for (var i = 0; i < count; i++)
            cells[i] = savedCells[i];
        _hasAnchorCellPlaced = count > 0 && cells[0].IsActive;
    }

    private static float EvaluateRadialRainProfile(float dSq)
    {
        if (dSq <= CoreRadiusSquared)
            return 1f;
        if (dSq <= RingRadiusSquared)
            return float.Lerp(1f, 0.42f, ScalarMath.SmoothStep(CoreRadiusSquared, RingRadiusSquared, dSq));
        if (dSq < 1f)
            return float.Lerp(0.42f, 0f, ScalarMath.SmoothStep(RingRadiusSquared, 1f, dSq));
        return 0f;
    }

    private readonly int FindFreeSlot()
    {
        ReadOnlySpan<RainCell> cells = _cells;
        for (var i = 0; i < MaxRainCells; i++)
        {
            if (cells[i].Phase == RainCellPhase.Inactive)
                return i;
        }
        return -1;
    }

    private readonly void WrapWithinWorld(ref Vector2 center)
    {
        if (!HasConfiguredBounds)
            return;

        var width = MathF.Max(100f, _worldMax.X - _worldMin.X);
        var depth = MathF.Max(100f, _worldMax.Y - _worldMin.Y);
        var margin = 400f;
        if (center.X < _worldMin.X - margin) center.X += width + margin * 2f;
        else if (center.X > _worldMax.X + margin) center.X -= width + margin * 2f;
        if (center.Y < _worldMin.Y - margin) center.Y += depth + margin * 2f;
        else if (center.Y > _worldMax.Y + margin) center.Y -= depth + margin * 2f;
    }

    private static float NormalizedDistanceSquared(in RainCell cell, Vector3 position) =>
        ((new Vector2(position.X, position.Z) - cell.Center) / cell.Radii).LengthSquared();
}
