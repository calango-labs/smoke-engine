using Smoke.Core;
using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Hosting;

/// <summary>
/// A fixed set of copies of one prototype entity, spawned and despawned at runtime without allocating.
/// Create it after attaching every prototype part, normally during Load. Copies share the prototype's mesh batches.
/// Use it for objects that come and go many times per second. Otherwise <see cref="GameScene.Add"/> and <see cref="GameScene.Remove"/>
/// are simpler and have no fixed limit.
/// </summary>
/// <remarks>
/// Handles are only meaningful for the pool that issued them. Use from the scene's owning thread.
/// The pool owns its copies: call <see cref="Despawn"/>, not <see cref="GameScene.Remove"/>, which would leave a copy that cannot spawn again.
/// </remarks>
public sealed class EntityPool
{
    private readonly GameScene _scene;
    private readonly Entity[] _entities;
    private readonly GenerationalSlotPool _slots;
    private readonly Quaternion _orientation;
    private readonly Vector3 _scale;

    /// <summary>
    /// Adds <paramref name="capacity"/> hidden copies of <paramref name="prototype"/> to <paramref name="scene"/>.
    /// The prototype's orientation and scale are captured now; parts attached to it later are not copied.
    /// </summary>
    /// <exception cref="ArgumentException">The prototype belongs to another scene or is skinned.</exception>

    public EntityPool(GameScene scene, Entity prototype, int capacity)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!scene.Contains(prototype))
            throw new ArgumentException("Expected an entity in this scene.", nameof(prototype));
        if (scene.IsSkinned(prototype))
            throw new ArgumentException("A pool cannot copy a skinned entity, because each copy needs its own pose.", nameof(prototype));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        _scene = scene;
        _slots = new GenerationalSlotPool(capacity);
        _entities = new Entity[capacity];
        scene.ReserveTransforms();
        _orientation = prototype.Orientation;
        _scale = prototype.Scale;
        scene.AddCopies(prototype, _entities);
    }

    public int Capacity => _slots.Capacity;
    public int ActiveCount => _slots.ActiveCount;

    /// <summary>
    /// Shows a free copy at <paramref name="position"/> with the captured orientation and scale.
    /// A spawned copy is always visible, even when the prototype is hidden. Returns false when the pool is full.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The position is not finite; no copy is consumed.</exception>
    public bool TrySpawn(Vector3 position, out SlotHandle handle)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        if (!_slots.TryAllocate(out handle))
            return false;

        var entity = _entities[handle.Index];
        entity.Position = position;
        _scene.RestoreTransform(entity.Index, _orientation, _scale);
        entity.Visible = true;
        return true;
    }

    /// <summary>
    /// Gets the copy behind a live handle. The returned <see cref="Entity"/> outlives the handle and may later
    /// belong to another spawn, so keep the handle and look the entity up when needed.
    /// </summary>
    public bool TryGet(SlotHandle handle, out Entity entity)
    {
        bool alive = _slots.IsAlive(handle);
        entity = alive ? _entities[handle.Index] : default;
        return alive;
    }

    /// <summary>Hides and releases the copy. Returns false for a stale or invalid handle.</summary>
    public bool Despawn(SlotHandle handle)
    {
        if (!_slots.Release(handle))
            return false;
        var entity = _entities[handle.Index];
        entity.Visible = false;
        return true;
    }

    /// <summary>Hides and releases every copy. Previously issued handles stay stale.</summary>
    public void Clear()
    {
        foreach (int slot in _slots.ActiveSlots)
        {
            var entity = _entities[slot];
            entity.Visible = false;
        }
        // Reset advances every slot's generation.
        _slots.Reset();
    }
}
