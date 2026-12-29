using System.Numerics;

namespace Smoke.Navigation;

/// <summary>Primary observable outcome of a 3D NavMesh path query.</summary>
public enum NavMeshPathStatus : byte
{
    /// <summary>No search ran because the world has no walkable polygons.</summary>
    EmptyWorld = 0,

    /// <summary>No search ran because the caller supplied an empty destination buffer.</summary>
    DestinationEmpty = 1,

    /// <summary>The start position could not be projected onto a walkable polygon within the query extents and filter.</summary>
    StartProjectionFailed = 2,

    /// <summary>The goal position could not be projected onto a walkable polygon within the query extents and filter.</summary>
    GoalProjectionFailed = 3,

    /// <summary>Both endpoints projected, but the search produced no usable corridor or straight path.</summary>
    NoPath = 4,

    /// <summary>
    /// The polygon corridor reached the projected goal polygon and the written waypoints include its terminal point.
    /// </summary>
    Complete = 5,

    /// <summary>
    /// A usable waypoint prefix was written, but the delivered path does not completely reach the projected goal.
    /// Inspect <see cref="NavMeshPathResult.Flags"/> to distinguish partial corridors, iteration budget limits, and
    /// destination or internal buffer truncation.
    /// </summary>
    Partial = 6,
}

/// <summary>Combinable observable conditions reported alongside a <see cref="NavMeshPathResult"/>.</summary>
[Flags]
public enum NavMeshPathFlags : byte
{
    /// <summary>No additional condition.</summary>
    None = 0,

    /// <summary>
    /// The polygon corridor did not reach the projected goal polygon (for example due to disconnection, filter
    /// exclusion, spatial detour bounds, or partial tile residency).
    /// </summary>
    CorridorPartial = 1 << 0,

    /// <summary>The A* search stopped because <see cref="NavMeshQuery.MaxSearchNodes"/> was exhausted.</summary>
    IterationBudgetExhausted = 1 << 1,

    /// <summary>The query's internal polygon corridor buffer could not hold the entire corridor.</summary>
    CorridorTruncated = 1 << 2,

    /// <summary>The caller's destination span was too small to hold all straight-path waypoints.</summary>
    DestinationBufferTooSmall = 1 << 3,

    /// <summary>The query's internal straight-path buffer limit was reached before the terminal point.</summary>
    InternalBufferTooSmall = 1 << 4,

    /// <summary>The polygon corridor reached the projected goal polygon.</summary>
    ReachedGoalPolygon = 1 << 5,

    /// <summary>
    /// The last written waypoint is the terminal point of the planned corridor (the projected goal when
    /// <see cref="ReachedGoalPolygon"/> is set, or the clamped point on the last reachable corridor polygon otherwise).
    /// </summary>
    ContainsTerminalPoint = 1 << 6,
}

/// <summary>
/// Self-contained, value-type outcome of <see cref="NavMeshQuery.PlanPath"/> describing what the backend observed
/// without retaining references to the query workspace.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ProjectedStart"/> and <see cref="ProjectedGoal"/> report the nearest walkable polygon points found
/// within the query's half-extents and filter, when projection ran and succeeded. A valid projection does not
/// guarantee that the requested point lies within a game's Euclidean tolerance; callers enforce their own tolerance.
/// </para>
/// <para>
/// Compatibility with <see cref="NavMeshQuery.FindPath(Vector3, Vector3, Span{Vector3}, Vector3, out bool, in NavMeshFilterConfig?)"/>:
/// <c>FindPath</c> returns <see cref="Count"/> and sets <c>isPartial</c> to <see cref="IsPartial"/>. Zero-waypoint
/// failures (<see cref="NavMeshPathStatus.EmptyWorld"/>, <see cref="NavMeshPathStatus.DestinationEmpty"/>,
/// <see cref="NavMeshPathStatus.StartProjectionFailed"/>, <see cref="NavMeshPathStatus.GoalProjectionFailed"/>,
/// and <see cref="NavMeshPathStatus.NoPath"/>) return <c>0</c> with <c>isPartial == false</c>; truncated prefixes
/// return <see cref="Count"/> with <c>isPartial == true</c>.
/// </para>
/// </remarks>
public readonly record struct NavMeshPathResult(
    NavMeshPathStatus Status,
    NavMeshPathFlags Flags,
    int Count,
    int VisitedNodes,
    Vector3? ProjectedStart,
    Vector3? ProjectedGoal)
{
    /// <summary>True when at least one usable waypoint was written to the destination span.</summary>
    public bool HasPath => Count > 0;

    /// <summary>True when the corridor reached the projected goal polygon and the written waypoints include its terminal point.</summary>
    public bool IsComplete => Status == NavMeshPathStatus.Complete;

    /// <summary>True when a usable prefix was written but the delivered path does not completely reach the projected goal.</summary>
    public bool IsPartial => Status == NavMeshPathStatus.Partial;

    /// <summary>True when the polygon corridor reached the projected goal polygon.</summary>
    public bool ReachedGoalPolygon => (Flags & NavMeshPathFlags.ReachedGoalPolygon) != 0;

    /// <summary>True when the last written waypoint is the terminal point of the planned corridor.</summary>
    public bool ContainsTerminalPoint => (Flags & NavMeshPathFlags.ContainsTerminalPoint) != 0;

    /// <summary>True when the polygon corridor stopped before the projected goal polygon.</summary>
    public bool IsCorridorPartial => (Flags & NavMeshPathFlags.CorridorPartial) != 0;

    /// <summary>True when the search stopped because <see cref="NavMeshQuery.MaxSearchNodes"/> was reached.</summary>
    public bool IterationBudgetExhausted => (Flags & NavMeshPathFlags.IterationBudgetExhausted) != 0;

    /// <summary>True when the internal polygon corridor buffer truncated the corridor.</summary>
    public bool CorridorTruncated => (Flags & NavMeshPathFlags.CorridorTruncated) != 0;

    /// <summary>True when the caller's destination span was too small to receive the terminal waypoint.</summary>
    public bool DestinationBufferTooSmall => (Flags & NavMeshPathFlags.DestinationBufferTooSmall) != 0;

    /// <summary>True when the query's internal straight-path buffer limit was reached before the terminal waypoint.</summary>
    public bool InternalBufferTooSmall => (Flags & NavMeshPathFlags.InternalBufferTooSmall) != 0;
}
