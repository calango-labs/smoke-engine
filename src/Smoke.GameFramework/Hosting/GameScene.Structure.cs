using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Hosting;

public sealed partial class GameScene
{
    // Free slots are reused by later entities. They stay null until an entity is removed.
    private List<int>? _freeRoots;
    // Pairs of batch and instance index. A list of tuples would add another generic instantiation to every game.
    private List<int>? _hidden;
    // The first free part, linked through Part.Next.
    private int _freePart = -1;
    private bool _structureChanged;
    // Parts added since the last draw, whose bounds the renderer does not know yet.
    private List<int>? _boundsToInclude;
    private Vector3 _boundsMin;
    private Vector3 _boundsMax;
    // False for an additive scene, which leaves the renderer's bounds alone.
    private bool _ownsBounds;

    /// <summary>
    /// Takes an entity and its attached parts out of the scene, during loading or while the game runs. It is not drawn from the next draw on.
    /// </summary>
    /// <remarks>
    /// Only the visual goes away: remove a physics body or other state of the object separately. The mesh stays uploaded, so adding the
    /// same visual again is cheap. <see cref="RemoveUnusedVisuals"/> releases it.
    /// </remarks>
    /// <returns>False if the entity was already removed.</returns>
    /// <exception cref="ArgumentException">The handle is a default value or belongs to another scene.</exception>
    public bool Remove(Entity entity)
    {
        if (!ReferenceEquals(entity.Owner, this))
            throw new ArgumentException("Expected an entity in this scene.", nameof(entity));
        if (!Contains(entity))
            return false;

        int root = entity.Index;
        int i = _firstPart[root];
        while (i >= 0)
        {
            var part = _parts[i];
            var batch = _batches[part.BatchIndex];
            batch.FreeInstance(part.InstanceIndex);
            if (part.InstanceIndex < batch.SubmittedCount)
            {
                _hidden ??= [];
                _hidden.Add(part.BatchIndex);
                _hidden.Add(part.InstanceIndex);
                _structureChanged = true;
            }
            _parts[i] = new Part(-1, default, -1, -1, _freePart);
            _freePart = i;
            i = part.Next;
        }
        _firstPart[root] = -1;
        _visible[root] = false;
        _generations[root]++;
        (_freeRoots ??= []).Add(root);
        return true;
    }

    /// <summary>
    /// Prepares a visual for entities that appear later, so the first one does not wait for the upload of its mesh and textures.
    /// Call it during loading. While the game runs it uploads on the next draw.
    /// </summary>
    /// <param name="visual">The visual that <see cref="Add"/> or <see cref="Attach"/> will receive. Its scale can differ.</param>
    /// <param name="count">How many entities or parts to reserve room for. More can be added later.</param>
    public void Preload(in MeshVisual visual, int count = 1)
    {
        ArgumentNullException.ThrowIfNull(visual.Mesh, nameof(visual));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        _batches[GetOrCreateBatch(in visual)].Reserve(count);
        _structureChanged = true;
    }

    /// <inheritdoc cref="Preload(in MeshVisual, int)"/>
    /// <param name="visual">The visual that <see cref="AddSkinned"/> will receive.</param>
    /// <param name="count">How many entities to reserve room for. More can be added later.</param>
    public void Preload(in SkinnedVisual visual, int count = 1)
    {
        Validate(in visual);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        _batches[GetOrCreateSkinnedBatch(in visual)].Reserve(count);
        _structureChanged = true;
    }

    /// <summary>
    /// Releases the meshes and textures that no entity uses, including those only passed to <see cref="Preload(in MeshVisual, int)"/>.
    /// Call it at a quiet moment, such as after leaving an area. Use the renderer thread, which runs <c>Game.Update</c>.
    /// </summary>
    /// <returns>The number of batches released.</returns>
    public int RemoveUnusedVisuals()
    {
        var newIndices = new int[_batches.Count];
        int kept = 0;
        for (int i = 0; i < newIndices.Length; i++)
        {
            var batch = _batches[i];
            if (batch.FreeCount < batch.Instances.Count)
            {
                newIndices[i] = kept;
                _batches[kept++] = batch;
                continue;
            }
            newIndices[i] = -1;
            if (_defaultBatchByMesh.TryGetValue(batch.Mesh, out int index) && index == i)
                _defaultBatchByMesh.Remove(batch.Mesh);
            if (batch is SkinnedBatchGroup skinned)
                _skinnedBatches!.Remove(skinned);
            if (_attachedRenderer is { } renderer)
                batch.Remove(renderer);
        }
        int removed = newIndices.Length - kept;
        if (removed == 0)
            return 0;

        _batches.RemoveRange(kept, removed);
        for (int i = 0; i < _parts.Count; i++)
        {
            if (_parts[i].Root >= 0)
                _parts[i] = _parts[i] with { BatchIndex = newIndices[_parts[i].BatchIndex] };
        }
        foreach (var batch in _defaultBatchByMesh)
            _defaultBatchByMesh[batch.Key] = newIndices[batch.Value];
        if (_hidden is { } hidden)
        {
            int keptHidden = 0;
            for (int i = 0; i < hidden.Count; i += 2)
            {
                int batchIndex = newIndices[hidden[i]];
                if (batchIndex < 0)
                    continue;
                hidden[keptHidden] = batchIndex;
                hidden[keptHidden + 1] = hidden[i + 1];
                keptHidden += 2;
            }
            hidden.RemoveRange(keptHidden, hidden.Count - keptHidden);
        }
        return removed;
    }

    /// <summary>
    /// Uploads new batches, grows the ones with new slots and hides removed instances. New instances are still hidden here:
    /// their entities are dirty, so the rest of the draw shows them.
    /// </summary>
    private void SubmitStructure(IViewportRenderer renderer)
    {
        if (!IsAttachedToRenderer)
            return;
        // Indexed, because enumerating this list would add its enumerator to every game.
        for (int i = 0; i < _batches.Count; i++)
        {
            var batch = _batches[i];
            if (batch.SubmittedCount == 0)
            {
                batch.Upload(renderer);
            }
            else if (batch.IsStale)
            {
                // Growing in proportion keeps the cost per added entity constant.
                if (batch.SubmittedCount < batch.Instances.Count)
                    batch.Reserve(batch.FreeCount + batch.Instances.Count / 4);
                batch.Grow(renderer);
            }
        }
        if (_hidden is { } hidden)
        {
            for (int i = 0; i < hidden.Count; i += 2)
            {
                var batch = _batches[hidden[i]];
                batch.SetInstance(renderer, hidden[i + 1], batch.Instances[hidden[i + 1]]);
            }
            hidden.Clear();
        }
        if (_boundsToInclude is { Count: > 0 } added)
        {
            IncludeBounds(renderer, added);
            added.Clear();
        }
        _structureChanged = false;
    }

    /// <summary>Tells the renderer when new parts reach beyond the scene, or they would cast no directional shadow. Removal never shrinks the bounds.</summary>
    private void IncludeBounds(IViewportRenderer renderer, List<int> added)
    {
        var (min, max) = (_boundsMin, _boundsMax);
        for (int i = 0; i < added.Count; i++)
        {
            var part = _parts[added[i]];
            if (part.Root < 0)
                continue;
            var instance = ResolveCurrent(added[i]);
            IncludeInstanceBounds(in instance, _batches[part.BatchIndex], ref min, ref max);
        }
        if (min == _boundsMin && max == _boundsMax)
            return;
        (_boundsMin, _boundsMax) = (min, max);
        renderer.SetSceneBounds(min, max);
    }
}
