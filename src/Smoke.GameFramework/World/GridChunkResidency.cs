using Smoke.Extensions;
using System.Numerics;

namespace Smoke.World;

/// <summary>Integer coordinate of a 2D open-world streaming chunk.</summary>
public readonly record struct GridChunkCoord(int X, int Z)
{
    public int ChebyshevDistanceTo(GridChunkCoord other) =>
        Math.Max(Math.Abs(X - other.X), Math.Abs(Z - other.Z));

    public static GridChunkCoord FromWorldPosition(Vector3 worldPos, float chunkSizeMeters) =>
        new((int)MathF.Floor(worldPos.X / chunkSizeMeters), (int)MathF.Floor(worldPos.Z / chunkSizeMeters));

    public static GridChunkCoord FromWorldPositionClamped(
        Vector3 worldPosition, float chunkSizeMeters, int gridWidth, int gridHeight) =>
        new(ClampAxis(worldPosition.X, chunkSizeMeters, gridWidth),
            ClampAxis(worldPosition.Z, chunkSizeMeters, gridHeight));

    public (GridChunkCoord Min, GridChunkCoord Max) GetWindow(int radius, int gridWidth, int gridHeight) =>
        (new GridChunkCoord(Math.Max(0, X - radius), Math.Max(0, Z - radius)),
         new GridChunkCoord(Math.Min(gridWidth - 1, X + radius), Math.Min(gridHeight - 1, Z + radius)));

    private static int ClampAxis(float position, float chunkSizeMeters, int axisSize) =>
        float.IsNaN(position) ? 0 : Math.Clamp((int)MathF.Floor(position / chunkSizeMeters), 0, axisSize - 1);
}

/// <summary>Simulation/residency fidelity tier for a streamed grid chunk.</summary>
public enum GridResidencyTier : byte
{
    Unloaded = 0,
    Background = 1,
    Active = 2
}

/// <summary>Single chunk residency transition emitted by <see cref="GridChunkResidency.Update"/>.</summary>
public readonly record struct GridChunkTransition(
    GridChunkCoord Coord,
    GridResidencyTier Previous,
    GridResidencyTier Current);

/// <summary>
/// Reusable, zero-allocation 2D chunk residency tracker for open-world streaming across Active, Background, and Unloaded tiers.
/// </summary>
public sealed class GridChunkResidency
{
    private readonly GridResidencyTier[] _tiers;
    private bool _hasFocus;
    private GridChunkCoord _lastFocus;

    public GridChunkResidency(
        int gridWidth,
        int gridHeight,
        float chunkSizeMeters,
        int activeRadiusChunks = 1,
        int backgroundRadiusChunks = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gridWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gridHeight);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(chunkSizeMeters);
        ArgumentOutOfRangeException.ThrowIfNegative(activeRadiusChunks);
        ArgumentOutOfRangeException.ThrowIfLessThan(backgroundRadiusChunks, activeRadiusChunks);

        GridWidth = gridWidth;
        GridHeight = gridHeight;
        ChunkSizeMeters = chunkSizeMeters;
        ActiveRadiusChunks = activeRadiusChunks;
        BackgroundRadiusChunks = backgroundRadiusChunks;
        _tiers = new GridResidencyTier[gridWidth * gridHeight];
    }

    public int GridWidth { get; }
    public int GridHeight { get; }
    public float ChunkSizeMeters { get; }
    public int ActiveRadiusChunks { get; }
    public int BackgroundRadiusChunks { get; }
    public int TotalChunks => _tiers.Length;

    public bool IsInBounds(GridChunkCoord coord) =>
        (uint)coord.X < (uint)GridWidth && (uint)coord.Z < (uint)GridHeight;

    public GridResidencyTier GetTier(GridChunkCoord coord) =>
        IsInBounds(coord) ? _tiers[coord.Z * GridWidth + coord.X] : GridResidencyTier.Unloaded;

    /// <summary>
    /// Updates chunk residency around <paramref name="focusWorldPosition"/> and writes any tier transitions into
    /// <paramref name="transitionsOut"/> with zero heap allocations. Returns the number of transitions written.
    /// </summary>
    public int Update(Vector3 focusWorldPosition, Span<GridChunkTransition> transitionsOut)
    {
        var focus = GridChunkCoord.FromWorldPositionClamped(focusWorldPosition, ChunkSizeMeters, GridWidth, GridHeight);

        if (_hasFocus && focus == _lastFocus)
            return 0;

        _hasFocus = true;
        _lastFocus = focus;

        var count = 0;
        for (var z = 0; z < GridHeight; z++)
        {
            var rowOffset = z * GridWidth;
            for (var x = 0; x < GridWidth; x++)
            {
                var coord = new GridChunkCoord(x, z);
                var dist = coord.ChebyshevDistanceTo(focus);
                var desired = dist <= ActiveRadiusChunks
                    ? GridResidencyTier.Active
                    : dist <= BackgroundRadiusChunks
                        ? GridResidencyTier.Background
                        : GridResidencyTier.Unloaded;

                var idx = rowOffset + x;
                var prev = _tiers[idx];
                if (prev == desired)
                    continue;

                _tiers[idx] = desired;
                if (count < transitionsOut.Length)
                    transitionsOut[count++] = new GridChunkTransition(coord, prev, desired);
            }
        }

        return count;
    }
}

/// <summary>
/// Reusable, zero-allocation residency window tracker for budgeted chunk streaming (scene geometry, scatter, nav tiles).
/// Distinguishes continuous adjacent-chunk travel (budgeted per frame) from initial loads, teleports, and radius changes.
/// </summary>
public struct GridChunkResidencyWindow
{
    private bool _hasActiveCenter;
    private GridChunkCoord _activeCenter;
    private int _activeRadius;
    private bool _hasRequestedCenter;
    private GridChunkCoord _requestedCenter;
    private int _requestedRadius;

    public bool TryBeginUpdate(
        GridChunkCoord center,
        int radius,
        int maxChunkLoads,
        out bool continuousTravel,
        out int loadBudget)
    {
        if (_hasActiveCenter && center == _activeCenter && radius == _activeRadius)
        {
            continuousTravel = false;
            loadBudget = 0;
            return false;
        }

        continuousTravel = _hasRequestedCenter &&
            center.ChebyshevDistanceTo(_requestedCenter) <= 1 &&
            radius == _requestedRadius;
        loadBudget = continuousTravel ? Math.Max(1, maxChunkLoads) : int.MaxValue;
        _requestedCenter = center;
        _requestedRadius = radius;
        _hasRequestedCenter = true;
        _hasActiveCenter = false;
        return true;
    }

    public void MarkSettled(GridChunkCoord center, int radius)
    {
        _activeCenter = center;
        _activeRadius = radius;
        _hasActiveCenter = true;
    }

    public void Reset()
    {
        _hasActiveCenter = false;
        _hasRequestedCenter = false;
    }

    /// <summary>Zero-allocation insertion sort ordering coordinates nearest to <paramref name="center"/> first.</summary>
    public static void SortNearestFirst(Span<GridChunkCoord> coords, GridChunkCoord center)
    {
        for (var i = 1; i < coords.Length; i++)
        {
            var item = coords[i];
            var key = DistanceSquared(item, center);
            var j = i - 1;
            while (j >= 0 && DistanceSquared(coords[j], center) > key)
            {
                coords[j + 1] = coords[j];
                j--;
            }
            coords[j + 1] = item;
        }
    }

    private static int DistanceSquared(GridChunkCoord coord, GridChunkCoord center)
    {
        var dx = coord.X - center.X;
        var dz = coord.Z - center.Z;
        return dx * dx + dz * dz;
    }
}
