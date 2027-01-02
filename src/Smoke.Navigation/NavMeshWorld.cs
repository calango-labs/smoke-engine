using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.TileCache;
using DotRecast.Detour.TileCache.Io.Compress;
using DotRecast.Recast;
using System.Buffers;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace Smoke.Navigation;

/// <summary>
/// Baked 3D navigation mesh supporting solo static worlds and tiled worlds with runtime dynamic obstacles.
/// Encapsulates DotRecast types behind Smoke's portable <see cref="System.Numerics"/> contracts.
/// </summary>
public sealed partial class NavMeshWorld
{
    public const string CookedExtension = ".smnav";
    private const uint CookedMagic = 0x564E4D53u; // "SMNV"
    public const uint CookedVersion = 2;
    private const uint MinSupportedCookedVersion = 1;
    private const int MaximumTileCount = 65536;
    private const int MaximumTileBytes = 16 * 1024 * 1024;

    private readonly DtNavMesh _navMesh;
    private readonly DtTileCache? _tileCache;
    private readonly SmokeTileCacheMeshProcess? _meshProcess;
    private readonly int _vertsPerPoly;

    private NavMeshWorld(
        DtNavMesh navMesh, DtTileCache? tileCache, bool isEmpty, int vertsPerPoly = 6,
        List<NavMeshGeometryBuilder.OffMeshLink>? streamingLinks = null,
        SmokeTileCacheMeshProcess? meshProcess = null)
    {
        _navMesh = navMesh;
        _tileCache = tileCache;
        _meshProcess = meshProcess;
        IsEmpty = isEmpty;
        _vertsPerPoly = vertsPerPoly;
        _streamingLinks = streamingLinks ?? [];
    }

    /// <summary>True when this world contains no walkable polygons.</summary>
    public bool IsEmpty { get; }

    /// <summary>True when built via <see cref="BuildTiled"/> and runtime obstacle cuts are enabled.</summary>
    public bool SupportsDynamicObstacles => _tileCache is not null;

    internal DtNavMesh RawNavMesh => _navMesh;

    /// <summary>Builds a single-tile static 3D NavMesh from the supplied triangle soup.</summary>
    /// <remarks>
    /// Runs on one thread. <see cref="BuildTiled"/> uses several and is faster on large maps: a town of the same quality took 0.8 s instead of 1.5 s.
    /// Use this one for small maps without obstacles that change.
    /// </remarks>
    public static NavMeshWorld BuildSolo(NavMeshGeometryBuilder geometry, in NavMeshBuildSettings settings)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        settings.Validate();
        if (geometry.IsEmpty)
            return CreateEmpty();

        var geom = geometry.CreateGeomProvider();
        var walkableAreaMod = new RcAreaModification(RcRecast.RC_WALKABLE_AREA);
        var cfg = new RcConfig(
            RcPartition.WATERSHED,
            settings.CellSize,
            settings.CellHeight,
            settings.AgentMaxSlopeDegrees,
            settings.AgentHeight,
            settings.AgentRadius,
            settings.AgentMaxClimb,
            settings.RegionMinSize,
            settings.RegionMergeSize,
            settings.EdgeMaxLen,
            settings.EdgeMaxError,
            settings.VertsPerPoly,
            settings.DetailSampleDist,
            settings.DetailSampleMaxError,
            filterLowHangingObstacles: true,
            filterLedgeSpans: true,
            filterWalkableLowHeightSpans: true,
            walkableAreaMod: walkableAreaMod,
            buildMeshDetail: true);

        var bcfg = new RcBuilderConfig(cfg, geom.GetMeshBoundsMin(), geom.GetMeshBoundsMax());
        var builder = new RcBuilder();
        var result = builder.Build(geom, bcfg, keepInterResults: false);
        var pmesh = result.Mesh;
        if (pmesh is null || pmesh.npolys == 0)
            return CreateEmpty();

        for (var i = 0; i < pmesh.npolys; i++)
        {
            if (pmesh.areas[i] == RcRecast.RC_WALKABLE_AREA)
                pmesh.areas[i] = (int)NavMeshArea.Walkable;
            pmesh.flags[i] = (int)NavMeshAreaExtensions.DefaultFlagsFor((NavMeshArea)pmesh.areas[i]);
        }

