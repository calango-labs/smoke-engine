using BepuPhysics.Collidables;

namespace Smoke.Physics;

/// <summary>Generational handle to a reusable collision shape stored in a <see cref="PhysicsWorld"/>.</summary>
public readonly struct PhysicsShapeId : IEquatable<PhysicsShapeId>
{
    internal PhysicsShapeId(TypedIndex typedIndex, long generation)
    {
        TypedIndex = typedIndex;
        Generation = generation;
    }

    internal TypedIndex TypedIndex { get; }
    internal long Generation { get; }

    public bool IsValid => Generation != 0 && TypedIndex.Exists;

    public bool Equals(PhysicsShapeId other) =>
        Generation == other.Generation && TypedIndex.Packed == other.TypedIndex.Packed;

    public override bool Equals(object? obj) => obj is PhysicsShapeId other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Generation, TypedIndex.Packed);

    public static bool operator ==(PhysicsShapeId left, PhysicsShapeId right) => left.Equals(right);

    public static bool operator !=(PhysicsShapeId left, PhysicsShapeId right) => !left.Equals(right);
}
