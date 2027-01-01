using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.TileCache;
using DotRecast.Detour.TileCache.Io.Compress;
using DotRecast.Recast;
using DotRecast.Recast.Geom;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace Smoke.Navigation;

/// <summary>
/// Pre-baked tile-cache layers for one rectangular region of the world, positioned on the streaming grid.
/// Produced by <see cref="NavMeshWorld.BakeTiles"/>, stored as a blob, and loaded back with <see cref="Read"/>.
/// </summary>
public sealed class NavMeshTileSet
{
    private const uint Magic = 0x544E4D53; // "SMNT"
    private const uint CompressedMagic = 0x5A4E4D53; // "SMNZ"
    private const int Version = 1;

    private readonly byte[][] _tiles;
    private readonly NavMeshGeometryBuilder.OffMeshLink[] _links;

    internal NavMeshTileSet(byte[][] tiles, NavMeshGeometryBuilder.OffMeshLink[] links)
    {
        _tiles = tiles;
        _links = links;
    }

    /// <summary>A set with no tiles and no links; adding it to a world is a no-op.</summary>
    public static NavMeshTileSet Empty { get; } = new([], []);

    public int TileCount => _tiles.Length;
    public int LinkCount => _links.Length;
    public bool IsEmpty => _tiles.Length == 0 && _links.Length == 0;
    internal byte[][] Tiles => _tiles;
    internal NavMeshGeometryBuilder.OffMeshLink[] Links => _links;

    /// <summary>Raw tile and link payload size, including the format header.</summary>
    public int SerializedSizeBytes
    {
        get
        {
            var size = 16L + _links.Length * 29L;
            foreach (var tile in _tiles)
                size += 4L + tile.Length;
            return checked((int)size);
        }
    }

