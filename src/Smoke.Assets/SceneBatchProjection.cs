using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>CPU model bindings and world poses for an authored scene.</summary>
public sealed class SceneBatchProjection
{
    private static readonly StringComparer ModelPaths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly ViewportMeshInstance Hidden = new(Vector3.Zero, Quaternion.Identity, Vector3.One) { Visible = false };
    private readonly ModelBatch[] _models;
    private readonly EntityProjection[] _entities;
    private readonly SceneWorldBox[] _colliders;
    private readonly string?[] _paths;

    public sealed class ModelBatch
    {
        internal ModelBatch(StaticModelAsset asset, int[] entityIndices)
        {
            Asset = asset;
            EntityIndices = entityIndices;
            Bounds = GetBounds(asset.Mesh);
        }

        public StaticModelAsset Asset { get; }
        public ReadOnlyMemory<int> EntityIndices { get; }
        public BoundingBox3 Bounds { get; }
    }

    public readonly record struct EntityProjection(Matrix4x4 World, ViewportMeshInstance Pose, MeshData? BakedMesh, BoundingBox3 Bounds);

    public ReadOnlySpan<ModelBatch> Models => _models;
    public ReadOnlySpan<EntityProjection> Entities => _entities;
    public ReadOnlySpan<SceneWorldBox> Colliders => _colliders;
    public BoundingBox3 Bounds { get; }
    public int InstanceCount { get; }

    public static SceneBatchProjection Create(SceneDocument document, Func<string, StaticModelAsset>? loadModel = null)
    {
        loadModel ??= StaticModelAsset.Load;
        var (transforms, colliders) = document.ProjectWorld();
        var paths = new string?[document.Entities.Length];
        var groups = new Dictionary<string, List<int>>(ModelPaths);
        for (var index = 0; index < paths.Length; index++)
        {
            if (document.Entities[index].Model is not { } path)
                continue;
            path = Path.GetFullPath(path);
            paths[index] = path;
            if (!groups.TryGetValue(path, out var indices))
                groups.Add(path, indices = []);
            indices.Add(index);
        }
        if (groups.Count == 0)
            throw new InvalidDataException("Add a model before previewing this scene.");

        var groupList = groups.ToArray();
        var models = new ModelBatch[groupList.Length];
        Parallel.For(0, groupList.Length, i =>
        {
            var group = groupList[i];
            models[i] = new ModelBatch(loadModel(group.Key), group.Value.ToArray());
        });
        return new SceneBatchProjection(models, paths, transforms, colliders, null);
    }

    /// <summary>Reprojects a document edit with the same model bindings, reusing geometry and unchanged poses.</summary>
    public SceneBatchProjection Update(SceneDocument document)
    {
        var (transforms, colliders) = document.ProjectWorld();
        if (transforms.Length != _paths.Length)
            throw new ArgumentException("An updated projection requires the same model bindings.", nameof(document));
        for (var index = 0; index < _paths.Length; index++)
        {
            var path = document.Entities[index].Model;
            if (!ModelPaths.Equals(_paths[index], path is null ? null : Path.GetFullPath(path)))
                throw new ArgumentException("An updated projection requires the same model bindings.", nameof(document));
        }
        return new SceneBatchProjection(_models, _paths, transforms, colliders, _entities);
    }

    public bool SharesModelBindings(SceneBatchProjection other) => ReferenceEquals(_models, other._models);

    private SceneBatchProjection(ModelBatch[] models, string?[] paths, Matrix4x4[] transforms, SceneWorldBox[] colliders,
        EntityProjection[]? previous)
    {
        _models = models;
        _paths = paths;
        _entities = new EntityProjection[transforms.Length];
        _colliders = colliders;
        BoundingBox3? sceneBounds = null;
        long bakedVertices = 0;
        long bakedIndices = 0;
        foreach (var model in models)
        {
            foreach (var index in model.EntityIndices.Span)
            {
                var world = transforms[index];
                EntityProjection entity;
                if (previous is not null && world == previous[index].World)
                {
                    entity = previous[index];
                    if (entity.BakedMesh is { } baked)
                        CheckFallbackSize(baked);
                }
                else if (TryCreatePose(world, out var pose))
                {
                    var bounds = model.Bounds.Transform(new Transform3(pose.Position, pose.Orientation, pose.Scale));
                    entity = new(world, pose, null, bounds);
                }
                else
                {
                    CheckFallbackSize(model.Asset.Mesh);
                    var mesh = StaticScene.BakeMesh(model.Asset.Mesh, world);
                    entity = new(world, Hidden, mesh, GetBounds(mesh));
                }
                _entities[index] = entity;
                sceneBounds = sceneBounds?.Encapsulate(entity.Bounds) ?? entity.Bounds;
                InstanceCount++;
            }
        }
        for (var index = 0; index < paths.Length; index++)
            if (paths[index] is null)
                _entities[index] = new(transforms[index], Hidden, null, default);
        Bounds = sceneBounds!.Value;

        void CheckFallbackSize(MeshData mesh)
        {
            bakedVertices += mesh.Vertices.Length;
            bakedIndices += mesh.Indices.Length;
            if (bakedVertices > ImportedScene.MaximumVertices || bakedIndices > ImportedScene.MaximumIndices)
                throw new InvalidDataException("The scene exceeds the flattened preview geometry limit.");
        }
    }

    private static bool TryCreatePose(Matrix4x4 world, out ViewportMeshInstance pose)
    {
        pose = default;
        if (!Matrix4x4.Decompose(world, out var scale, out var rotation, out var position) ||
            !scale.IsAllFinite || !position.IsAllFinite ||
            scale.X <= 0 || scale.Y <= 0 || scale.Z <= 0 || !float.IsFinite(rotation.LengthSquared()) ||
            rotation.LengthSquared() < 1e-12f)
            return false;

        rotation = Quaternion.Normalize(rotation);
        var basis = Matrix4x4.CreateFromQuaternion(rotation);
        // Decompose can accept some shear. Compare each normalized row to the recomposed rotation.
        const float toleranceSquared = 1e-10f;
        if (Vector3.DistanceSquared(new Vector3(world.M11, world.M12, world.M13) / scale.X, new(basis.M11, basis.M12, basis.M13)) > toleranceSquared ||
            Vector3.DistanceSquared(new Vector3(world.M21, world.M22, world.M23) / scale.Y, new(basis.M21, basis.M22, basis.M23)) > toleranceSquared ||
            Vector3.DistanceSquared(new Vector3(world.M31, world.M32, world.M33) / scale.Z, new(basis.M31, basis.M32, basis.M33)) > toleranceSquared)
            return false;

        pose = new(position, rotation, scale);
        return true;
    }

    private static BoundingBox3 GetBounds(MeshData mesh)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (ref readonly var vertex in mesh.Vertices.Span)
        {
            var position = new Vector3(vertex.X, vertex.Y, vertex.Z);
            min = Vector3.Min(min, position);
            max = Vector3.Max(max, position);
        }
        return new BoundingBox3(min, max);
    }
}
