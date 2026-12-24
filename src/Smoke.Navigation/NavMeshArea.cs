namespace Smoke.Navigation;

/// <summary>Semantic surface area identifiers stored per NavMesh polygon.</summary>
public enum NavMeshArea : byte
{
    Walkable = 0,
    Road = 1,
    Grass = 2,
    Hazard = 3,
    Door = 4,
    JumpLink = 5,
    Blocked = 63,
}

/// <summary>Bitmask capability flags checked by <see cref="NavMeshFilterConfig"/> during queries.</summary>
[Flags]
public enum NavMeshFlags : ushort
{
    None = 0,
    Walk = 1 << 0,
    Door = 1 << 1,
    Hazard = 1 << 2,
    Jump = 1 << 3,
    All = 0xFFFF,
}

/// <summary>Polygon inclusion flags and per-area traversal cost multipliers for NavMesh queries.</summary>
public readonly record struct NavMeshFilterConfig(
    NavMeshFlags IncludeFlags,
    NavMeshFlags ExcludeFlags,
    float RoadCost = 0.85f,
    float GrassCost = 1.0f,
    float HazardCost = 4.0f,
    float DoorCost = 2.0f,
    float JumpCost = 1.5f)
{
    /// <summary>Default filter for agents that avoid hazards: prefers roads and strongly penalizes hazard zones.</summary>
    public static NavMeshFilterConfig AvoidHazards { get; } = new(
        NavMeshFlags.All,
        NavMeshFlags.None,
        RoadCost: 0.85f,
        GrassCost: 1.0f,
        HazardCost: 4.0f,
        DoorCost: 1.5f,
        JumpCost: 2.0f);

    /// <summary>Default filter for agents that ignore hazards: traverses hazards without aversion while weighting doors/jumps.</summary>
    public static NavMeshFilterConfig IgnoreHazards { get; } = new(
        NavMeshFlags.All,
        NavMeshFlags.None,
        RoadCost: 1.0f,
        GrassCost: 1.0f,
        HazardCost: 1.0f,
        DoorCost: 2.0f,
        JumpCost: 1.5f);
}

/// <summary>Opaque handle for a dynamic obstacle registered in a tiled <see cref="NavMeshWorld"/>.</summary>
public readonly record struct NavMeshObstacleId(long Value)
{
    public bool IsValid => Value != 0;
}

internal static class NavMeshAreaExtensions
{
    public static NavMeshFlags DefaultFlagsFor(NavMeshArea area) => area switch
    {
        NavMeshArea.Walkable or NavMeshArea.Road or NavMeshArea.Grass => NavMeshFlags.Walk,
        NavMeshArea.Door => NavMeshFlags.Door,
        NavMeshArea.Hazard => NavMeshFlags.Hazard,
        NavMeshArea.JumpLink => NavMeshFlags.Jump,
        NavMeshArea.Blocked => NavMeshFlags.None,
        _ => NavMeshFlags.Walk,
    };
}

/// <summary>Next leg of a planned route: a ground waypoint or the start of an off-mesh link (<see cref="LinkEnd"/> is where it lands).</summary>
public readonly record struct NavMeshStep(System.Numerics.Vector3 Position, bool IsOffMeshLink, System.Numerics.Vector3 LinkEnd);