        var dmesh = result.MeshDetail;
        var createParams = new DtNavMeshCreateParams
        {
            verts = pmesh.verts,
            vertCount = pmesh.nverts,
            polys = pmesh.polys,
            polyAreas = pmesh.areas,
            polyFlags = pmesh.flags,
            polyCount = pmesh.npolys,
            nvp = pmesh.nvp,
            detailMeshes = dmesh?.meshes,
            detailVerts = dmesh?.verts,
            detailVertsCount = dmesh?.nverts ?? 0,
            detailTris = dmesh?.tris,
            detailTriCount = dmesh?.ntris ?? 0,
            walkableHeight = settings.AgentHeight,
            walkableRadius = settings.AgentRadius,
            walkableClimb = settings.AgentMaxClimb,
            bmin = pmesh.bmin,
            bmax = pmesh.bmax,
            cs = pmesh.cs,
            ch = pmesh.ch,
            buildBvTree = true,
        };
        ApplyOffMeshLinks(createParams, geometry.OffMeshLinks);

        var meshData = DtNavMeshBuilder.CreateNavMeshData(createParams);
        if (meshData is null)
            return CreateEmpty();

        var navMesh = new DtNavMesh();
        var status = navMesh.Init(meshData, settings.VertsPerPoly, DtTileFlags.DT_TILE_FREE_DATA);
        if (status.Failed())
            throw new InvalidOperationException($"Failed to initialize solo DtNavMesh (status {status.Value}).");

