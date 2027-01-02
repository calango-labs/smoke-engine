using Smoke.Assets;
using Smoke.Assets.World;
using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Physics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text.Json;

namespace Smoke;

/// <summary>A cooked GLB world held in memory, ready to fill one <see cref="GameScene"/>. Not thread-safe.</summary>
/// <remarks>Load it in <c>LoadAsync</c> and populate it before the scene is sealed.</remarks>
public sealed class AuthoredWorld
{
    private const string VisibleKey = "visible";
    private const string CastsShadowKey = "castsShadow";
    private const string LodDistanceKey = "lodDistance";

    private readonly record struct WorldObject(CookedRegionEntity Data, bool Visible, bool CastsShadow, float[] LodDistances);

    private readonly string _indexPath;
    private readonly List<WorldObject> _objects;
    private readonly Dictionary<string, CookedRegionEntity> _byId;
    private readonly Dictionary<string, MeshVisual> _visuals;
    private readonly Dictionary<string, Entity> _entities = new(StringComparer.Ordinal);
    private bool _populating;
    private bool _populated;

    private AuthoredWorld(
        string indexPath,
        List<WorldObject> objects,
        Dictionary<string, CookedRegionEntity> byId,
        Dictionary<string, MeshVisual> visuals)
    {
        _indexPath = indexPath;
        _objects = objects;
        _byId = byId;
        _visuals = visuals;
    }

