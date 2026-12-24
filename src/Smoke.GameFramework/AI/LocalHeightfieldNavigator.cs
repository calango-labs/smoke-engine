using Smoke.Extensions;
using Smoke.Navigation;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.AI;

/// <summary>
/// Allocation-free, AOT-safe local heightfield navigator backed by <see cref="Smoke.Navigation.HeightfieldSearch"/>.
/// Supports static box/thin-barrier obstacles and dynamic cell blocking without coupling to any specific biome or layout.
/// </summary>
public sealed class LocalHeightfieldNavigator
{
    public const float DefaultCellSizeMeters = 5.0f;

    private struct AgentRouteSlot
    {
        public List<NavigationCell> Path;
        public NavigationCell StartCell;
        public NavigationCell GoalCell;
        public long Revision;
        public int WaypointIndex;
    }

    private readonly ulong[] _surfaces = new ulong[HeightfieldLayout.MaskWords];
    private readonly ulong[] _blocked = new ulong[HeightfieldLayout.MaskWords];
    private readonly byte[] _heights = new byte[HeightfieldLayout.CellCount];
    private readonly HeightfieldScratch _scratch = new();
    private readonly AgentRouteSlot[] _slots;
    private long _revision = 1;

    private LocalHeightfieldNavigator(
        float originX,
        float originZ,
        float cellSizeMeters,
        int maxAgents)
    {
        OriginX = originX;
        OriginZ = originZ;
        CellSizeMeters = cellSizeMeters;
        _slots = new AgentRouteSlot[maxAgents];
        for (var i = 0; i < _slots.Length; i++)
        {
            _slots[i] = new AgentRouteSlot
            {
                Path = new List<NavigationCell>(HeightfieldLayout.ColumnCount),
                StartCell = new NavigationCell(-1, -1, 0),
                GoalCell = new NavigationCell(-1, -1, 0),
                Revision = -1,
                WaypointIndex = 0
            };
        }
    }

    public float OriginX { get; }
    public float OriginZ { get; }
    public float CellSizeMeters { get; }
    public long Revision => _revision;