    /// <summary>Serializes the set into a self-contained little-endian blob.</summary>
    public byte[] ToArray()
    {
        var size = SerializedSizeBytes;
        var bytes = new byte[size];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], _tiles.Length);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..], _links.Length);
        var offset = 16;
        foreach (var tile in _tiles)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span[offset..], tile.Length);
            tile.CopyTo(span[(offset + 4)..]);
            offset += 4 + tile.Length;
        }

        foreach (var link in _links)
        {
            WriteVector(span, ref offset, link.Start);
            WriteVector(span, ref offset, link.End);
            BinaryPrimitives.WriteSingleLittleEndian(span[offset..], link.Radius);
            span[offset + 4] = link.Bidirectional ? (byte)1 : (byte)0;
            offset += 5;
        }

        return bytes;
    }

    /// <summary>
    /// Serializes the tile set with Zstandard compression (<c>SMNZ</c>) when smaller than the raw <c>SMNT</c> payload.
    /// </summary>
    public byte[] ToCompressedArray()
    {
        var raw = ToArray();
        var maxCompressed = checked((int)ZstandardEncoder.GetMaxCompressedLength(raw.Length));
        var rented = ArrayPool<byte>.Shared.Rent(maxCompressed);
        try
        {
            if (ZstandardEncoder.TryCompress(raw, rented, out var written) && written + 12 < raw.Length)
            {
                var result = new byte[12 + written];
                var span = result.AsSpan();
                BinaryPrimitives.WriteUInt32LittleEndian(span, CompressedMagic);
                BinaryPrimitives.WriteInt32LittleEndian(span[4..], Version);
                BinaryPrimitives.WriteInt32LittleEndian(span[8..], raw.Length);
                rented.AsSpan(0, written).CopyTo(span[12..]);
                return result;
            }
            return raw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Parses a raw (<c>SMNT</c>) or Zstandard-compressed (<c>SMNZ</c>) blob written by this class.</summary>
    public static NavMeshTileSet Read(ReadOnlySpan<byte> bytes) => Read(bytes, int.MaxValue);

    /// <summary>Limits the raw payload before allocating the decompression buffer or materializing tiles.</summary>
    public static NavMeshTileSet Read(ReadOnlySpan<byte> bytes, int maxDecodedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDecodedBytes);
        if (bytes.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == CompressedMagic)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]) != Version)
                throw new InvalidDataException("Unsupported compressed NavMesh tile set version.");
            var rawLength = BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]);
            if (rawLength < 16 || rawLength > maxDecodedBytes || rawLength > 256 * 1024 * 1024)
                throw new InvalidDataException("Compressed NavMesh tile set length is out of range.");
            var rented = ArrayPool<byte>.Shared.Rent(rawLength);
            try
            {
                if (!ZstandardDecoder.TryDecompress(bytes[12..], rented.AsSpan(0, rawLength), out var written) || written != rawLength)
                    throw new InvalidDataException("NavMesh tile set Zstandard payload is corrupt.");
                return ReadRaw(rented.AsSpan(0, rawLength));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        if (bytes.Length > maxDecodedBytes)
            throw new InvalidDataException("Tile payload exceeds the configured limit.");
        return ReadRaw(bytes);
    }

    private static NavMeshTileSet ReadRaw(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]) != Version)
            throw new InvalidDataException("Not a NavMesh tile set (bad header).");

        var tileCount = BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]);
        var linkCount = BinaryPrimitives.ReadInt32LittleEndian(bytes[12..]);
        if (tileCount < 0 || linkCount < 0 || tileCount > 1 << 16 || linkCount > 1 << 16)
            throw new InvalidDataException("NavMesh tile set counts are out of range.");

        var offset = 16;
        var tiles = new byte[tileCount][];
        for (var i = 0; i < tileCount; i++)
        {
            if (offset + 4 > bytes.Length)
                throw new InvalidDataException("NavMesh tile set is truncated.");
            var length = BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);
            offset += 4;
            if (length < 0 || length > bytes.Length - offset)
                throw new InvalidDataException("NavMesh tile length is out of range.");
            tiles[i] = bytes.Slice(offset, length).ToArray();
            offset += length;
        }

        if ((long)offset + (long)linkCount * 29 > bytes.Length)
            throw new InvalidDataException("NavMesh tile set link table is truncated.");
        var links = new NavMeshGeometryBuilder.OffMeshLink[linkCount];
        for (var i = 0; i < linkCount; i++)
        {
            var start = ReadVector(bytes, ref offset);
            var end = ReadVector(bytes, ref offset);
            var radius = BinaryPrimitives.ReadSingleLittleEndian(bytes[offset..]);
            links[i] = new NavMeshGeometryBuilder.OffMeshLink(start, end, radius, bytes[offset + 4] != 0);
            offset += 5;
        }

        return new NavMeshTileSet(tiles, links);
    }

    private static void WriteVector(Span<byte> span, ref int offset, Vector3 value)
    {
        BinaryPrimitives.WriteSingleLittleEndian(span[offset..], value.X);
        BinaryPrimitives.WriteSingleLittleEndian(span[(offset + 4)..], value.Y);
        BinaryPrimitives.WriteSingleLittleEndian(span[(offset + 8)..], value.Z);
        offset += 12;
    }

    private static Vector3 ReadVector(ReadOnlySpan<byte> bytes, ref int offset)
    {
        var value = new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(bytes[offset..]),
            BinaryPrimitives.ReadSingleLittleEndian(bytes[(offset + 4)..]),
            BinaryPrimitives.ReadSingleLittleEndian(bytes[(offset + 8)..]));
        offset += 12;
        return value;
    }
}

/// <summary>Receipt for tiles added with <see cref="NavMeshWorld.AddTiles"/>; pass it back to unload them.</summary>
public sealed class NavMeshTileHandle
{
    internal NavMeshTileHandle(long[] tileRefs, NavMeshGeometryBuilder.OffMeshLink[] links)
    {
        TileRefs = tileRefs;
        Links = links;
    }

    internal long[] TileRefs { get; }
    internal NavMeshGeometryBuilder.OffMeshLink[] Links { get; }
    internal bool Removed { get; set; }

    /// <summary>Tiles still waiting for <see cref="NavMeshWorld.PumpTileBuilds"/>.</summary>
    public int PendingBuilds { get; internal set; }
}

public sealed partial class NavMeshWorld
{
    private readonly List<NavMeshGeometryBuilder.OffMeshLink> _streamingLinks;
    private readonly Queue<(NavMeshTileHandle Handle, long TileRef)> _pendingBuilds = new();
    private int _builtTileCount;

    /// <summary>Counts tile builds and unloads; callers that sized a query workspace re-prewarm when it changes.</summary>
    public int StructureVersion { get; private set; }

    /// <summary>Tiles queued by <see cref="AddTiles"/> that <see cref="PumpTileBuilds"/> has not built yet.</summary>
    public int PendingTileBuilds => _pendingBuilds.Count;

    /// <summary>Navigation tiles currently built and queryable.</summary>
    public int BuiltTileCount => _builtTileCount;