    /// <summary>Reads the world index, every region and every shared asset on a worker thread.</summary>
    /// <param name="indexPath">Path of the cooked <c>world.smworld.json</c>.</param>
    /// <param name="cancellationToken">Checked between files.</param>
    /// <exception cref="FileNotFoundException">A cooked file is missing.</exception>
    /// <exception cref="InvalidDataException">A cooked file or object is invalid.</exception>
    public static Task<AuthoredWorld> LoadAsync(string indexPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexPath);
        var fullPath = Path.GetFullPath(indexPath);
        return Task.Run(() => Load(fullPath, cancellationToken), cancellationToken);
    }

    /// <summary>Returns the object with this semantic ID, from any region.</summary>
    /// <exception cref="KeyNotFoundException">No object has the ID.</exception>
    public CookedRegionEntity GetObject(string semanticId) =>
        TryGetObject(semanticId, out var obj)
            ? obj
            : throw new KeyNotFoundException($"No object with semantic ID '{semanticId}' in cooked world '{_indexPath}'.");

    public bool TryGetObject(string semanticId, [NotNullWhen(true)] out CookedRegionEntity? obj)
    {
        ArgumentNullException.ThrowIfNull(semanticId);
        return _byId.TryGetValue(semanticId, out obj);
    }

    /// <summary>Finds the scene entity of an object with a mesh and a semantic ID. False before <see cref="Populate"/>.</summary>
    public bool TryGetEntity(string semanticId, out Entity entity)
    {
        ArgumentNullException.ThrowIfNull(semanticId);
        return _entities.TryGetValue(semanticId, out entity);
    }

    /// <summary>Adds every mesh object to <paramref name="scene"/> and its cooked colliders to <paramref name="physics"/>.</summary>
    /// <remarks>
    /// <para>Objects whose model was cooked with levels of detail switch between them as <see cref="StaticModelVisuals.ToVisual"/> describes.</para>
    /// <para>
    /// Transforms are baked to world space, so children do not follow a parent that moves. An object whose boolean
    /// <c>visible</c> extra is false is added hidden and keeps its collider. One whose boolean <c>castsShadow</c> extra is false casts none.
    /// </para>
    /// <para>
    /// The numeric extras <c>lodDistance1</c> and <c>lodDistance2</c> set the <see cref="MeshVisual.LodDistances"/> of an object, in metres
    /// and in the order of the levels its model has. An object sets them for every level or for none. Distances beyond the last level are ignored.
    /// </para>
    /// <para>
    /// The callbacks run for every object they apply to before anything is changed. A null argument, a sealed scene, a disposed
    /// physics world, an invalid distance or a throwing callback leaves both untouched. Colliders are added first and
    /// removed again if one fails. The scene cannot remove entities: its inputs are validated by then, so only a
    /// fatal error such as running out of memory can leave it partially filled.
    /// </para>
    /// </remarks>
    /// <param name="scene">An unsealed scene.</param>
    /// <param name="physics">
    /// Receives one static box or triangle mesh per selected collider, with its surface tag. The caller owns and disposes it.
    /// </param>
    /// <param name="hasStaticCollider">Selects the colliders to add. Null selects all. Unused without physics.</param>
    /// <param name="maxDrawDistance">
    /// Returns the <see cref="MeshVisual.MaxDrawDistance"/> of an object with a mesh, or zero to draw it at any distance. Null draws
    /// every object at any distance.
    /// </param>
    /// <exception cref="InvalidOperationException">Already populated, sealed scene or a rejected collider.</exception>
    public void Populate(GameScene scene, PhysicsWorld? physics = null, Predicate<CookedRegionEntity>? hasStaticCollider = null,
        Func<CookedRegionEntity, float>? maxDrawDistance = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (_populated || _populating)
            throw new InvalidOperationException("An AuthoredWorld can only be populated once.");

        _populating = true;
        try
        {
            List<CookedRegionEntity>? solids = null;
            if (physics is not null)
            {
                solids = [];
                foreach (var item in _objects)
                {
                    if ((item.Data.Collider is not null || item.Data.HasMeshCollider) && (hasStaticCollider is null || hasStaticCollider(item.Data)))
                        solids.Add(item.Data);
                }
            }

            float[]? drawDistances = null;
            if (maxDrawDistance is not null)
            {
                drawDistances = new float[_objects.Count];
                for (var i = 0; i < drawDistances.Length; i++)
                {
                    if (_objects[i].Data.AssetHash is null)
                        continue;
                    drawDistances[i] = maxDrawDistance(_objects[i].Data);
                    ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(drawDistances[i], nameof(maxDrawDistance));
                }
            }

            // Checked after the callbacks, which are caller code.
            if (scene.IsSealed)
                throw new InvalidOperationException("Populate the scene during Load, before it is sealed.");

            if (solids is not null)
                AddColliders(physics!, solids, _visuals);

            _populated = true;
            AddVisuals(scene, drawDistances);
        }
        finally
        {
            _populating = false;
        }
    }

    private static void AddColliders(PhysicsWorld physics, List<CookedRegionEntity> solids,
        Dictionary<string, MeshVisual> visuals)
    {
        // Throws ObjectDisposedException for a disposed world, even with nothing to add.
        physics.RemoveStatics([]);

        var added = new PhysicsStaticId[solids.Count];
        var count = 0;
        try
        {
            for (; count < added.Length; count++)
            {
                var data = solids[count];
                if (data.HasMeshCollider)
                {
                    added[count] = AddMeshCollider(physics, data, visuals[data.AssetHash!].Mesh);
                }
                else
                {
                    var box = data.Collider!;
                    added[count] = physics.AddStaticBox(box.Size, box.Center, box.Orientation.Value);
                    if (data.SurfaceTag != 0)
                        physics.SetStaticSurfaceTag(added[count], data.SurfaceTag);
                }
            }
        }
        catch (Exception ex)
        {
            physics.RemoveStatics(added.AsSpan(0, count));
            throw new InvalidOperationException(
                $"Could not add the collider of {Describe(solids[count])}; no colliders were kept.", ex);
        }
    }

    // Validate rejects reflected scales, so scaling the vertices keeps the winding.
    private static PhysicsStaticId AddMeshCollider(PhysicsWorld physics, CookedRegionEntity data, MeshData mesh)
    {
        var source = mesh.Vertices.Span;
        Vector3 scale = data.WorldScale;
        var vertices = new Vector3[source.Length];
        for (var i = 0; i < vertices.Length; i++)
            vertices[i] = new Vector3(source[i].X, source[i].Y, source[i].Z) * scale;
        return physics.AddStaticMesh(vertices, mesh.Indices.Span, data.WorldPosition, data.WorldRotation.Value,
            surfaceTag: data.SurfaceTag);
    }

    private void AddVisuals(GameScene scene, float[]? drawDistances)
    {
        for (var i = 0; i < _objects.Count; i++)
        {
            var (data, visible, castsShadow, lodDistances) = _objects[i];
            if (data.AssetHash is null)
                continue;

            var visual = _visuals[data.AssetHash] with { CastsShadow = castsShadow, LodDistances = lodDistances };
            if (drawDistances is not null)
                visual = visual with { MaxDrawDistance = drawDistances[i] };
            var entity = scene.Add(visual, data.WorldPosition);
            entity.Orientation = data.WorldRotation.Value;
            entity.Scale = data.WorldScale;
            entity.Visible = visible;
            if (!string.IsNullOrWhiteSpace(data.SemanticId))
                _entities.Add(data.SemanticId, entity);
        }
    }

    private static AuthoredWorld Load(string indexPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var index = Read(indexPath, "index", CookedWorldIndex.Load);
        var root = Path.GetDirectoryName(indexPath)!;

        var visuals = new Dictionary<string, MeshVisual>(StringComparer.Ordinal);
        var textures = new Dictionary<string, RgbaTextureImage>(StringComparer.Ordinal);
        foreach (var shared in index.SharedAssets)
        {
            ct.ThrowIfCancellationRequested();
            var path = index.ResolveSafePath(root, shared.AssetRelativePath);
            var asset = Read(path, "asset", file => StaticModelAsset.LoadCooked(file, textures));
            visuals.Add(shared.AssetHash, asset.ToVisual());
        }

        var objects = new List<WorldObject>();
        var byId = new Dictionary<string, CookedRegionEntity>(StringComparer.Ordinal);
        var regionById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in index.Regions)
        {
            ct.ThrowIfCancellationRequested();
            var path = index.ResolveSafePath(root, entry.PayloadRelativePath);
            var region = Read(path, "region", CookedWorldRegion.Load);
            if (!string.Equals(region.RegionId, entry.RegionId, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Cooked region '{path}' has id '{region.RegionId}' but the index expects '{entry.RegionId}'.");

            foreach (var data in region.Entities)
            {
                objects.Add(Validate(data, path, visuals));

                if (string.IsNullOrWhiteSpace(data.SemanticId))
                    continue;
                if (!byId.TryAdd(data.SemanticId, data))
                    throw new InvalidDataException(
                        $"Semantic ID '{data.SemanticId}' is duplicated in regions '{regionById[data.SemanticId]}' " +
                        $"and '{region.RegionId}' ('{path}').");
                regionById.Add(data.SemanticId, region.RegionId);
            }
        }

        ct.ThrowIfCancellationRequested();
        return new AuthoredWorld(indexPath, objects, byId, visuals);
    }

    /// <summary>Checks everything the scene and physics will reject later, and returns the object with its authored properties.</summary>
    private static WorldObject Validate(CookedRegionEntity data, string path, Dictionary<string, MeshVisual> visuals)
    {
        var rotation = data.WorldRotation.Value;
        Vector3 position = data.WorldPosition, scale = data.WorldScale;
        if (!IsFinite(position) || !IsUnit(rotation) || !IsFinite(scale))
            throw Invalid("has a non-finite or non-unit world transform");

        if (data.AssetHash is not null)
        {
            if (scale.X <= 0f || scale.Y <= 0f || scale.Z <= 0f)
                throw Invalid($"has a non-positive or reflected world scale {scale}");
            if (!visuals.ContainsKey(data.AssetHash))
                throw Invalid($"references asset '{data.AssetHash}', which is missing from the index");
        }

        if (data.Collider is { } box)
        {
            Vector3 center = box.Center, size = box.Size;
            if (!IsFinite(center) || !IsFinite(size) || size.X <= 0f || size.Y <= 0f || size.Z <= 0f ||
                !IsFinite(center - size * 0.5f) || !IsFinite(center + size * 0.5f) ||
                !IsUnit(box.Orientation.Value))
                throw Invalid("has an invalid collider box");
        }

        if (data.HasMeshCollider && (data.AssetHash is null || data.Collider is not null))
            throw Invalid("has a mesh collider without a mesh, or both a mesh and a box collider");

        return new WorldObject(data, ReadBoolean(VisibleKey), ReadBoolean(CastsShadowKey), ReadLodDistances());

        CookedExtraProperty? Find(string key) => Array.Find(data.Extras ?? [], extra => extra is not null && extra.Key == key);

        bool ReadBoolean(string key) => Find(key) switch
        {
            null => true,
            { Kind: "boolean", BooleanValue: bool value } => value,
            _ => throw Invalid($"has a non-boolean '{key}' property")
        };

        float[] ReadLodDistances()
        {
            var distances = new List<float>();
            while (Find($"{LodDistanceKey}{distances.Count + 1}") is { } extra)
            {
                var distance = (float)(extra.NumberValue ?? double.NaN);
                if (!float.IsFinite(distance) || distance <= (distances.Count == 0 ? 0f : distances[^1]))
                    throw Invalid($"has a '{extra.Key}' property that is not a positive number above the one of the previous level");
                distances.Add(distance);
            }
            var levels = data.AssetHash is null ? 0 : visuals[data.AssetHash].Lods.Length;
            var isAuthored = Array.Exists(data.Extras ?? [], static extra => extra?.Key.StartsWith(LodDistanceKey, StringComparison.Ordinal) == true);
            if (isAuthored && distances.Count < levels)
                throw Invalid($"needs '{LodDistanceKey}1' to '{LodDistanceKey}{levels}', because its model has {levels} simpler levels");
            return [.. distances.Take(levels)];
        }

        InvalidDataException Invalid(string problem) => new($"Cooked region '{path}': {Describe(data)} {problem}.");
    }

    private static T Read<T>(string path, string kind, Func<string, T> load)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Cooked world {kind} file '{path}' was not found.", path);
        try
        {
            return load(path);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or EndOfStreamException
            or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException($"Cooked world {kind} file '{path}' is invalid: {ex.Message}", ex);
        }
    }

    private static string Describe(CookedRegionEntity data) => $"object '{data.EffectiveId}'";

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    // PhysicsWorld accepts the same tolerance; NaN and infinity fail the comparison.
    private static bool IsUnit(Quaternion q) => MathF.Abs(q.Length() - 1f) <= 1e-3f;
}
