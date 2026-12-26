using Smoke.Extensions;
using Smoke.Navigation;
using Smoke.World;
using System.Numerics;

namespace Smoke.AI;

/// <summary>Streams tiles on a zero-origin grid. The owner thread captures geometry inputs and commits tiles.</summary>
public abstract class GridNavMeshStreamer : IDisposable
{
    private readonly int _width;
    private readonly int _height;
    private readonly float _chunkSize;
    private const int CacheFormat = 1;

    private readonly NavMeshWorld _world;
    private readonly NavMeshBuildSettings _settings;
    private readonly string? _cacheDirectory;
    private readonly int _maxConcurrentBakes;
    private readonly Dictionary<GridChunkCoord, ChunkState> _chunks = [];
    private readonly List<GridChunkCoord> _scratch = [];
    private readonly List<GridChunkCoord> _builtThisUpdate = [];
    private readonly Comparison<GridChunkCoord> _nearestFirst;
    private GridChunkCoord _sortCenter;
    private readonly int _maxResidentChunks;
    private readonly int _maxCacheEntryBytes;
    private readonly List<GridChunkCoord> _targets = [];
    private int _cacheReadFailures;
    private int _cacheWriteFailures;
    private int _targetCount;

    protected GridNavMeshStreamer(NavMeshWorld world, in NavMeshBuildSettings settings,
        int width, int height, float chunkSize, string? cacheDirectory, int maxConcurrentBakes,
        int maxResidentChunks = int.MaxValue, int maxCacheEntryBytes = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(chunkSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResidentChunks);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCacheEntryBytes);
        _maxResidentChunks = maxResidentChunks;
        _maxCacheEntryBytes = maxCacheEntryBytes;
        _width = width;
        _height = height;
        _chunkSize = chunkSize;
        var tilesPerChunk = _chunkSize / NavMeshWorld.TileWorldSize(in settings);
        if (tilesPerChunk < 0.5f || MathF.Abs(tilesPerChunk - MathF.Round(tilesPerChunk)) > 1e-3f)
            throw new ArgumentException("The NavMesh tile size must divide the chunk size evenly.", nameof(settings));