    /// <summary>World-space edge of one tile in meters (<c>TileSize * CellSize</c>).</summary>
    public static float TileWorldSize(in NavMeshBuildSettings settings) => settings.TileSize * settings.CellSize;

    /// <summary>
    /// Creates an empty tiled world whose tile grid starts at <paramref name="gridOriginXZ"/>. Tiles arrive and leave
    /// with <see cref="AddTiles"/> / <see cref="RemoveTiles"/>; at most <paramref name="maxResidentTiles"/> layers fit.
    /// </summary>
    public static NavMeshWorld CreateStreaming(
        Vector2 gridOriginXZ,
        in NavMeshBuildSettings settings,
        int maxResidentTiles,
        int maxObstacles = 64)
    {
        settings.Validate();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResidentTiles);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxObstacles);

        var maxTiles = DtUtils.NextPow2(maxResidentTiles);
        var origin = new RcVec3f(gridOriginXZ.X, 0f, gridOriginXZ.Y);
        var tileWorld = TileWorldSize(in settings);
        var nmParams = new DtNavMeshParams
        {
            orig = origin,
            tileWidth = tileWorld,
            tileHeight = tileWorld,
            maxTiles = maxTiles,
            maxPolys = 4096,
        };
        var tcParams = new DtTileCacheParams
        {
            orig = origin,
            cs = settings.CellSize,
            ch = settings.CellHeight,
            width = settings.TileSize,
            height = settings.TileSize,
            walkableHeight = settings.AgentHeight,
            walkableRadius = settings.AgentRadius,
            walkableClimb = settings.AgentMaxClimb,
            maxSimplificationError = settings.EdgeMaxError,
            maxTiles = maxTiles,
            maxObstacles = maxObstacles,
        };

        var navMesh = new DtNavMesh();
        var status = navMesh.Init(in nmParams, settings.VertsPerPoly);
        if (status.Failed())
            throw new InvalidOperationException($"Failed to initialize streaming DtNavMesh (status {status.Value}).");

        var links = new List<NavMeshGeometryBuilder.OffMeshLink>();
        var storageParams = new DtTileCacheStorageParams(RcByteOrder.LITTLE_ENDIAN, true);
        var meshProcess = new SmokeTileCacheMeshProcess(links);
        var tileCache = new DtTileCache(in tcParams, storageParams, navMesh, DtTileCacheFastLzCompressor.Shared,
            meshProcess);
        var world = new NavMeshWorld(navMesh, tileCache, isEmpty: false, settings.VertsPerPoly, links, meshProcess);
        return world;
    }

    /// <summary>
    /// Bakes the tiles covering the square or rectangle <paramref name="regionMinXZ"/> + <paramref name="regionSizeXZ"/>
    /// on the grid that starts at <paramref name="gridOriginXZ"/>. The region must sit on tile boundaries.
    /// <paramref name="geometry"/> should reach a little past the region (at least the agent radius) so tile edges
    /// erode correctly; pure function of its inputs, safe to run on a worker thread.
    /// </summary>
    public static NavMeshTileSet BakeTiles(
        NavMeshGeometryBuilder geometry,
        in NavMeshBuildSettings settings,
        Vector2 gridOriginXZ,
        Vector2 regionMinXZ,
        Vector2 regionSizeXZ)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        settings.Validate();

        var tileWorld = TileWorldSize(in settings);
        var firstX = AlignedTileIndex((regionMinXZ.X - gridOriginXZ.X) / tileWorld, nameof(regionMinXZ));
        var firstZ = AlignedTileIndex((regionMinXZ.Y - gridOriginXZ.Y) / tileWorld, nameof(regionMinXZ));
        var tilesX = AlignedTileIndex(regionSizeXZ.X / tileWorld, nameof(regionSizeXZ));
        var tilesZ = AlignedTileIndex(regionSizeXZ.Y / tileWorld, nameof(regionSizeXZ));
        if (tilesX <= 0 || tilesZ <= 0)
            throw new ArgumentOutOfRangeException(nameof(regionSizeXZ), "Region must cover at least one tile.");

        var regionMax = regionMinXZ + regionSizeXZ;
        var links = new List<NavMeshGeometryBuilder.OffMeshLink>();
        foreach (var link in geometry.OffMeshLinks)
        {
            if (link.Start.X >= regionMinXZ.X && link.Start.X < regionMax.X &&
                link.Start.Z >= regionMinXZ.Y && link.Start.Z < regionMax.Y)
                links.Add(link);
        }

        if (geometry.IsEmpty)
            return new NavMeshTileSet([], [.. links]);

        var inner = geometry.CreateGeomProvider();
        var innerMin = inner.GetMeshBoundsMin();
        var innerMax = inner.GetMeshBoundsMax();
        var geom = new FixedBoundsGeometry(
            inner,
            new RcVec3f(regionMinXZ.X, innerMin.Y, regionMinXZ.Y),
            new RcVec3f(regionMax.X, innerMax.Y, regionMax.Y));

        var cfg = CreateTileConfig(in settings);
        var storageParams = new DtTileCacheStorageParams(RcByteOrder.LITTLE_ENDIAN, true);
        var layerBuilder = new DtTileCacheLayerBuilder(DtTileCacheCompressorFactory.Shared);
        var results = layerBuilder.Build(geom, cfg, storageParams, threads: 1, tilesX, tilesZ);

        var tiles = new List<byte[]>();
        foreach (var result in results)
        {
            foreach (var layer in result.layers)
            {
                var copy = (byte[])layer.Clone();
                ShiftTileCoordinates(copy, firstX, firstZ);
                tiles.Add(copy);
            }
        }

        return new NavMeshTileSet([.. tiles], [.. links]);
    }

    /// <summary>
    /// Registers a baked set with the tile cache and queues its tiles for building. Call <see cref="PumpTileBuilds"/>
    /// to make them walkable; the off-mesh links of the set apply as the tiles build.
    /// </summary>
    public NavMeshTileHandle AddTiles(NavMeshTileSet tiles)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        var cache = RequireTileCache();
        _streamingLinks.AddRange(tiles.Links);
        if (tiles.Links.Length > 0)
            _meshProcess?.Invalidate();

        var refs = new List<long>(tiles.TileCount);
        foreach (var data in tiles.Tiles)
        {
            var tileRef = cache.AddTile(data, flags: 0);
            if (tileRef != 0)
                refs.Add(tileRef);
        }

        var handle = new NavMeshTileHandle([.. refs], tiles.Links) { PendingBuilds = refs.Count };
        foreach (var tileRef in handle.TileRefs)
            _pendingBuilds.Enqueue((handle, tileRef));
        return handle;
    }

    /// <summary>Builds up to <paramref name="maxTiles"/> queued tiles; returns the number still waiting.</summary>
    public int PumpTileBuilds(int maxTiles = 8)
    {
        var cache = RequireTileCache();
        var built = 0;
        while (built < maxTiles && _pendingBuilds.TryDequeue(out var pending))
        {
            if (pending.Handle.Removed)
                continue;
            cache.BuildNavMeshTile(pending.TileRef);
            pending.Handle.PendingBuilds--;
            _builtTileCount++;
            built++;
        }

        if (built > 0)
            StructureVersion++;
        return _pendingBuilds.Count;
    }

    /// <summary>Unloads the tiles and links of a previously added set. Safe on tiles that never finished building.</summary>
    public void RemoveTiles(NavMeshTileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (handle.Removed)
            return;

        var cache = RequireTileCache();
        // Drain pending obstacle requests and tile rebuilds while every referenced tile still has a matching salt;
        // DtTileCache.RemoveTile increments the slot salt without purging queued updates.
        while (!cache.Update()) { }

        var builtInHandle = handle.TileRefs.Length - handle.PendingBuilds;
        handle.Removed = true;
        foreach (var tileRef in handle.TileRefs)
        {
            // The tile cache keeps only the compressed layer; the built navigation tile is dropped separately.
            if (cache.GetTileByRef(tileRef) is { } compressed)
            {
                var header = compressed.header;
                var builtRef = _navMesh.GetTileRefAt(header.tx, header.ty, header.tlayer);
                if (builtRef != 0)
                    _ = _navMesh.RemoveTile(builtRef);
            }

            cache.RemoveTile(tileRef);
        }

        PruneStaleObstacleTileRefs(cache);

        foreach (var link in handle.Links)
            _streamingLinks.Remove(link);
        if (handle.Links.Length > 0)
            _meshProcess?.Invalidate();

        _builtTileCount -= builtInHandle;
        StructureVersion++;
    }

    private static void PruneStaleObstacleTileRefs(DtTileCache cache)
    {
        var obstacleCount = cache.GetObstacleCount();
        for (var i = 0; i < obstacleCount; i++)
        {
            var obstacle = cache.GetObstacle(i);
            if (obstacle is null)
                continue;

            PruneStaleTileRefs(cache, obstacle.touched);
            PruneStaleTileRefs(cache, obstacle.pending);
        }
    }

    private static void PruneStaleTileRefs(DtTileCache cache, List<long> refs)
    {
        for (var i = refs.Count - 1; i >= 0; i--)
        {
            if (cache.GetTileByRef(refs[i]) is null)
                refs.RemoveAt(i);
        }
    }

    private static int AlignedTileIndex(float value, string parameterName)
    {
        var rounded = MathF.Round(value);
        if (MathF.Abs(value - rounded) > 1e-3f)
            throw new ArgumentException($"Value {value} is not aligned to the tile grid.", parameterName);
        return (int)rounded;
    }

    /// <summary>Layer headers store tile coordinates relative to the baked region; shift them onto the world grid.</summary>
    private static void ShiftTileCoordinates(byte[] layer, int deltaX, int deltaZ)
    {
        const int txOffset = 8;
        const int tzOffset = 12;
        var span = layer.AsSpan();
        if (span.Length < 20 || BinaryPrimitives.ReadInt32LittleEndian(span) != DtTileCacheLayerHeader.DT_TILECACHE_MAGIC)
            throw new InvalidDataException("Tile layer has an unexpected header.");

        BinaryPrimitives.WriteInt32LittleEndian(span[txOffset..], BinaryPrimitives.ReadInt32LittleEndian(span[txOffset..]) + deltaX);
        BinaryPrimitives.WriteInt32LittleEndian(span[tzOffset..], BinaryPrimitives.ReadInt32LittleEndian(span[tzOffset..]) + deltaZ);
    }

    private static RcConfig CreateTileConfig(in NavMeshBuildSettings settings)
    {
        var border = RcConfig.CalcBorder(settings.AgentRadius, settings.CellSize);
        var minRegionAreaWorld = settings.RegionMinSize * settings.RegionMinSize * settings.CellSize * settings.CellSize;
        var mergeRegionAreaWorld = settings.RegionMergeSize * settings.RegionMergeSize * settings.CellSize * settings.CellSize;
        return new RcConfig(
            useTiles: true,
            tileSizeX: settings.TileSize,
            tileSizeZ: settings.TileSize,
            borderSize: border,
            partition: RcPartition.WATERSHED,
            cellSize: settings.CellSize,
            cellHeight: settings.CellHeight,
            agentMaxSlope: settings.AgentMaxSlopeDegrees,
            agentHeight: settings.AgentHeight,
            agentRadius: settings.AgentRadius,
            agentMaxClimb: settings.AgentMaxClimb,
            minRegionArea: minRegionAreaWorld,
            mergeRegionArea: mergeRegionAreaWorld,
            edgeMaxLen: settings.EdgeMaxLen,
            edgeMaxError: settings.EdgeMaxError,
            vertsPerPoly: settings.VertsPerPoly,
            detailSampleDist: settings.DetailSampleDist,
            detailSampleMaxError: settings.DetailSampleMaxError,
            filterLowHangingObstacles: true,
            filterLedgeSpans: true,
            filterWalkableLowHeightSpans: true,
            walkableAreaMod: new RcAreaModification(RcRecast.RC_WALKABLE_AREA),
            buildMeshDetail: true);
    }

    /// <summary>Delegates to a geometry provider but reports fixed bounds, pinning the tile grid to the world grid.</summary>
    private sealed class FixedBoundsGeometry(IRcInputGeomProvider inner, RcVec3f boundsMin, RcVec3f boundsMax) : IRcInputGeomProvider
    {
        public RcTriMesh GetMesh() => inner.GetMesh();
        public RcVec3f GetMeshBoundsMin() => boundsMin;
        public RcVec3f GetMeshBoundsMax() => boundsMax;
        public IEnumerable<RcTriMesh> Meshes() => inner.Meshes();
        public void AddConvexVolume(RcConvexVolume convexVolume) => inner.AddConvexVolume(convexVolume);
        public IList<RcConvexVolume> ConvexVolumes() => inner.ConvexVolumes();
        public List<RcOffMeshConnection> GetOffMeshConnections() => inner.GetOffMeshConnections();

        public void AddOffMeshConnection(RcVec3f start, RcVec3f end, float radius, bool bidir, int area, int flags) =>
            inner.AddOffMeshConnection(start, end, radius, bidir, area, flags);

        public void RemoveOffMeshConnections(Predicate<RcOffMeshConnection> filter) => inner.RemoveOffMeshConnections(filter);
    }
}
