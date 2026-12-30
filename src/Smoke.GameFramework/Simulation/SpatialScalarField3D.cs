using Smoke.Core;
using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Simulation;

/// <summary>Configuration for a sparse 3D scalar field (<see cref="SpatialScalarField3D"/>).</summary>
public readonly record struct SpatialScalarField3DOptions
{
    /// <summary>Edge length of each cubic voxel cell in meters.</summary>
    public float CellSizeMeters { get; init; }

    /// <summary>Hard upper bound on simultaneously active cells (bounds memory strictly).</summary>
    public int MaxActiveCells { get; init; }

    /// <summary>Exponential dissipation rate in <c>1/s</c> (0 disables decay).</summary>
    public float DissipationRatePerSecond { get; init; }

    /// <summary>Isotropic 3D diffusion coefficient in <c>m^2/s</c> (0 disables neighbor spreading).</summary>
    public float DiffusionRate { get; init; }

    /// <summary>Cells whose scalar value falls below this threshold are deactivated and pruned.</summary>
    public float SleepThreshold { get; init; }

    /// <summary>Upper clamp for cell scalar values (must be positive and finite).</summary>
    public float MaxCellValue { get; init; }

    /// <summary>Optional world-space absorbing boundary; cells outside these bounds remain zero.</summary>
    public BoundingBox3? WorldBounds { get; init; }

    public static SpatialScalarField3DOptions Default { get; } = new()
    {
        CellSizeMeters = 1f,
        MaxActiveCells = 4096,
        DissipationRatePerSecond = 0.25f,
        DiffusionRate = 0.5f,
        SleepThreshold = 1e-4f,
        MaxCellValue = 1_000_000f
    };

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(CellSizeMeters);
        if (!float.IsFinite(1f / CellSizeMeters))
            throw new ArgumentOutOfRangeException(nameof(CellSizeMeters), "CellSizeMeters must have a finite reciprocal.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxActiveCells);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(DissipationRatePerSecond);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(DiffusionRate);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(SleepThreshold);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(MaxCellValue);
        if (WorldBounds is { } bounds)
        {
            ArgumentOutOfRangeException.ThrowIfNotFinite(bounds.Min, nameof(WorldBounds));
            ArgumentOutOfRangeException.ThrowIfNotFinite(bounds.Max, nameof(WorldBounds));
            if (bounds.Min.X > bounds.Max.X || bounds.Min.Y > bounds.Max.Y || bounds.Min.Z > bounds.Max.Z)
                throw new ArgumentOutOfRangeException(nameof(WorldBounds), "WorldBounds.Min must be <= WorldBounds.Max.");
        }
    }
}

/// <summary>
/// Sparse, bounded-memory 3D scalar field supporting continuous sources, trilinear sampling across
/// arbitrary negative/positive world coordinates, isotropic diffusion, and exponential dissipation.
/// </summary>
/// <remarks>
/// <para>
/// Only active cells and their immediate 6-connected neighbors are updated during <see cref="Step(float)"/>;
/// inactive regions incur zero per-step work. All cell buffers and hash tables are pre-allocated at
/// construction so steady-state stepping performs zero managed allocations.
/// </para>
/// <para>
/// Stability: diffusion uses the unconditionally stable convex neighbor weight
/// <c>w = (1 - exp(-6 * D * dt / h^2)) / 6</c> (bounded in <c>[0, 1/6)</c>) combined with exact
/// exponential decay <c>exp(-k * dt)</c> and integrated source emission, preventing oscillation,
/// negative undershoot, or non-finite values even under arbitrarily large time steps.
/// </para>
/// </remarks>
public sealed class SpatialScalarField3D
{
    private readonly record struct CellCoord(int X, int Y, int Z);

    private struct CellSlot
    {
        public int X;
        public int Y;
        public int Z;
        public float Value;
        public int Next;
    }

    private struct SourceEntry
    {
        public int Id;
        public Vector3 Position;
        public float EmissionRatePerSecond;
        public float RadiusMeters;
    }

