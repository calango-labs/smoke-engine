using Smoke.Assets;
using Smoke.Assets.World;
using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Physics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace Smoke;

/// <summary>The objects of a cooked GLB world, or of one of its regions, held in memory to fill a <see cref="GameScene"/>. Not thread-safe.</summary>
/// <remarks>
/// Load it in <c>LoadAsync</c>, away from the game loop. Populating a scene that is already drawn uploads every new model on the next draws.
/// <see cref="AuthoredWorldRegions"/> loads the regions of a large world one by one.
/// </remarks>
public sealed class AuthoredWorld
{
    private const string VisibleKey = "visible";
    private const string CastsShadowKey = "castsShadow";
    private const string LodDistanceKey = "lodDistance";

    internal readonly record struct WorldObject(CookedRegionEntity Data, bool Visible, bool CastsShadow, float[] LodDistances);

    /// <summary>What an object added to the scene and the physics world.</summary>
    private record struct Placement(Entity Entity, PhysicsStaticId? Collider);

    private readonly string _indexPath;
    private readonly List<WorldObject> _objects;
    private readonly Dictionary<string, int> _indexById;
    private readonly Dictionary<string, MeshVisual> _visuals;
    private bool _populating;
    // One per object while populated.
    private Placement[]? _placements;
    private GameScene? _scene;
    private PhysicsWorld? _physics;

    internal AuthoredWorld(
        string indexPath,
        List<WorldObject> objects,
        Dictionary<string, int> indexById,
        Dictionary<string, MeshVisual> visuals)
    {
        _indexPath = indexPath;
        _objects = objects;
        _indexById = indexById;
        _visuals = visuals;
    }

    /// <summary>Reads the world index, every region and the assets they use on a worker thread.</summary>
    /// <param name="indexPath">Path of the cooked <c>world.smworld.json</c>.</param>
    /// <param name="cancellationToken">Checked between files.</param>
    /// <exception cref="FileNotFoundException">A cooked file is missing.</exception>
    /// <exception cref="InvalidDataException">A cooked file or object is invalid.</exception>
    public static Task<AuthoredWorld> LoadAsync(string indexPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexPath);
        var fullPath = Path.GetFullPath(indexPath);
        return Task.Run(() => AuthoredWorldRegions.Open(fullPath, cancellationToken).LoadAll(cancellationToken), cancellationToken);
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
        obj = _indexById.TryGetValue(semanticId, out var index) ? _objects[index].Data : null;
        return obj is not null;
    }

    /// <summary>Finds the scene entity of an object with a mesh and a semantic ID. False before <see cref="Populate"/> and once the object was removed.</summary>
    public bool TryGetEntity(string semanticId, out Entity entity)
    {
        ArgumentNullException.ThrowIfNull(semanticId);
        entity = _placements is { } placements && _indexById.TryGetValue(semanticId, out var index) ? placements[index].Entity : default;
        return entity.IsValid;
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
    /// The callbacks run for every object they apply to before anything is changed. A null argument, a disposed
    /// physics world, an invalid distance or a throwing callback leaves both untouched. Colliders are added first and
    /// removed again if one fails. The inputs of the scene are validated by then, so only a
    /// fatal error such as running out of memory can leave it partially filled.
    /// </para>
    /// </remarks>
    /// <param name="scene">The scene that receives the objects.</param>
    /// <param name="physics">
    /// Receives one static box or triangle mesh per selected collider, with its surface tag. The caller owns and disposes it.
    /// </param>
    /// <param name="hasStaticCollider">Selects the colliders to add. Null selects all. Unused without physics.</param>
    /// <param name="maxDrawDistance">
    /// Returns the <see cref="MeshVisual.MaxDrawDistance"/> of an object with a mesh, or zero to draw it at any distance. Null draws
    /// every object at any distance.
    /// </param>
    /// <exception cref="InvalidOperationException">Already populated without an <see cref="Unpopulate"/> since, or a rejected collider.</exception>
    public void Populate(GameScene scene, PhysicsWorld? physics = null, Predicate<CookedRegionEntity>? hasStaticCollider = null,
        Func<CookedRegionEntity, float>? maxDrawDistance = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (_placements is not null || _populating)
            throw new InvalidOperationException("The AuthoredWorld already fills a scene. Call Unpopulate first.");

        _populating = true;
        try
        {
            List<int>? solids = null;
            if (physics is not null)
            {
                solids = [];
                for (var i = 0; i < _objects.Count; i++)
                {
                    var data = _objects[i].Data;
                    if ((data.Collider is not null || data.HasMeshCollider) && (hasStaticCollider is null || hasStaticCollider(data)))
                        solids.Add(i);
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

            var placements = new Placement[_objects.Count];
            if (solids is not null)
                AddColliders(physics!, solids, placements);

            (_scene, _physics, _placements) = (scene, physics, placements);
            AddVisuals(scene, drawDistances, placements);
        }
        finally
        {
            _populating = false;
        }
    }

    /// <summary>
    /// Takes one object out of the scene and its collider out of the physics world, such as a crate that breaks.
    /// </summary>
    /// <returns>False if no populated object has the ID, or it was already removed.</returns>
    public bool Remove(string semanticId)
    {
        ArgumentNullException.ThrowIfNull(semanticId);
        return _placements is not null && _indexById.TryGetValue(semanticId, out var index) && Remove(index);
    }

    /// <summary>
    /// Takes every remaining object and collider out of the scene and physics world given to <see cref="Populate"/>, which can then be called again.
    /// Call it before disposing the physics world. Does nothing when not populated.
    /// </summary>
    /// <remarks>The models stay uploaded for later use. <see cref="GameScene.RemoveUnusedVisuals"/> releases them.</remarks>
    public void Unpopulate()
    {
        if (_placements is not { } placements)
            return;
        for (var i = 0; i < placements.Length; i++)
            Remove(i);
        (_scene, _physics, _placements) = (null, null, null);
    }

    private bool Remove(int index)
    {
        var (entity, collider) = _placements![index];
        if (collider is { } id)
            _physics!.RemoveStatic(id);
        _placements[index] = default;
        // The game may have taken the entity out of the scene itself.
        return entity.IsValid && _scene!.Remove(entity) || collider is not null;
    }

    private void AddColliders(PhysicsWorld physics, List<int> solids, Placement[] placements)
    {
        // Throws ObjectDisposedException for a disposed world, even with nothing to add.
        physics.RemoveStatics([]);

        var added = new PhysicsStaticId[solids.Count];
        var count = 0;
        try
        {
            for (; count < added.Length; count++)
            {
                var data = _objects[solids[count]].Data;
                if (data.HasMeshCollider)
                {
                    added[count] = AddMeshCollider(physics, data, _visuals[data.AssetHash!].Mesh);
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
                $"Could not add the collider of {Describe(_objects[solids[count]].Data)}; no colliders were kept.", ex);
        }
        for (var i = 0; i < added.Length; i++)
            placements[solids[i]].Collider = added[i];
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

    private void AddVisuals(GameScene scene, float[]? drawDistances, Placement[] placements)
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
            placements[i].Entity = entity;
        }
    }

    /// <summary>Checks everything the scene and physics will reject later, and returns the object with its authored properties.</summary>
    internal static WorldObject Validate(CookedRegionEntity data, string path, Dictionary<string, MeshVisual> visuals)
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

    private static string Describe(CookedRegionEntity data) => $"object '{data.EffectiveId}'";

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    // PhysicsWorld accepts the same tolerance; NaN and infinity fail the comparison.
    private static bool IsUnit(Quaternion q) => MathF.Abs(q.Length() - 1f) <= 1e-3f;
}
