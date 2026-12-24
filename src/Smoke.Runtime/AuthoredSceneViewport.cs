using Smoke.Assets;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Runtime;

/// <summary>Owns the resident Vulkan batches for one authored scene. Call on the renderer thread.</summary>
public sealed class AuthoredSceneViewport : IDisposable
{
    private static readonly ViewportMeshInstance[] Identity = [new(Vector3.Zero, Quaternion.Identity, Vector3.One)];
    private readonly IViewportRenderer _renderer;
    private readonly MeshBatchHandle[] _modelBatches;
    private readonly MeshBatchHandle[] _bakedBatches;
    private bool _disposed;

    public AuthoredSceneViewport(IViewportRenderer renderer, SceneBatchProjection scene)
    {
        _renderer = renderer;
        Projection = scene;
        _modelBatches = new MeshBatchHandle[scene.Models.Length];
        _bakedBatches = new MeshBatchHandle[scene.Entities.Length];
        try
        {
            for (var group = 0; group < scene.Models.Length; group++)
            {
                var model = scene.Models[group];
                var indices = model.EntityIndices.Span;
                var poses = new ViewportMeshInstance[indices.Length];
                for (var slot = 0; slot < poses.Length; slot++)
                {
                    var index = indices[slot];
                    var entity = scene.Entities[index];
                    poses[slot] = entity.Pose;
                    if (entity.BakedMesh is { } mesh)
                        _bakedBatches[index] = AddBakedMesh(model.Asset, mesh);
                }
                _modelBatches[group] = renderer.AddMeshBatch(model.Asset.Mesh, poses, model.Asset.Images, model.Asset.Textures);
            }
            FitPreview(scene);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public SceneBatchProjection Projection { get; private set; }

    public void Update(SceneBatchProjection scene)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!Projection.SharesModelBindings(scene))
            throw new ArgumentException("The scene must reuse the resident model bindings.", nameof(scene));

        // Stage baked replacements first, so a failed upload leaves the prior scene drawable.
        var replacements = new List<(int Index, MeshBatchHandle Batch)>();
        try
        {
            foreach (var model in scene.Models)
                foreach (var index in model.EntityIndices.Span)
                {
                    var mesh = scene.Entities[index].BakedMesh;
                    if (mesh != Projection.Entities[index].BakedMesh)
                        replacements.Add((index, mesh is null ? MeshBatchHandle.Invalid : AddBakedMesh(model.Asset, mesh)));
                }
        }
        catch
        {
            foreach (var (_, batch) in replacements)
                _renderer.RemoveMeshBatch(batch);
            throw;
        }

        for (var group = 0; group < scene.Models.Length; group++)
        {
            var indices = scene.Models[group].EntityIndices.Span;
            for (var slot = 0; slot < indices.Length; slot++)
            {
                var index = indices[slot];
                var pose = scene.Entities[index].Pose;
                if (pose != Projection.Entities[index].Pose)
                    _renderer.SetMeshBatchInstance(_modelBatches[group], slot, pose);
            }
        }
        foreach (var (index, batch) in replacements)
        {
            _renderer.RemoveMeshBatch(_bakedBatches[index]);
            _bakedBatches[index] = batch;
        }
        if (scene.Bounds != Projection.Bounds)
            FitPreview(scene);
        Projection = scene;
    }

    private MeshBatchHandle AddBakedMesh(StaticModelAsset asset, MeshData mesh) =>
        _renderer.AddMeshBatch(mesh, Identity, asset.Images, asset.Textures);

    private void FitPreview(SceneBatchProjection scene) =>
        _renderer.SetBatchPreview("Authored scene", scene.Bounds.Min, scene.Bounds.Max);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var batch in _bakedBatches)
            _renderer.RemoveMeshBatch(batch);
        foreach (var batch in _modelBatches)
            _renderer.RemoveMeshBatch(batch);
    }
}