        return new NavMeshWorld(navMesh, tileCache: null, isEmpty: false);
    }

    /// <summary>Builds a tiled 3D NavMesh backed by <see cref="DtTileCache"/> for dynamic obstacles.</summary>
    public static NavMeshWorld BuildTiled(
        NavMeshGeometryBuilder geometry,
        in NavMeshBuildSettings settings,
        int maxObstacles = 64)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        settings.Validate();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxObstacles);
        if (geometry.IsEmpty)
            return CreateEmpty();

        var geom = geometry.CreateGeomProvider();
        var bmin = geom.GetMeshBoundsMin();
        var bmax = geom.GetMeshBoundsMax();

        RcRecast.CalcGridSize(bmin, bmax, settings.CellSize, out var gw, out var gh);
        var tileSize = settings.TileSize;
        var tw = Math.Max(1, (gw + tileSize - 1) / tileSize);
        var th = Math.Max(1, (gh + tileSize - 1) / tileSize);
        var cfg = CreateTileConfig(in settings);

        var maxTiles = Math.Max(64, DtUtils.NextPow2(tw * th * 4));
        var tcParams = new DtTileCacheParams
        {
            orig = bmin,
            cs = settings.CellSize,
            ch = settings.CellHeight,
            width = tileSize,
            height = tileSize,
            walkableHeight = settings.AgentHeight,
            walkableRadius = settings.AgentRadius,
            walkableClimb = settings.AgentMaxClimb,
            maxSimplificationError = settings.EdgeMaxError,
            maxTiles = maxTiles,
            maxObstacles = maxObstacles,
        };

        var nmParams = new DtNavMeshParams
        {
            orig = bmin,
            tileWidth = tileSize * settings.CellSize,
            tileHeight = tileSize * settings.CellSize,
            maxTiles = maxTiles,
            maxPolys = 4096,
        };

        var navMesh = new DtNavMesh();
        var initStatus = navMesh.Init(in nmParams, settings.VertsPerPoly);
        if (initStatus.Failed())
            throw new InvalidOperationException($"Failed to initialize tiled DtNavMesh (status {initStatus.Value}).");

        // cCompatibility = true selects FastLZ (compType 0) in DtTileCacheCompressorFactory.Shared.
        var storageParams = new DtTileCacheStorageParams(RcByteOrder.LITTLE_ENDIAN, true);
        var layerBuilder = new DtTileCacheLayerBuilder(DtTileCacheCompressorFactory.Shared);
        // Tiles rasterize independently, so the layer build runs on the worker threads (a 170 m patch is about 225 tiles and
        // took about 350 ms on one thread at start-up, 150 ms on 15). Tiles are added to the cache below in the builder's tile order either way.
        var threads = Math.Clamp(Environment.ProcessorCount - 1, 1, 16);
        var layerResults = layerBuilder.Build(geom, cfg, storageParams, threads, tw, th);

        var offMeshLinks = new List<NavMeshGeometryBuilder.OffMeshLink>(geometry.OffMeshLinks.Count);
        for (var i = 0; i < geometry.OffMeshLinks.Count; i++)
            offMeshLinks.Add(geometry.OffMeshLinks[i]);

        var meshProcess = new SmokeTileCacheMeshProcess(offMeshLinks);
        var tileCache = new DtTileCache(
            in tcParams,
            storageParams,
            navMesh,
            DtTileCacheFastLzCompressor.Shared,
            meshProcess);

        var hasAnyLayer = false;
        foreach (var result in layerResults)
        {
            foreach (var compressedLayer in result.layers)
            {
                var tileRef = tileCache.AddTile(compressedLayer, DtCompressedTileFlags.DT_COMPRESSEDTILE_FREE_DATA);
                if (tileRef != 0)
                {
                    tileCache.BuildNavMeshTile(tileRef);
                    hasAnyLayer = true;
                }
            }
        }

        return new NavMeshWorld(navMesh, tileCache, isEmpty: !hasAnyLayer, vertsPerPoly: settings.VertsPerPoly, streamingLinks: offMeshLinks, meshProcess: meshProcess);
    }

    /// <summary>
    /// Serializes a tiled NavMesh (<see cref="SupportsDynamicObstacles"/>) into a Zstandard-compressed
    /// <c>.smnav</c> binary stream so offline-cooked tiles can be loaded at runtime without Recast rasterization.
    /// </summary>
    public void SaveTiled(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var cache = RequireTileCache();

        using (var headerWriter = new BinaryWriter(destination, Encoding.UTF8, leaveOpen: true))
        {
            headerWriter.Write(CookedMagic);
            headerWriter.Write(CookedVersion);
            headerWriter.Flush();
        }

        using var zstd = new ZstandardStream(
            destination,
            new ZstandardCompressionOptions { Quality = 3, AppendChecksum = true },
            leaveOpen: true);
        using var writer = new BinaryWriter(zstd, Encoding.UTF8, leaveOpen: true);

        writer.Write(_vertsPerPoly);

        var tcParams = cache.GetParams();
        writer.Write(tcParams.orig.X);
        writer.Write(tcParams.orig.Y);
        writer.Write(tcParams.orig.Z);
        writer.Write(tcParams.cs);
        writer.Write(tcParams.ch);
        writer.Write(tcParams.width);
        writer.Write(tcParams.height);
        writer.Write(tcParams.walkableHeight);
        writer.Write(tcParams.walkableRadius);
        writer.Write(tcParams.walkableClimb);
        writer.Write(tcParams.maxSimplificationError);
        writer.Write(tcParams.maxTiles);
        writer.Write(tcParams.maxObstacles);

        var nmParams = _navMesh.GetParams();
        writer.Write(nmParams.orig.X);
        writer.Write(nmParams.orig.Y);
        writer.Write(nmParams.orig.Z);
        writer.Write(nmParams.tileWidth);
        writer.Write(nmParams.tileHeight);
        writer.Write(nmParams.maxTiles);
        writer.Write(nmParams.maxPolys);

        var totalSlots = cache.GetTileCount();
        var activeCount = 0;
        for (var i = 0; i < totalSlots; i++)
        {
            var tile = cache.GetTile(i);
            if (tile?.header is not null && tile.data is { Length: > 0 })
                activeCount++;
        }

        writer.Write(_streamingLinks.Count);
        for (var i = 0; i < _streamingLinks.Count; i++)
        {
            var link = _streamingLinks[i];
            writer.Write(link.Start.X);
            writer.Write(link.Start.Y);
            writer.Write(link.Start.Z);
            writer.Write(link.End.X);
            writer.Write(link.End.Y);
            writer.Write(link.End.Z);
            writer.Write(link.Radius);
            writer.Write(link.Bidirectional);
        }

        writer.Write(activeCount);
        for (var i = 0; i < totalSlots; i++)
        {
            var tile = cache.GetTile(i);
            if (tile?.header is null || tile.data is not { Length: > 0 })
                continue;
            writer.Write(tile.data.Length);
            writer.Write(tile.data);
        }

        writer.Flush();
    }

    /// <summary>Serializes this tiled NavMesh to a Zstandard-compressed <c>.smnav</c> byte array.</summary>
    public byte[] SaveTiledToBytes()
    {
        using var stream = new MemoryStream(4096);
        SaveTiled(stream);
        return stream.ToArray();
    }

    /// <summary>Loads a Zstandard-compressed <c>.smnav</c> tiled NavMesh from a byte span.</summary>
    public static NavMeshWorld LoadTiled(ReadOnlySpan<byte> bytes)
    {
        var rented = ArrayPool<byte>.Shared.Rent(bytes.Length);
        try
        {
            bytes.CopyTo(rented);
            using var stream = new MemoryStream(rented, 0, bytes.Length, writable: false);
            return LoadTiled(stream);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Loads a Zstandard-compressed <c>.smnav</c> tiled NavMesh from a stream.</summary>
    public static NavMeshWorld LoadTiled(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        uint version;
        using (var headerReader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true))
        {
            var magic = headerReader.ReadUInt32();
            if (magic != CookedMagic)
                throw new InvalidDataException($"Invalid cooked NavMesh magic 0x{magic:X8} (expected 0x{CookedMagic:X8}).");
            version = headerReader.ReadUInt32();
            if (version < MinSupportedCookedVersion || version > CookedVersion)
                throw new NotSupportedException($"Unsupported cooked NavMesh version {version}.");
        }

        using var zstd = new ZstandardStream(source, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new BinaryReader(zstd, Encoding.UTF8, leaveOpen: true);

        var vertsPerPoly = reader.ReadInt32();
        if (vertsPerPoly is < 3 or > 6)
            throw new InvalidDataException($"Invalid vertsPerPoly {vertsPerPoly} in cooked NavMesh.");

        var tcParams = new DtTileCacheParams
        {
            orig = new RcVec3f(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()),
            cs = reader.ReadSingle(),
            ch = reader.ReadSingle(),
            width = reader.ReadInt32(),
            height = reader.ReadInt32(),
            walkableHeight = reader.ReadSingle(),
            walkableRadius = reader.ReadSingle(),
            walkableClimb = reader.ReadSingle(),
            maxSimplificationError = reader.ReadSingle(),
            maxTiles = reader.ReadInt32(),
            maxObstacles = reader.ReadInt32(),
        };

        var nmParams = new DtNavMeshParams
        {
            orig = new RcVec3f(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()),
            tileWidth = reader.ReadSingle(),
            tileHeight = reader.ReadSingle(),
            maxTiles = reader.ReadInt32(),
            maxPolys = reader.ReadInt32(),
        };

        var loadedLinks = new List<NavMeshGeometryBuilder.OffMeshLink>();
        if (version >= 2)
        {
            var linkCount = reader.ReadInt32();
            if ((uint)linkCount > MaximumTileCount)
                throw new InvalidDataException($"Invalid off-mesh link count {linkCount} in cooked NavMesh.");
            loadedLinks.EnsureCapacity(linkCount);
            for (var i = 0; i < linkCount; i++)
            {
                var start = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                var end = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                var radius = reader.ReadSingle();
                var bidirectional = reader.ReadBoolean();
                loadedLinks.Add(new NavMeshGeometryBuilder.OffMeshLink(start, end, radius, bidirectional));
            }
        }

        var tileCount = reader.ReadInt32();
        if ((uint)tileCount > MaximumTileCount)
            throw new InvalidDataException($"Invalid tile count {tileCount} in cooked NavMesh.");

        var navMesh = new DtNavMesh();
        var initStatus = navMesh.Init(in nmParams, vertsPerPoly);
        if (initStatus.Failed())
            throw new InvalidOperationException($"Failed to initialize loaded DtNavMesh (status {initStatus.Value}).");

        var storageParams = new DtTileCacheStorageParams(RcByteOrder.LITTLE_ENDIAN, true);
        var meshProcess = new SmokeTileCacheMeshProcess(loadedLinks);
        var tileCache = new DtTileCache(
            in tcParams,
            storageParams,
            navMesh,
            DtTileCacheFastLzCompressor.Shared,
            meshProcess);

        var hasAnyLayer = false;
        for (var i = 0; i < tileCount; i++)
        {
            var dataLength = reader.ReadInt32();
            if (dataLength <= 0 || dataLength > MaximumTileBytes)
                throw new InvalidDataException($"Invalid tile byte length {dataLength} at tile {i}.");
            var tileData = reader.ReadBytes(dataLength);
            if (tileData.Length != dataLength)
                throw new EndOfStreamException($"Unexpected end of stream reading NavMesh tile {i}.");

            var tileRef = tileCache.AddTile(tileData, DtCompressedTileFlags.DT_COMPRESSEDTILE_FREE_DATA);
            if (tileRef != 0)
            {
                tileCache.BuildNavMeshTile(tileRef);
                hasAnyLayer = true;
            }
        }

        return new NavMeshWorld(navMesh, tileCache, isEmpty: !hasAnyLayer, vertsPerPoly: vertsPerPoly, streamingLinks: loadedLinks, meshProcess: meshProcess);
    }

    /// <summary>Registers a vertical cylinder obstacle that cuts walkable surface when updated. Pass its real size.</summary>
    /// <remarks>The cut is wider by <see cref="NavMeshBuildSettings.AgentRadius"/>, like the edge along walls, so that agents do not touch the obstacle.</remarks>
    public NavMeshObstacleId AddCylinderObstacle(Vector3 position, float radius, float height)
    {
        var cache = RequireTileCache();
        var handle = cache.AddObstacle(new RcVec3f(position.X, position.Y, position.Z), radius + cache.GetParams().walkableRadius, height);
        return new NavMeshObstacleId(handle);
    }

    /// <summary>Registers an oriented box obstacle (Y-yaw in radians) using half-extents. Pass its real size.</summary>
    /// <remarks>The cut is wider by <see cref="NavMeshBuildSettings.AgentRadius"/> on each side, like the edge along walls, so that agents do not touch the obstacle.</remarks>
    public NavMeshObstacleId AddBoxObstacle(Vector3 center, Vector3 halfExtents, float yRadians = 0f)
    {
        var cache = RequireTileCache();
        var margin = cache.GetParams().walkableRadius;
        var handle = cache.AddBoxObstacle(
            new RcVec3f(center.X, center.Y, center.Z),
            new RcVec3f(halfExtents.X + margin, halfExtents.Y, halfExtents.Z + margin),
            yRadians);
        return new NavMeshObstacleId(handle);
    }

    /// <summary>Schedules removal of a previously registered dynamic obstacle.</summary>
    public void RemoveObstacle(NavMeshObstacleId id)
    {
        if (!id.IsValid)
            return;
        RequireTileCache().RemoveObstacle(id.Value);
    }

    /// <summary>
    /// Pumps pending <see cref="DtTileCache"/> obstacle builds up to <paramref name="maxUpdates"/> dirty tiles.
    /// Returns <see langword="true"/> once all tiles are up to date.
    /// </summary>
    public bool UpdateDynamicObstacles(int maxUpdates = 8)
    {
        var cache = RequireTileCache();
        if (maxUpdates <= 0)
            return cache.Update();

        for (var i = 0; i < maxUpdates; i++)
        {
            if (cache.Update())
                return true;
        }
        return false;
    }

    /// <summary>Creates a reusable query workspace bound to this NavMesh.</summary>
    public NavMeshQuery CreateQuery(int maxNodes = 2048)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxNodes);
        return new NavMeshQuery(this, maxNodes);
    }

    private DtTileCache RequireTileCache() =>
        _tileCache ?? throw new InvalidOperationException("Dynamic obstacles require a tiled NavMesh built with NavMeshWorld.BuildTiled.");

    private static NavMeshWorld CreateEmpty()
    {
        var emptyParams = new DtNavMeshParams
        {
            orig = RcVec3f.Zero,
            tileWidth = 1f,
            tileHeight = 1f,
            maxTiles = 1,
            maxPolys = 1,
        };
        var navMesh = new DtNavMesh();
        _ = navMesh.Init(in emptyParams, 6);
        return new NavMeshWorld(navMesh, tileCache: null, isEmpty: true);
    }

    /// <summary>
    /// Copies off-mesh links into a tile's create params. Detour keeps a link only when one endpoint falls in the
    /// tile bounds, so every tile can receive the full list.
    /// </summary>
    private static void ApplyOffMeshLinks(DtNavMeshCreateParams param, IReadOnlyList<NavMeshGeometryBuilder.OffMeshLink> links)
    {
        var count = links.Count;
        if (count == 0)
            return;

        param.offMeshConCount = count;
        param.offMeshConVerts = new float[count * 6];
        param.offMeshConRad = new float[count];
        param.offMeshConDir = new int[count];
        param.offMeshConAreas = new int[count];
        param.offMeshConFlags = new int[count];
        param.offMeshConUserID = new int[count];
        for (var i = 0; i < count; i++)
        {
            var link = links[i];
            param.offMeshConVerts[i * 6] = link.Start.X;
            param.offMeshConVerts[i * 6 + 1] = link.Start.Y;
            param.offMeshConVerts[i * 6 + 2] = link.Start.Z;
            param.offMeshConVerts[i * 6 + 3] = link.End.X;
            param.offMeshConVerts[i * 6 + 4] = link.End.Y;
            param.offMeshConVerts[i * 6 + 5] = link.End.Z;
            param.offMeshConRad[i] = link.Radius;
            param.offMeshConDir[i] = link.Bidirectional ? 1 : 0;
            param.offMeshConAreas[i] = (int)NavMeshArea.JumpLink;
            param.offMeshConFlags[i] = (int)NavMeshFlags.Jump;
            param.offMeshConUserID[i] = i;
        }
    }

    private sealed class SmokeTileCacheMeshProcess(IReadOnlyList<NavMeshGeometryBuilder.OffMeshLink> links) : IDtTileCacheMeshProcess
    {
        private bool _dirty = true;
        private int _cachedCount;
        private float[]? _offMeshConVerts;
        private float[]? _offMeshConRad;
        private int[]? _offMeshConDir;
        private int[]? _offMeshConAreas;
        private int[]? _offMeshConFlags;
        private int[]? _offMeshConUserID;

        public void Invalidate() => Volatile.Write(ref _dirty, true);

        private void EnsureCache()
        {
            var count = links.Count;
            if (!Volatile.Read(ref _dirty) && count == _cachedCount)
                return;

            Volatile.Write(ref _dirty, false);
            _cachedCount = count;
            if (count == 0)
            {
                _offMeshConVerts = null;
                _offMeshConRad = null;
                _offMeshConDir = null;
                _offMeshConAreas = null;
                _offMeshConFlags = null;
                _offMeshConUserID = null;
                return;
            }

            _offMeshConVerts = new float[count * 6];
            _offMeshConRad = new float[count];
            _offMeshConDir = new int[count];
            _offMeshConAreas = new int[count];
            _offMeshConFlags = new int[count];
            _offMeshConUserID = new int[count];
            for (var i = 0; i < count; i++)
            {
                var link = links[i];
                _offMeshConVerts[i * 6] = link.Start.X;
                _offMeshConVerts[i * 6 + 1] = link.Start.Y;
                _offMeshConVerts[i * 6 + 2] = link.Start.Z;
                _offMeshConVerts[i * 6 + 3] = link.End.X;
                _offMeshConVerts[i * 6 + 4] = link.End.Y;
                _offMeshConVerts[i * 6 + 5] = link.End.Z;
                _offMeshConRad[i] = link.Radius;
                _offMeshConDir[i] = link.Bidirectional ? 1 : 0;
                _offMeshConAreas[i] = (int)NavMeshArea.JumpLink;
                _offMeshConFlags[i] = (int)NavMeshFlags.Jump;
                _offMeshConUserID[i] = i;
            }
        }

        public void Process(DtNavMeshCreateParams param)
        {
            for (var i = 0; i < param.polyCount; i++)
            {
                if (param.polyAreas[i] == DtTileCacheBuilder.DT_TILECACHE_WALKABLE_AREA)
                    param.polyAreas[i] = (int)NavMeshArea.Walkable;
                param.polyFlags[i] = (int)NavMeshAreaExtensions.DefaultFlagsFor((NavMeshArea)param.polyAreas[i]);
            }

            EnsureCache();
            if (_cachedCount > 0)
            {
                param.offMeshConCount = _cachedCount;
                param.offMeshConVerts = _offMeshConVerts;
                param.offMeshConRad = _offMeshConRad;
                param.offMeshConDir = _offMeshConDir;
                param.offMeshConAreas = _offMeshConAreas;
                param.offMeshConFlags = _offMeshConFlags;
                param.offMeshConUserID = _offMeshConUserID;
            }
        }
    }
}
