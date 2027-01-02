namespace Smoke.Physics;

/// <summary>Bitmask layers used for physics contact filtering and spatial queries (raycasts, overlaps).</summary>
[Flags]
public enum CollisionLayer : uint
{
    None = 0,
    WorldStatic = 1u << 0,
    WorldDynamic = 1u << 1,
    Character = 1u << 2,
    Projectile = 1u << 3,
    Trigger = 1u << 4,
    Ragdoll = 1u << 5,
    Deformable = 1u << 6,
    DeformableRope = 1u << 7,
    Debris = 1u << 8,
    All = uint.MaxValue
}

public enum PhysicsSurfaceMaterial : byte
{
    Default = 0,
    Asphalt = 1,
    Dirt = 2,
    Mud = 3,
    Grass = 4,
    Wood = 5,
    Metal = 6,
    Concrete = 7,
    Glass = 8,
    Flesh = 9,
    Water = 10
}

/// <summary>Layer membership, collision mask, and optional self-collision exclusion group for a physics collider.</summary>
public readonly record struct CollisionFilter(CollisionLayer Layer, CollisionLayer Mask, uint NonCollidingGroup = 0)
{
    public VehicleContactResistance VehicleResistance { get; init; }
    public PhysicsSurfaceMaterial SurfaceMaterial { get; init; }

    public static float ResolveFriction(PhysicsSurfaceMaterial a, PhysicsSurfaceMaterial b)
    {
        if (a == PhysicsSurfaceMaterial.Default)
            return GetSurfaceFriction(b);
        if (b == PhysicsSurfaceMaterial.Default)
            return GetSurfaceFriction(a);
        if (a == b)
            return GetSurfaceFriction(a);
        return MathF.Sqrt(GetSurfaceFriction(a) * GetSurfaceFriction(b));
    }

    private static float GetSurfaceFriction(PhysicsSurfaceMaterial material) => material switch
    {
        PhysicsSurfaceMaterial.Asphalt => 1.05f,
        PhysicsSurfaceMaterial.Dirt => 0.80f,
        PhysicsSurfaceMaterial.Mud => 0.48f,
        PhysicsSurfaceMaterial.Grass => 0.70f,
        PhysicsSurfaceMaterial.Wood => 0.72f,
        PhysicsSurfaceMaterial.Metal => 0.45f,
        PhysicsSurfaceMaterial.Concrete => 0.95f,
        PhysicsSurfaceMaterial.Glass => 0.35f,
        PhysicsSurfaceMaterial.Flesh => 0.65f,
        PhysicsSurfaceMaterial.Water => 0.15f,
        _ => 1f
    };

    public static CollisionFilter DefaultStatic { get; } = new(CollisionLayer.WorldStatic, CollisionLayer.All);
    public static CollisionFilter DefaultDynamic { get; } = new(CollisionLayer.WorldDynamic, CollisionLayer.All);
    public static CollisionFilter DefaultCharacter { get; } = new(CollisionLayer.Character, CollisionLayer.All);
    public static CollisionFilter DefaultTrigger { get; } =
        new(CollisionLayer.Trigger, CollisionLayer.WorldDynamic | CollisionLayer.Character);

    /// <summary>Pushes overlapping bodies apart slowly. An animated foot can start inside the floor, which must not throw the body up.</summary>
    internal bool SeparatesGently { get; init; }

    /// <summary>Creates a filter for articulated ragdoll bones that skips self-collision within <paramref name="nonCollidingGroup"/>.</summary>
    public static CollisionFilter ForRagdoll(uint nonCollidingGroup) =>
        new(CollisionLayer.Ragdoll, CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic | CollisionLayer.Ragdoll, nonCollidingGroup);

    public bool CollidesWith(in CollisionFilter other) =>
        (NonCollidingGroup == 0 || NonCollidingGroup != other.NonCollidingGroup) &&
        (Layer & other.Mask) != 0 &&
        (other.Layer & Mask) != 0;
}

/// <summary>Generational handle identifying a static collider added to a <see cref="PhysicsWorld"/>.</summary>
public readonly record struct PhysicsStaticId
{
    internal PhysicsStaticId(int handle, long generation)
    {
        Handle = handle;
        Generation = generation;
    }

    internal int Handle { get; }
    internal long Generation { get; }
    public bool IsValid => Generation != 0;
}