        _world = world;
        _settings = settings;
        _cacheDirectory = cacheDirectory;
        _maxConcurrentBakes = Math.Max(1, maxConcurrentBakes);
        _nearestFirst = (a, b) =>
        {
            var order = Priority(a, _sortCenter).CompareTo(Priority(b, _sortCenter));
            if (order != 0)
                return order;
            return a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.X.CompareTo(b.X);
        };
    }

    /// <summary>Chunks whose tiles all finished building during the last <see cref="Update"/>.</summary>
    public IReadOnlyList<GridChunkCoord> ChunksBuiltThisUpdate => _builtThisUpdate;

    public int ResidentChunkCount => _chunks.Count;

    /// <summary>True while any chunk is baking, waiting for its colliders, or has tiles left to build.</summary>
    public bool IsBusy { get; private set; }

    /// <summary>Chunks that were served from the disk cache instead of baking (diagnostics and tests).</summary>
    public int CacheHits { get; private set; }

    /// <summary>Lower priorities load first. Ties are resolved by row and column.</summary>
    protected virtual int Priority(GridChunkCoord coord, GridChunkCoord center) => coord.ChebyshevDistanceTo(center);

    public int CacheReadFailures => Volatile.Read(ref _cacheReadFailures);
    public int CacheWriteFailures => Volatile.Read(ref _cacheWriteFailures);
    public int BakeFailures { get; private set; }
    public int BakedChunks { get; private set; }

    public bool IsChunkBuilt(GridChunkCoord coord) =>
        _chunks.TryGetValue(coord, out var state) && state.Handle is { PendingBuilds: 0 };

    /// <summary>
    /// Keeps the chunks within <paramref name="radiusChunks"/> of <paramref name="center"/> loaded: starts bakes for
    /// settled chunks (nearest first), adds finished ones, unloads the rest, and builds up to
    /// <paramref name="tileBudget"/> tiles.
    /// </summary>
    public void Update(GridChunkCoord center, int radiusChunks, int tileBudget = 24)
    {
        _builtThisUpdate.Clear();
        SelectTargets(center, radiusChunks);
        StartBakes();
        CollectFinishedBakes();
        _ = _world.PumpTileBuilds(tileBudget);
        MarkBuiltChunks();
        IsBusy = RefreshBusy();
    }

    /// <summary>Builds settled targets within the residency limit for startup and teleports.</summary>
    public void LoadBlocking(GridChunkCoord center, int radiusChunks)
    {
        _builtThisUpdate.Clear();
        SelectTargets(center, radiusChunks);
        bool waited;
        do
        {
            waited = false;
            StartBakes();
            foreach (var state in _chunks.Values)
            {
                if (state.Handle is null && !state.Failed && state.Bake is { } bake)
                {
                    waited = true;
                    ((IAsyncResult)bake).AsyncWaitHandle.WaitOne();
                }
            }

            CollectFinishedBakes();
            while (_world.PumpTileBuilds(64) > 0) { }
            MarkBuiltChunks();
        }
        while (_chunks.Count < _targetCount && waited);

        IsBusy = RefreshBusy();
    }

    public void Dispose()
    {
        var running = new List<Task>();
        foreach (var state in _chunks.Values)
        {
            state.Cancelled = true;
            if (state.Handle is not null)
                _world.RemoveTiles(state.Handle);
            else if (state.Bake is { IsCompleted: false } bake)
                running.Add(bake);
        }

        _chunks.Clear();
        _targets.Clear();
        IsBusy = false;
        try
        {
            // Cancelled bakes stop before the expensive step and never touch the cache, so this wait is short.
            _ = Task.WaitAll([.. running], TimeSpan.FromSeconds(30));
        }
        catch (AggregateException)
        {
            // A bake that already failed has nothing left to clean up.
        }
    }

    private void SelectTargets(GridChunkCoord center, int radiusChunks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radiusChunks);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)center.X, (uint)_width);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)center.Z, (uint)_height);
        radiusChunks = Math.Min(radiusChunks, Math.Max(_width, _height));
        var (min, max) = center.GetWindow(radiusChunks, _width, _height);
        _sortCenter = center;
        _targets.Clear();
        for (var z = min.Z; z <= max.Z; z++)
        for (var x = min.X; x <= max.X; x++)
            _targets.Add(new(x, z));

        _targetCount = Math.Min(_targets.Count, _maxResidentChunks);
        var capped = _targetCount < _targets.Count;
        if (capped)
            _targets.Sort(_nearestFirst);

        _scratch.Clear();
        foreach (var coord in _chunks.Keys)
        {
            if (coord.ChebyshevDistanceTo(center) > radiusChunks ||
                (capped && _nearestFirst(coord, _targets[_targetCount - 1]) > 0))
                _scratch.Add(coord);
        }

        foreach (var coord in _scratch)
        {
            var state = _chunks[coord];
            state.Cancelled = true;
            if (state.Handle is not null)
                _world.RemoveTiles(state.Handle);
            _chunks.Remove(coord);
        }
    }

    private void StartBakes()
    {
        if (_chunks.Count >= _targetCount)
            return;

        var running = 0;
        foreach (var state in _chunks.Values)
        {
            if (state.Handle is null && state.Bake is { IsCompleted: false })
                running++;
        }

        if (_targetCount == _targets.Count)
            _targets.Sort(_nearestFirst);
        for (var i = 0; i < _targetCount; i++)
        {
            if (running >= _maxConcurrentBakes)
                break;
            var coord = _targets[i];
            if (_chunks.ContainsKey(coord))
                continue;
            if (!IsNeighbourhoodSettled(coord))
                continue;

            var state = new ChunkState();
            state.Bake = StartBake(coord, state);
            _chunks[coord] = state;
            running++;
        }
    }

    protected abstract bool IsNeighbourhoodSettled(GridChunkCoord coord);

    /// <summary>Capture on the owner thread. The returned worker must only access immutable or private inputs.</summary>
    protected abstract Func<NavMeshGeometryBuilder> CaptureGeometry(GridChunkCoord coord);

    private Task<NavMeshTileSet> StartBake(GridChunkCoord coord, ChunkState state)
    {
        var build = CaptureGeometry(coord);
        return Task.Run(() => state.Cancelled ? NavMeshTileSet.Empty : BakeChunk(coord, build(), state));
    }

    private NavMeshTileSet BakeChunk(GridChunkCoord coord, NavMeshGeometryBuilder geometry, ChunkState state)
    {
        var settings = _settings;
        var cacheDirectory = _cacheDirectory;
        var min = new Vector2(coord.X * _chunkSize, coord.Z * _chunkSize);
        var size = new Vector2(_chunkSize);
        var salt = $"smoke-nav-{CacheFormat}-{_chunkSize}-{coord.X}-{coord.Z}-{settings.CellSize}-{settings.CellHeight}-{settings.AgentHeight}-" +
                   $"{settings.AgentRadius}-{settings.AgentMaxClimb}-{settings.AgentMaxSlopeDegrees}-{settings.TileSize}-" +
                   $"{settings.RegionMinSize}-{settings.RegionMergeSize}-{settings.EdgeMaxLen}-{settings.EdgeMaxError}-" +
                   $"{settings.VertsPerPoly}-{settings.DetailSampleDist}-{settings.DetailSampleMaxError}";
        var key = geometry.ComputeContentHash(salt);
        if (state.Cancelled)
            return NavMeshTileSet.Empty;

        if (cacheDirectory is not null && TryReadCache(cacheDirectory, key, out var cached))
        {
            state.FromCache = true;
            return cached;
        }

        var tiles = NavMeshWorld.BakeTiles(geometry, in settings, Vector2.Zero, min, size);
        if (cacheDirectory is not null && !state.Cancelled)
            TryWriteCache(cacheDirectory, key, tiles);
        return tiles;
    }

    private void CollectFinishedBakes()
    {
        foreach (var state in _chunks.Values)
        {
            if (state.Handle is not null || state.Failed || state.Bake is not { IsCompleted: true } bake)
                continue;

            state.Bake = null; // Release the task and baked buffers once committed.
            if (!bake.IsCompletedSuccessfully || state.Cancelled)
            {
                // Keep the failed entry so the chunk is not re-baked every frame; it retries after it leaves the radius.
                BakeFailures++;
                state.Failed = true;
                _ = bake.Exception;
                continue;
            }

            state.Handle = _world.AddTiles(bake.Result);
            if (state.FromCache)
                CacheHits++;
            else
                BakedChunks++;
        }
    }

    private void MarkBuiltChunks()
    {
        foreach (var (coord, state) in _chunks)
        {
            if (state.Handle is { PendingBuilds: 0 } && !state.Announced)
            {
                state.Announced = true;
                _builtThisUpdate.Add(coord);
            }
        }
    }

    private bool RefreshPendingBakes()
    {
        foreach (var state in _chunks.Values)
        {
            if (state.Handle is null && !state.Failed)
                return true;
        }

        return _world.PendingTileBuilds > 0;
    }

    private bool RefreshBusy() => _chunks.Count < _targetCount || RefreshPendingBakes();

    private bool TryReadCache(string directory, string key, out NavMeshTileSet tiles)
    {
        tiles = null!;
        try
        {
            var path = Path.Combine(directory, key + ".smnt");
            if (!File.Exists(path))
                return false;
            using var stream = File.OpenRead(path);
            if (stream.Length > _maxCacheEntryBytes)
            {
                Interlocked.Increment(ref _cacheReadFailures);
                return false;
            }
            var data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
            tiles = NavMeshTileSet.Read(data, _maxCacheEntryBytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Interlocked.Increment(ref _cacheReadFailures);
            return false;
        }
    }

    private void TryWriteCache(string directory, string key, NavMeshTileSet tiles)
    {
        try
        {
            if (tiles.SerializedSizeBytes > _maxCacheEntryBytes)
                return;
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, key + ".smnt");
            var temp = path + "." + Environment.CurrentManagedThreadId + ".tmp";
            File.WriteAllBytes(temp, tiles.ToArray());
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Interlocked.Increment(ref _cacheWriteFailures);
            // The cache is an optimization; a read-only or full disk just means the next visit bakes again.
        }
    }

    private sealed class ChunkState
    {
        public Task<NavMeshTileSet>? Bake;
        public NavMeshTileHandle? Handle;
        public volatile bool Cancelled;
        public bool FromCache;
        public bool Announced;
        public bool Failed;
    }
}