    /// <summary>
    /// Builds a 16×16 local heightfield navigation grid aligned so <paramref name="anchorWorldXZ"/>
    /// sits at the center of cell (<paramref name="anchorCellX"/>, <paramref name="anchorCellZ"/>).
    /// </summary>
    public static LocalHeightfieldNavigator FromHeightmap(
        in WorldHeightmapDescriptor descriptor,
        ReadOnlySpan<ushort> heightSamples,
        Vector2 anchorWorldXZ,
        int anchorCellX = HeightfieldLayout.Size / 2,
        int anchorCellZ = HeightfieldLayout.Size / 2,
        int maxAgents = 16,
        float cellSizeMeters = DefaultCellSizeMeters)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAgents);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(cellSizeMeters);
        if ((uint)anchorCellX >= HeightfieldLayout.Size)
            throw new ArgumentOutOfRangeException(nameof(anchorCellX));
        if ((uint)anchorCellZ >= HeightfieldLayout.Size)
            throw new ArgumentOutOfRangeException(nameof(anchorCellZ));

        var originX = anchorWorldXZ.X - (anchorCellX + 0.5f) * cellSizeMeters;
        var originZ = anchorWorldXZ.Y - (anchorCellZ + 0.5f) * cellSizeMeters;

        var navigator = new LocalHeightfieldNavigator(
            originX,
            originZ,
            cellSizeMeters,
            maxAgents);

        var minHeight = float.PositiveInfinity;
        Span<float> rawHeights = stackalloc float[HeightfieldLayout.ColumnCount];
        for (var z = 0; z < HeightfieldLayout.Size; z++)
        {
            for (var x = 0; x < HeightfieldLayout.Size; x++)
            {
                var center = navigator.CellCenterWorldXZ(x, z);
                var h = descriptor.SampleHeightMeters(heightSamples, center.X, center.Y);
                rawHeights[z * HeightfieldLayout.Size + x] = h;
                if (h < minHeight)
                    minHeight = h;
            }
        }

        for (var z = 0; z < HeightfieldLayout.Size; z++)
        {
            for (var x = 0; x < HeightfieldLayout.Size; x++)
            {
                var idx = HeightfieldLayout.Index(x, z, 0);
                HeightfieldLayout.SetBit(navigator._surfaces, idx);
                var relUnits = (int)MathF.Round((rawHeights[z * HeightfieldLayout.Size + x] - minHeight) / 0.5f);
                navigator._heights[idx] = (byte)Math.Clamp(relUnits, 0, byte.MaxValue);
            }
        }

        return navigator;
    }

    public bool TryWorldToCell(Vector3 worldPos, out NavigationCell cell) =>
        TryWorldToCell(new Vector2(worldPos.X, worldPos.Z), out cell);

    public bool TryWorldToCell(Vector2 worldXZ, out NavigationCell cell)
    {
        var cx = (int)MathF.Floor((worldXZ.X - OriginX) / CellSizeMeters);
        var cz = (int)MathF.Floor((worldXZ.Y - OriginZ) / CellSizeMeters);
        if ((uint)cx >= HeightfieldLayout.Size || (uint)cz >= HeightfieldLayout.Size)
        {
            cell = default;
            return false;
        }

        cell = new NavigationCell(cx, cz, 0);
        return true;
    }

    public Vector2 CellCenterWorldXZ(int x, int z) =>
        new(OriginX + (x + 0.5f) * CellSizeMeters, OriginZ + (z + 0.5f) * CellSizeMeters);

    public bool IsCellBlocked(NavigationCell cell) =>
        HeightfieldLayout.InRange(cell) && HeightfieldLayout.IsSet(_blocked, HeightfieldLayout.Index(cell));

    public void SetCellBlocked(NavigationCell cell, bool blocked)
    {
        if (!HeightfieldLayout.InRange(cell) || IsCellBlocked(cell) == blocked)
            return;

        HeightfieldLayout.Set(_blocked, HeightfieldLayout.Index(cell), blocked);
        _revision++;
    }

    public bool SetWorldPointBlocked(Vector2 worldXZ, bool blocked)
    {
        if (!TryWorldToCell(worldXZ, out var cell))
            return false;

        SetCellBlocked(cell, blocked);
        return true;
    }

    /// <summary>Rasterizes an axis-aligned static obstacle footprint into blocked navigation cells.</summary>
    public void AddBoxObstacle(Vector2 centerXZ, Vector2 halfExtentsXZ, float inflationMeters = 0f)
    {
        var minX = centerXZ.X - halfExtentsXZ.X - inflationMeters;
        var maxX = centerXZ.X + halfExtentsXZ.X + inflationMeters;
        var minZ = centerXZ.Y - halfExtentsXZ.Y - inflationMeters;
        var maxZ = centerXZ.Y + halfExtentsXZ.Y + inflationMeters;

        var changed = false;
        for (var z = 0; z < HeightfieldLayout.Size; z++)
        {
            for (var x = 0; x < HeightfieldLayout.Size; x++)
            {
                var cellCenter = CellCenterWorldXZ(x, z);
                if (cellCenter.X >= minX && cellCenter.X <= maxX &&
                    cellCenter.Y >= minZ && cellCenter.Y <= maxZ)
                {
                    var idx = HeightfieldLayout.Index(x, z, 0);
                    if (!HeightfieldLayout.IsSet(_blocked, idx))
                    {
                        HeightfieldLayout.SetBit(_blocked, idx);
                        changed = true;
                    }
                }
            }
        }

        if (changed)
            _revision++;
    }

    /// <summary>
    /// Rasterizes a thin barrier aligned along X so cell centers inside the span block passage
    /// without bleeding into adjacent doorway or opening cells along X.
    /// </summary>
    public void AddThinBarrier(Vector2 centerXZ, Vector2 halfExtentsXZ)
    {
        var minX = centerXZ.X - halfExtentsXZ.X;
        var maxX = centerXZ.X + halfExtentsXZ.X;
        var minZ = centerXZ.Y - halfExtentsXZ.Y - CellSizeMeters * 0.45f;
        var maxZ = centerXZ.Y + halfExtentsXZ.Y + CellSizeMeters * 0.45f;

        var changed = false;
        for (var z = 0; z < HeightfieldLayout.Size; z++)
        {
            for (var x = 0; x < HeightfieldLayout.Size; x++)
            {
                var cellCenter = CellCenterWorldXZ(x, z);
                if (cellCenter.X >= minX && cellCenter.X <= maxX &&
                    cellCenter.Y >= minZ && cellCenter.Y <= maxZ)
                {
                    var idx = HeightfieldLayout.Index(x, z, 0);
                    if (!HeightfieldLayout.IsSet(_blocked, idx))
                    {
                        HeightfieldLayout.SetBit(_blocked, idx);
                        changed = true;
                    }
                }
            }
        }

        if (changed)
            _revision++;
    }

    /// <summary>
    /// Computes an obstacle-aware horizontal steering vector in XZ with zero steady-state allocations.
    /// Returns <see langword="false"/> only when both positions are inside the grid and no walkable route exists.
    /// </summary>
    public bool TryComputeSteeringDirection(
        int agentIndex,
        Vector3 currentPos,
        Vector3 targetPos,
        out Vector2 desiredDirection,
        float arrivalRadiusMeters = 1.65f)
    {
        if ((uint)agentIndex >= (uint)_slots.Length)
            throw new ArgumentOutOfRangeException(nameof(agentIndex));

        var directXZ = new Vector2(targetPos.X - currentPos.X, targetPos.Z - currentPos.Z);
        var directLenSq = directXZ.LengthSquared();
        if (directLenSq <= 1e-6f)
        {
            desiredDirection = Vector2.Zero;
            return true;
        }

        if (!TryWorldToCell(currentPos, out var startCell) || !TryWorldToCell(targetPos, out var goalCell))
        {
            desiredDirection = directXZ / MathF.Sqrt(directLenSq);
            return true;
        }

        if (startCell == goalCell)
        {
            desiredDirection = directXZ / MathF.Sqrt(directLenSq);
            return true;
        }

        ref var slot = ref _slots[agentIndex];
        // An unreachable route stays unreachable until either endpoint cell or the obstacle revision changes.
        if (slot.Path.Count == 0 && slot.Revision == _revision && slot.StartCell == startCell && slot.GoalCell == goalCell)
        {
            desiredDirection = Vector2.Zero;
            return false;
        }

        var needsReplan = slot.Revision != _revision ||
                          slot.GoalCell != goalCell ||
                          slot.WaypointIndex >= slot.Path.Count;

        if (!needsReplan && slot.Path.Count > 0)
        {
            var currentTargetCell = slot.Path[slot.WaypointIndex];
            var cellDelta = Math.Abs(currentTargetCell.X - startCell.X) + Math.Abs(currentTargetCell.Y - startCell.Y);
            if (cellDelta > 2)
                needsReplan = true;
        }

        if (needsReplan)
        {
            Span<ulong> effective = stackalloc ulong[HeightfieldLayout.MaskWords];
            HeightfieldLayout.CombineKeepingStart(_surfaces, _blocked, startCell, effective);
            var resolvedGoal = TryResolveWalkableGoal(effective, goalCell, startCell);
            var cost = HeightfieldSearch.FindPath(effective, _heights, startCell, resolvedGoal, _scratch, slot.Path);
            slot.StartCell = startCell;
            slot.GoalCell = goalCell;
            slot.Revision = _revision;
            slot.WaypointIndex = cost >= 0 && slot.Path.Count > 1 ? 1 : 0;
        }

        if (slot.Path.Count == 0)
        {
            desiredDirection = Vector2.Zero;
            return false;
        }

        var arrivalSq = arrivalRadiusMeters * arrivalRadiusMeters;
        var posXZ = new Vector2(currentPos.X, currentPos.Z);
        while (slot.WaypointIndex < slot.Path.Count - 1)
        {
            var wpCell = slot.Path[slot.WaypointIndex];
            var wpWorld = CellCenterWorldXZ(wpCell.X, wpCell.Y);
            if (Vector2.DistanceSquared(posXZ, wpWorld) > arrivalSq)
                break;
            slot.WaypointIndex++;
        }

        Vector2 steerTarget;
        if (slot.WaypointIndex >= slot.Path.Count - 1)
        {
            steerTarget = new Vector2(targetPos.X, targetPos.Z);
        }
        else
        {
            var nextCell = slot.Path[slot.WaypointIndex];
            steerTarget = CellCenterWorldXZ(nextCell.X, nextCell.Y);
        }

        var toWp = steerTarget - posXZ;
        var lenSq = toWp.LengthSquared();
        if (lenSq <= 1e-6f)
        {
            desiredDirection = directXZ / MathF.Sqrt(directLenSq);
            return true;
        }

        desiredDirection = toWp / MathF.Sqrt(lenSq);
        return true;
    }

    /// <summary>Copies the cached waypoint sequence for an agent slot (diagnostic/test helper).</summary>
    public int CopyActivePath(int agentIndex, Span<NavigationCell> destination)
    {
        if ((uint)agentIndex >= (uint)_slots.Length)
            throw new ArgumentOutOfRangeException(nameof(agentIndex));

        var path = _slots[agentIndex].Path;
        var count = Math.Min(path.Count, destination.Length);
        for (var i = 0; i < count; i++)
            destination[i] = path[i];
        return count;
    }

    private static NavigationCell TryResolveWalkableGoal(
        ReadOnlySpan<ulong> effective,
        NavigationCell goalCell,
        NavigationCell startCell)
    {
        if (HeightfieldSearch.IsWalkable(effective, goalCell))
            return goalCell;

        var bestCell = goalCell;
        var bestDistSq = int.MaxValue;
        for (var radius = 1; radius <= 2; radius++)
        {
            for (var dz = -radius; dz <= radius; dz++)
            {
                for (var dx = -radius; dx <= radius; dx++)
                {
                    var candidate = new NavigationCell(goalCell.X + dx, goalCell.Y + dz, 0);
                    if (!HeightfieldSearch.IsWalkable(effective, candidate))
                        continue;
                    var distSq = (candidate.X - startCell.X) * (candidate.X - startCell.X) +
                                 (candidate.Y - startCell.Y) * (candidate.Y - startCell.Y);
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        bestCell = candidate;
                    }
                }
            }
            if (bestDistSq < int.MaxValue)
                return bestCell;
        }

        return goalCell;
    }
}
