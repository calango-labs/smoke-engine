using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Hosting;

public sealed partial class GameScene
{
    /// <summary>
    /// Draws <paramref name="replacement"/> wherever the scene draws <paramref name="current"/>, including attached parts and pools.
    /// It works while loading, after <see cref="Seal"/> and while attached to a renderer, in which case use the renderer thread.
    /// </summary>
    /// <remarks>
    /// Every entity keeps its handle, place, orientation, scale, color, visibility, draw distance and whether it casts shadows. The
    /// <see cref="MeshVisual.Scale"/>, <see cref="MeshVisual.MaxDrawDistance"/> and <see cref="MeshVisual.CastsShadow"/> of both visuals
    /// are ignored, because each entity has its own. So are their <see cref="MeshVisual.LodDistances"/>, unless the number of levels changes.
    /// Levels of detail, materials and textures can differ. The upload blocks the frame, so this is meant for development tools.
    /// </remarks>
    /// <param name="current">The visual in use, with the same mesh, textures and <see cref="MeshVisual.Lods"/> memory that the entities were added with or last replaced by.</param>
    /// <param name="replacement">The visual to draw. Pass it as <paramref name="current"/> to replace it again.</param>
    /// <returns>The number of entities and attached parts that changed. Zero when none uses <paramref name="current"/>.</returns>
    /// <exception cref="Exception">The renderer refused the new visual. The scene still draws the old one.</exception>
    public int ReplaceVisual(in MeshVisual current, in MeshVisual replacement)
    {
        ArgumentNullException.ThrowIfNull(current.Mesh, nameof(current));
        ArgumentNullException.ThrowIfNull(replacement.Mesh, nameof(replacement));
        var changes = new List<(int Index, BatchGroup Batch)>();
        for (int i = 0; i < _batches.Count; i++)
        {
            if (!_batches[i].Draws(in current) || _batches[i].Draws(in replacement))
                continue;
            var batch = CreateBatch(_batches[i].Adapt(in replacement));
            batch.TakeInstances(_batches[i]);
            changes.Add((i, batch));
        }

        int parts = ReplaceBatches(changes);
        if (changes.Count == 0)
            return 0;
        if (IsDefault(in current))
            _defaultBatchByMesh.Remove(current.Mesh);
        // Another batch can already draw the replacement. Both stay, and later entities join the first.
        if (IsDefault(in replacement))
            _defaultBatchByMesh.TryAdd(replacement.Mesh, changes[0].Index);
        return parts;
    }

    /// <summary>
    /// Draws <paramref name="replacement"/> wherever the scene draws <paramref name="current"/>, in the pose that each entity has.
    /// The rules of <see cref="ReplaceVisual"/> apply.
    /// </summary>
    /// <remarks>
    /// The culling bounds become those of <paramref name="replacement"/>. Entities that already draw its mesh and textures
    /// get bounds that hold both, so the same visual with larger bounds can be passed twice to grow them.
    /// The poses are not converted: the joints must have the same meaning in both meshes.
    /// </remarks>
    /// <param name="current">The visual in use. Its bounds are ignored.</param>
    /// <param name="replacement">The visual to draw.</param>
    /// <returns>The number of entities that changed.</returns>
    /// <exception cref="ArgumentException">The meshes have different joint counts.</exception>
    public int ReplaceSkinnedVisual(in SkinnedVisual current, in SkinnedVisual replacement)
    {
        Validate(in replacement);
        ArgumentNullException.ThrowIfNull(current.Mesh, nameof(current));
        if (current.Mesh.JointCount != replacement.Mesh.JointCount)
            throw new ArgumentException(
                $"The new mesh has {replacement.Mesh.JointCount} joints, but the current one has {current.Mesh.JointCount}.", nameof(replacement));
        var changes = new List<(int Index, BatchGroup Batch)>();
        for (int i = 0; i < _batches.Count; i++)
        {
            if (_batches[i] is not SkinnedBatchGroup batch)
                continue;
            var visual = replacement;
            if (batch.Matches(in replacement))
            {
                visual = visual with
                {
                    BoundsMin = Vector3.Min(batch.BoundsMin, visual.BoundsMin),
                    BoundsMax = Vector3.Max(batch.BoundsMax, visual.BoundsMax)
                };
                if (visual.BoundsMin == batch.BoundsMin && visual.BoundsMax == batch.BoundsMax)
                    continue;
            }
            else if (!batch.Matches(in current))
            {
                continue;
            }
            changes.Add((i, batch.WithVisual(in visual)));
        }
        return ReplaceBatches(changes);
    }

    /// <summary>Uploads every new batch before the scene changes, so a failure leaves it as it was. Returns the number of instances.</summary>
    private int ReplaceBatches(List<(int Index, BatchGroup Batch)> changes)
    {
        if (_attachedRenderer is { } renderer)
        {
            int uploaded = 0;
            try
            {
                for (; uploaded < changes.Count; uploaded++)
                    changes[uploaded].Batch.Upload(renderer);
            }
            catch
            {
                while (--uploaded >= 0)
                {
                    try { changes[uploaded].Batch.Remove(renderer); }
                    catch { /* Report the upload failure instead. */ }
                }
                throw;
            }
        }

        int instances = 0;
        var retired = new BatchGroup[changes.Count];
        for (int i = 0; i < retired.Length; i++)
        {
            var (index, batch) = changes[i];
            retired[i] = _batches[index];
            _batches[index] = batch;
            if (batch is SkinnedBatchGroup skinned)
                _skinnedBatches![_skinnedBatches.IndexOf((SkinnedBatchGroup)retired[i])] = skinned;
            instances += batch.Instances.Count - batch.FreeCount;
        }
        if (_attachedRenderer is not null)
        {
            foreach (var batch in retired)
                batch.Remove(_attachedRenderer);
        }
        return instances;
    }
}
