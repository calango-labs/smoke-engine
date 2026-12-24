using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Core;

public readonly record struct SceneEntity(string Name, int? ParentIndex, Matrix4x4 LocalTransform);

/// <summary>An append-only hierarchy with scene-local entity indices and editable local transforms.</summary>
public sealed class Scene
{
    private readonly List<SceneEntity> _entities = [];

    public int Count => _entities.Count;

    public SceneEntity this[int entityIndex] => _entities[entityIndex];

    public int AddEntity(string name, Matrix4x4 localTransform, int? parentIndex = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (parentIndex is int parent && (uint)parent >= (uint)_entities.Count)
            throw new ArgumentOutOfRangeException(nameof(parentIndex), "A parent must already exist in this scene.");

        var entityIndex = _entities.Count;
        _entities.Add(new SceneEntity(name, parentIndex, localTransform));
        return entityIndex;
    }

    public void SetLocalTransform(int entityIndex, Matrix4x4 localTransform)
    {
        ref var entity = ref CollectionsMarshal.AsSpan(_entities)[entityIndex];
        entity = entity with { LocalTransform = localTransform };
    }

    /// <summary>Writes one world transform per entity, in entity index order.</summary>
    public void CopyWorldTransforms(Span<Matrix4x4> destination)
    {
        var entities = CollectionsMarshal.AsSpan(_entities);
        if (destination.Length < entities.Length)
            throw new ArgumentException("The destination must hold one transform per entity.", nameof(destination));

        for (var index = 0; index < entities.Length; index++)
        {
            ref readonly var entity = ref entities[index];
            destination[index] = entity.ParentIndex is int parentIndex
                ? entity.LocalTransform * destination[parentIndex]
                : entity.LocalTransform;
        }
    }
}