    private sealed class SparseCellBuffer
    {
        public readonly int[] BucketHeads;
        public readonly int BucketMask;
        public readonly CellSlot[] Slots;
        public int Count;

        public SparseCellBuffer(int maxCells)
        {
            var bucketCount = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, maxCells * 2));
            BucketHeads = new int[bucketCount];
            BucketMask = bucketCount - 1;
            Slots = new CellSlot[maxCells];
            Array.Fill(BucketHeads, -1);
        }

        public void Clear()
        {
            for (var i = 0; i < Count; i++)
            {
                ref readonly var slot = ref Slots[i];
                BucketHeads[HashCell(slot.X, slot.Y, slot.Z) & BucketMask] = -1;
            }
            Count = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(int x, int y, int z, out float value)
        {
            var idx = BucketHeads[HashCell(x, y, z) & BucketMask];
            while (idx >= 0)
            {
                ref readonly var slot = ref Slots[idx];
                if (slot.X == x && slot.Y == y && slot.Z == z)
                {
                    value = slot.Value;
                    return true;
                }
                idx = slot.Next;
            }

            value = 0f;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryAddValue(int x, int y, int z, float delta, float maxCellValue)
        {
            var bucket = HashCell(x, y, z) & BucketMask;
            var idx = BucketHeads[bucket];
            while (idx >= 0)
            {
                ref var slot = ref Slots[idx];
                if (slot.X == x && slot.Y == y && slot.Z == z)
                {
                    var next = slot.Value + delta;
                    slot.Value = float.IsFinite(next) ? Math.Clamp(next, 0f, maxCellValue) : maxCellValue;
                    return true;
                }
                idx = slot.Next;
            }

            if (Count >= Slots.Length)
                return false;

            var newIdx = Count++;
            Slots[newIdx] = new CellSlot
            {
                X = x,
                Y = y,
                Z = z,
                Value = float.IsFinite(delta) ? Math.Clamp(delta, 0f, maxCellValue) : maxCellValue,
                Next = BucketHeads[bucket]
            };
            BucketHeads[bucket] = newIdx;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TrySetValue(int x, int y, int z, float value)
        {
            var bucket = HashCell(x, y, z) & BucketMask;
            var idx = BucketHeads[bucket];
            while (idx >= 0)
            {
                ref var slot = ref Slots[idx];
                if (slot.X == x && slot.Y == y && slot.Z == z)
                {
                    slot.Value = value;
                    return true;
                }
                idx = slot.Next;
            }

            if (Count >= Slots.Length)
                return false;

            var newIdx = Count++;
            Slots[newIdx] = new CellSlot
            {
                X = x,
                Y = y,
                Z = z,
                Value = value,
                Next = BucketHeads[bucket]
            };
            BucketHeads[bucket] = newIdx;
            return true;
        }
    }

    private readonly SpatialScalarField3DOptions _options;
    private readonly float _invCellSize;
    private SparseCellBuffer _current;
    private SparseCellBuffer _next;
    private readonly List<SourceEntry> _sources = new();

    public SpatialScalarField3D(SpatialScalarField3DOptions? options = null)
    {
        var resolved = options ?? SpatialScalarField3DOptions.Default;
        resolved.Validate();
        _options = resolved;
        _invCellSize = 1f / resolved.CellSizeMeters;
        _current = new SparseCellBuffer(resolved.MaxActiveCells);
        _next = new SparseCellBuffer(resolved.MaxActiveCells);
    }

    public SpatialScalarField3DOptions Options => _options;
    public float CellSizeMeters => _options.CellSizeMeters;
    public int MaxActiveCells => _options.MaxActiveCells;
    public int ActiveCellCount => _current.Count;
    public int SourceCount => _sources.Count;

    /// <summary>Number of cell evaluations performed during the most recent <see cref="Step(float)"/> call.</summary>
    public int LastSteppedCellCount { get; private set; }

    /// <summary>Adds or updates a continuous 3D scalar source.</summary>
    public void AddOrUpdateSource(
        int sourceId,
        Vector3 positionMeters,
        float emissionRatePerSecond,
        float radiusMeters = 0f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(positionMeters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(emissionRatePerSecond);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(radiusMeters);

        var entry = new SourceEntry
        {
            Id = sourceId,
            Position = positionMeters,
            EmissionRatePerSecond = emissionRatePerSecond,
            RadiusMeters = radiusMeters
        };

        for (var i = 0; i < _sources.Count; i++)
        {
            if (_sources[i].Id == sourceId)
            {
                _sources[i] = entry;
                return;
            }
        }

        _sources.Add(entry);
    }

    /// <summary>Removes a previously registered source. Safe and idempotent if not present.</summary>
    public bool RemoveSource(int sourceId)
    {
        for (var i = 0; i < _sources.Count; i++)
        {
            if (_sources[i].Id == sourceId)
            {
                var last = _sources.Count - 1;
                if (i < last)
                    _sources[i] = _sources[last];
                _sources.RemoveAt(last);
                return true;
            }
        }
        return false;
    }

    /// <summary>Injects an instantaneous scalar impulse into the cell containing <paramref name="positionMeters"/>.</summary>
    public bool TryInjectImpulse(Vector3 positionMeters, float amount)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(positionMeters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(amount);
        if (amount <= 0f || !IsInsideWorldBounds(positionMeters))
            return false;

        var cx = (int)MathF.Floor(positionMeters.X * _invCellSize);
        var cy = (int)MathF.Floor(positionMeters.Y * _invCellSize);
        var cz = (int)MathF.Floor(positionMeters.Z * _invCellSize);
        return _current.TryAddValue(cx, cy, cz, amount, _options.MaxCellValue);
    }

    /// <summary>Advances the field by <paramref name="delta"/> using <see cref="SimulationTime"/> microseconds.</summary>
    public void Step(SimulationTime delta)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(delta.Microseconds, nameof(delta));
        Step((float)delta.TotalSeconds);
    }

    /// <summary>
    /// Advances diffusion, source emission, and exponential dissipation by <paramref name="deltaSeconds"/>.
    /// Zero-allocation in steady state and unconditionally stable for arbitrarily large finite steps.
    /// </summary>
    public void Step(float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        LastSteppedCellCount = 0;
        if (deltaSeconds == 0f || (_current.Count == 0 && _sources.Count == 0))
            return;

        var dt = (double)deltaSeconds;
        var k = (double)_options.DissipationRatePerSecond;
        var decay = k > 0d ? Math.Exp(-k * dt) : 1d;
        var emissionFactor = k > 1e-9d ? (1d - decay) / k : dt;

        // Convex 6-neighbor diffusion weight in [0, 1/6).
        var h = (double)_options.CellSizeMeters;
        var diffusionFactor = _options.DiffusionRate > 0f
            ? (1d - Math.Exp(-6d * _options.DiffusionRate * dt / (h * h))) / 6d
            : 0d;
        var keepCenter = 1d - 6d * diffusionFactor;

        _next.Clear();

        var stepped = 0;
        var sleep = _options.SleepThreshold;
        var maxVal = _options.MaxCellValue;

        // 1. Diffuse and dissipate currently active cells into _next (and wake 6-connected neighbors when diffusing).
        var activeCount = _current.Count;
        for (var i = 0; i < activeCount; i++)
        {
            ref readonly var slot = ref _current.Slots[i];
            var x = slot.X;
            var y = slot.Y;
            var z = slot.Z;

            var centerContribution = (float)(slot.Value * keepCenter * decay);
            if (centerContribution > 0f && IsCellInsideWorldBounds(x, y, z))
                _next.TryAddValue(x, y, z, centerContribution, maxVal);
            stepped++;

            if (diffusionFactor > 0d)
            {
                var neighborContribution = (float)(slot.Value * diffusionFactor * decay);
                if (neighborContribution > 0f)
                {
                    DistributeToNeighbor(x + 1, y, z, neighborContribution, maxVal);
                    DistributeToNeighbor(x - 1, y, z, neighborContribution, maxVal);
                    DistributeToNeighbor(x, y + 1, z, neighborContribution, maxVal);
                    DistributeToNeighbor(x, y - 1, z, neighborContribution, maxVal);
                    DistributeToNeighbor(x, y, z + 1, neighborContribution, maxVal);
                    DistributeToNeighbor(x, y, z - 1, neighborContribution, maxVal);
                }
            }
        }

        // 2. Apply continuous sources using integrated emission so large steps converge cleanly.
        for (var s = 0; s < _sources.Count; s++)
        {
            var src = _sources[s];
            if (src.EmissionRatePerSecond <= 0f)
                continue;

            var amount = src.EmissionRatePerSecond * emissionFactor;
            if (amount <= 0d)
                continue;

            if (src.RadiusMeters <= 0f)
            {
                if (!IsInsideWorldBounds(src.Position))
                    continue;
                var cx = (int)MathF.Floor(src.Position.X * _invCellSize);
                var cy = (int)MathF.Floor(src.Position.Y * _invCellSize);
                var cz = (int)MathF.Floor(src.Position.Z * _invCellSize);
                _next.TryAddValue(cx, cy, cz, (float)Math.Min(amount, maxVal), maxVal);
                stepped++;
            }
            else
            {
                InjectSphericalSource(in src, amount, maxVal, ref stepped);
            }
        }

        // 3. Prune cells below sleep threshold into _current (reusing buffers with zero allocation).
        _current.Clear();
        for (var i = 0; i < _next.Count; i++)
        {
            ref readonly var slot = ref _next.Slots[i];
            if (float.IsFinite(slot.Value) && slot.Value >= sleep)
                _current.TrySetValue(slot.X, slot.Y, slot.Z, Math.Min(slot.Value, maxVal));
        }

        LastSteppedCellCount = stepped;
    }

    /// <summary>Samples the exact value stored in integer cell <c>(cellX, cellY, cellZ)</c>.</summary>
    public float SampleCell(int cellX, int cellY, int cellZ) =>
        _current.TryGetValue(cellX, cellY, cellZ, out var value) ? value : 0f;

    /// <summary>
    /// Samples the field at an arbitrary 3D world position using trilinear interpolation across
    /// the 8 surrounding cell centers. Supports negative coordinates and crosses region boundaries seamlessly.
    /// </summary>
    public float Sample(Vector3 positionMeters)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(positionMeters);
        if (_current.Count == 0 || !IsInsideWorldBounds(positionMeters))
            return 0f;

        // Cell centers live at (ix + 0.5) * cellSize.
        var gx = positionMeters.X * _invCellSize - 0.5f;
        var gy = positionMeters.Y * _invCellSize - 0.5f;
        var gz = positionMeters.Z * _invCellSize - 0.5f;

        var x0 = (int)MathF.Floor(gx);
        var y0 = (int)MathF.Floor(gy);
        var z0 = (int)MathF.Floor(gz);

        var tx = gx - x0;
        var ty = gy - y0;
        var tz = gz - z0;

        var c000 = SampleCell(x0, y0, z0);
        var c100 = SampleCell(x0 + 1, y0, z0);
        var c010 = SampleCell(x0, y0 + 1, z0);
        var c110 = SampleCell(x0 + 1, y0 + 1, z0);
        var c001 = SampleCell(x0, y0, z0 + 1);
        var c101 = SampleCell(x0 + 1, y0, z0 + 1);
        var c011 = SampleCell(x0, y0 + 1, z0 + 1);
        var c111 = SampleCell(x0 + 1, y0 + 1, z0 + 1);

        var c00 = float.Lerp(c000, c100, tx);
        var c10 = float.Lerp(c010, c110, tx);
        var c01 = float.Lerp(c001, c101, tx);
        var c11 = float.Lerp(c011, c111, tx);

        var c0 = float.Lerp(c00, c10, ty);
        var c1 = float.Lerp(c01, c11, ty);
        return float.Lerp(c0, c1, tz);
    }

    /// <summary>Clears all active cells and registered sources.</summary>
    public void Clear()
    {
        _current.Clear();
        _next.Clear();
        _sources.Clear();
        LastSteppedCellCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void DistributeToNeighbor(int x, int y, int z, float contribution, float maxVal)
    {
        if (IsCellInsideWorldBounds(x, y, z))
            _next.TryAddValue(x, y, z, contribution, maxVal);
    }

    private void InjectSphericalSource(in SourceEntry src, double totalAmount, float maxVal, ref int stepped)
    {
        var r = src.RadiusMeters;
        var minX = (int)MathF.Floor((src.Position.X - r) * _invCellSize);
        var maxX = (int)MathF.Floor((src.Position.X + r) * _invCellSize);
        var minY = (int)MathF.Floor((src.Position.Y - r) * _invCellSize);
        var maxY = (int)MathF.Floor((src.Position.Y + r) * _invCellSize);
        var minZ = (int)MathF.Floor((src.Position.Z - r) * _invCellSize);
        var maxZ = (int)MathF.Floor((src.Position.Z + r) * _invCellSize);

        var rSq = r * r;
        var h = _options.CellSizeMeters;

        // First compute total weight for normalization so total injected energy matches totalAmount.
        var weightSum = 0f;
        for (var z = minZ; z <= maxZ; z++)
        for (var y = minY; y <= maxY; y++)
        for (var x = minX; x <= maxX; x++)
        {
            if (!IsCellInsideWorldBounds(x, y, z))
                continue;
            var center = new Vector3((x + 0.5f) * h, (y + 0.5f) * h, (z + 0.5f) * h);
            var dSq = Vector3.DistanceSquared(center, src.Position);
            if (dSq <= rSq)
                weightSum += 1f - MathF.Sqrt(dSq) / (r + 1e-6f);
        }

        if (weightSum <= 0f)
        {
            if (IsInsideWorldBounds(src.Position))
            {
                var cx = (int)MathF.Floor(src.Position.X * _invCellSize);
                var cy = (int)MathF.Floor(src.Position.Y * _invCellSize);
                var cz = (int)MathF.Floor(src.Position.Z * _invCellSize);
                _next.TryAddValue(cx, cy, cz, (float)Math.Min(totalAmount, maxVal), maxVal);
                stepped++;
            }
            return;
        }

        var invWeight = totalAmount / weightSum;
        for (var z = minZ; z <= maxZ; z++)
        for (var y = minY; y <= maxY; y++)
        for (var x = minX; x <= maxX; x++)
        {
            if (!IsCellInsideWorldBounds(x, y, z))
                continue;
            var center = new Vector3((x + 0.5f) * h, (y + 0.5f) * h, (z + 0.5f) * h);
            var dSq = Vector3.DistanceSquared(center, src.Position);
            if (dSq <= rSq)
            {
                var w = 1f - MathF.Sqrt(dSq) / (r + 1e-6f);
                _next.TryAddValue(x, y, z, (float)Math.Min(w * invWeight, maxVal), maxVal);
                stepped++;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsInsideWorldBounds(Vector3 position)
    {
        if (_options.WorldBounds is not { } bounds)
            return true;

        return position.X >= bounds.Min.X && position.X <= bounds.Max.X &&
               position.Y >= bounds.Min.Y && position.Y <= bounds.Max.Y &&
               position.Z >= bounds.Min.Z && position.Z <= bounds.Max.Z;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsCellInsideWorldBounds(int x, int y, int z)
    {
        if (_options.WorldBounds is not { } bounds)
            return true;

        var h = _options.CellSizeMeters;
        var cx = (x + 0.5f) * h;
        var cy = (y + 0.5f) * h;
        var cz = (z + 0.5f) * h;
        return cx >= bounds.Min.X && cx <= bounds.Max.X &&
               cy >= bounds.Min.Y && cy <= bounds.Max.Y &&
               cz >= bounds.Min.Z && cz <= bounds.Max.Z;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashCell(int x, int y, int z)
    {
        unchecked
        {
            var h = ((uint)x * 73856093u) ^ ((uint)y * 19349663u) ^ ((uint)z * 83492791u);
            h ^= h >> 16;
            return (int)h;
        }
    }
}
