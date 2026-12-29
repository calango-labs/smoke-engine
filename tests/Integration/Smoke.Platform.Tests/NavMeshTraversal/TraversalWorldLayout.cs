using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Platform.Tests.NavMeshTraversal;

internal enum TraversalLayoutKind
{
    UDetour,
    RampUpperLevel
}

internal readonly record struct SolidBoxSpec(
    string SemanticId,
    Vector3 Center,
    Vector3 Size,
    Quaternion Rotation,
    Vector3 Color,
    bool IsFloorSurface = false);

internal readonly record struct DynamicDoorSpec(
    string SemanticId,
    Vector3 Center,
    Vector3 Size,
    Vector3 Color,
    bool StartsClosed)
{
    public Vector3 HalfExtents => Size * 0.5f;
}

internal readonly record struct CrossingZoneSpec(
    string Id,
    BoundingBox3 Bounds,
    int FloorLevel);

internal readonly record struct OffMeshLinkSpec(
    Vector3 Start,
    Vector3 End,
    float Radius,
    bool Bidirectional);

/// <summary>
/// Single authoritative 3D geometry description (in meters, +Y up, -Z forward) shared across
/// PhysicsWorld static colliders, NavMeshGeometryBuilder, and GameScene visual entities.
/// </summary>
internal sealed class TraversalWorldLayout
{
    public required TraversalLayoutKind Kind { get; init; }
    public required string Name { get; init; }
    public required int Seed { get; init; }
    public required Vector3 AgentStartFeet { get; init; }
    public required Vector3 GoalFeet { get; init; }
    public required Vector3 GoalVisualSize { get; init; }
    public required int ExpectedGoalFloorLevel { get; init; }
    public required float ExpectedGoalFloorY { get; init; }
    public required IReadOnlyList<SolidBoxSpec> StaticSolids { get; init; }
    public required IReadOnlyList<DynamicDoorSpec> Doors { get; init; }
    public required IReadOnlyList<CrossingZoneSpec> Zones { get; init; }
    public required IReadOnlyList<OffMeshLinkSpec> OffMeshLinks { get; init; }

    public Vector3 GoalVisualCenter => GoalFeet + new Vector3(0f, GoalVisualSize.Y * 0.5f, 0f);

    /// <summary>
    /// Layout A: direct gate at Z=0 (X in [-1.5, 1.5]) and a U-detour around an interior baffle wall
    /// at X=6 (Z in [0.5, 12.0]) through an eastern gate at Z=0 (X in [10.5, 14.5]).
    /// Closing door.direct after the agent approaches forces genuine movement away from the goal
    /// (Euclidean distance increases by ~8-10 m) before looping north to beacon.exit.
    /// </summary>
    public static TraversalWorldLayout CreateUDetour(
        int seed,
        bool directDoorStartsClosed = false,
        bool includeOffMeshShortcut = false)
    {
        var rng = new Random(seed);
        // Deterministic seed-driven variation inside validated walkable bounds.
        var startJitterX = (float)(rng.NextDouble() * 1.4 - 0.7); // [-0.7, +0.7]
        var goalJitterX = (float)(rng.NextDouble() * 1.4 - 0.7);  // [-0.7, +0.7]
        var goalJitterZ = (float)(rng.NextDouble() * 1.0 - 0.5);  // [-0.5, +0.5]

        var startFeet = new Vector3(startJitterX, 0f, 9.5f);
        var goalFeet = new Vector3(goalJitterX, 0f, -10.0f + goalJitterZ);

        var floorColor = new Vector3(0.14f, 0.16f, 0.20f);
        var wallColor = new Vector3(0.32f, 0.36f, 0.42f);
        var doorColor = new Vector3(0.85f, 0.20f, 0.15f);

        var solids = new List<SolidBoxSpec>
        {
            // Main floor: X in [-12, 16], Z in [-14, 16], top surface at Y=0.
            new("floor.main", new Vector3(2f, -0.5f, 1f), new Vector3(28f, 1f, 30f), Quaternion.Identity, floorColor, IsFloorSurface: true),

            // Outer perimeter walls (height 3m, thickness 1m).
            new("wall.west", new Vector3(-12.5f, 1.5f, 1f), new Vector3(1f, 3f, 32f), Quaternion.Identity, wallColor),
            new("wall.east", new Vector3(16.5f, 1.5f, 1f), new Vector3(1f, 3f, 32f), Quaternion.Identity, wallColor),
            new("wall.north", new Vector3(2f, 1.5f, -14.5f), new Vector3(30f, 3f, 1f), Quaternion.Identity, wallColor),
            new("wall.south", new Vector3(2f, 1.5f, 16.5f), new Vector3(30f, 3f, 1f), Quaternion.Identity, wallColor),

            // Central divider at Z=0 with two openings:
            // - Direct opening: X in [-1.5, 1.5] (3.0m wide)
            // - Detour opening: X in [10.5, 15.5] (5.0m wide)
            new("wall.divider.west", new Vector3(-6.75f, 1.5f, 0f), new Vector3(10.5f, 3f, 1f), Quaternion.Identity, wallColor),
            new("wall.divider.mid", new Vector3(6.0f, 1.5f, 0f), new Vector3(9.0f, 3f, 1f), Quaternion.Identity, wallColor),

            // Interior U-baffle extending south from divider at X=6.0, Z in [0.5, 12.0].
            // Leaves a 4.0m wide southern turnaround corridor at Z in [12.0, 16.0].
            new("wall.baffle.south", new Vector3(6.0f, 1.5f, 6.25f), new Vector3(1.0f, 3f, 11.5f), Quaternion.Identity, wallColor),
        };

        var doors = new List<DynamicDoorSpec>
        {
            // Direct gate overlaps wall edges slightly (3.4m wide) so Recast cuts the passage cleanly.
            new("door.direct", new Vector3(0f, 1.5f, 0f), new Vector3(3.4f, 3.0f, 1.0f), doorColor, directDoorStartsClosed),
        };

        var zones = new List<CrossingZoneSpec>
        {
            new("zone.start", new BoundingBox3(new Vector3(-3f, -0.2f, 7.5f), new Vector3(3f, 1.2f, 11.5f)), FloorLevel: 0),
            new("zone.direct_gate", new BoundingBox3(new Vector3(-1.8f, -0.2f, -1.2f), new Vector3(1.8f, 1.2f, 0.35f)), FloorLevel: 0),
            new("zone.detour_south_turn", new BoundingBox3(new Vector3(5.5f, -0.2f, 12.0f), new Vector3(15.8f, 1.2f, 15.8f)), FloorLevel: 0),
            new("zone.detour_gate", new BoundingBox3(new Vector3(10.2f, -0.2f, -1.5f), new Vector3(15.8f, 1.2f, 1.5f)), FloorLevel: 0),
            new("zone.goal", new BoundingBox3(new Vector3(-2.5f, -0.2f, -12.5f), new Vector3(2.5f, 1.2f, -7.5f)), FloorLevel: 0),
        };

        var links = new List<OffMeshLinkSpec>();
        if (includeOffMeshShortcut)
        {
            // Unwalkable jump link over the western divider wall to test conservative refusal.
            links.Add(new OffMeshLinkSpec(new Vector3(-4f, 0f, 2.0f), new Vector3(-4f, 0f, -2.0f), Radius: 0.8f, Bidirectional: true));
        }

        return new TraversalWorldLayout
        {
            Kind = TraversalLayoutKind.UDetour,
            Name = "layout-a-u-detour",
            Seed = seed,
            AgentStartFeet = startFeet,
            GoalFeet = goalFeet,
            GoalVisualSize = new Vector3(1.0f, 2.0f, 1.0f),
            ExpectedGoalFloorLevel = 0,
            ExpectedGoalFloorY = 0f,
            StaticSolids = solids,
            Doors = doors,
            Zones = zones,
            OffMeshLinks = links
        };
    }

    /// <summary>
    /// Layout B: lower floor (Y=0) with a walkable area directly beneath the upper mezzanine (Y=3.0),
    /// connected by a single gentle ramp (~16.7 deg) gated at its base by door.ramp.
    /// Reaching the same XZ coordinates on the lower floor must not satisfy goal arrival.
    /// </summary>
    public static TraversalWorldLayout CreateRampUpperLevel(
        int seed,
        bool rampDoorStartsClosed = true)
    {
        var rng = new Random(seed);
        var startJitterX = (float)(rng.NextDouble() * 1.2 - 0.6); // [-0.6, +0.6]
        var goalJitterX = (float)(rng.NextDouble() * 1.2 - 0.6);  // [-0.6, +0.6]

        var startFeet = new Vector3(-3.5f + startJitterX, 0f, 6.0f);
        var goalFeet = new Vector3(goalJitterX, 3.0f, -6.0f);

        var floorColor = new Vector3(0.14f, 0.16f, 0.20f);
        var upperFloorColor = new Vector3(0.20f, 0.26f, 0.34f);
        var rampColor = new Vector3(0.24f, 0.34f, 0.28f);
        var wallColor = new Vector3(0.32f, 0.36f, 0.42f);
        var doorColor = new Vector3(0.85f, 0.20f, 0.15f);

        // Ramp rises from (X=9, Y=0, Z=6) to (X=9, Y=3, Z=-4): slope = atan(3/10) ≈ 16.7 degrees.
        // Meets floor.upper cleanly at Z=-4.0 without passing underneath the upper slab.
        const float rampRise = 3.0f;
        const float rampRun = 10.0f;
        const float rampThickness = 0.4f;
        var slopeAngle = MathF.Atan2(rampRise, rampRun);
        var rampLength = MathF.Sqrt(rampRise * rampRise + rampRun * rampRun);
        var cosA = MathF.Cos(slopeAngle);
        var sinA = MathF.Sin(slopeAngle);
        var rampCenter = new Vector3(
            9.0f,
            1.5f - (rampThickness * 0.5f) * cosA,
            1.0f - (rampThickness * 0.5f) * sinA);
        var rampRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, slopeAngle);

        var solids = new List<SolidBoxSpec>
        {
            // Lower floor: X in [-8, 12], Z in [-10, 10], top at Y=0.
            new("floor.lower", new Vector3(2f, -0.5f, 0f), new Vector3(20f, 1f, 20f), Quaternion.Identity, floorColor, IsFloorSurface: true),

            // Upper mezzanine directly above (0, 0, -6): X in [-6, 11.5], Z in [-9, -4], top at Y=3.0.
            // Underside at Y=2.6 leaves 2.6m > 1.85m clearance so the lower floor beneath remains walkable.
            new("floor.upper", new Vector3(2.75f, 2.8f, -6.5f), new Vector3(17.5f, 0.4f, 5.0f), Quaternion.Identity, upperFloorColor, IsFloorSurface: true),

            // Ramp connecting lower floor (Z=6, Y=0) to upper floor (Z=-4, Y=3.0) along X in [7, 11].
            new("ramp.main", rampCenter, new Vector3(4.0f, rampThickness, rampLength), rampRotation, rampColor, IsFloorSurface: true),

            // Outer perimeter walls (tall enough to enclose upper level, height 6m).
            new("wall.west", new Vector3(-8.5f, 3.0f, 0f), new Vector3(1f, 6f, 22f), Quaternion.Identity, wallColor),
            new("wall.east", new Vector3(12.5f, 3.0f, 0f), new Vector3(1f, 6f, 22f), Quaternion.Identity, wallColor),
            new("wall.north", new Vector3(2f, 3.0f, -10.5f), new Vector3(22f, 6f, 1f), Quaternion.Identity, wallColor),
            new("wall.south", new Vector3(2f, 3.0f, 10.5f), new Vector3(22f, 6f, 1f), Quaternion.Identity, wallColor),

            // Side guide wall along the left edge of the ramp so the only ramp access is through door.ramp at Z=6.8.
            new("wall.ramp_guard", new Vector3(6.6f, 2.25f, 1.4f), new Vector3(0.8f, 4.5f, 10.8f), Quaternion.Identity, wallColor),

            // Short guardrail along the south edge of the upper mezzanine (X in [-6, 6.2], Z=-3.9) to keep movement clean.
            new("wall.upper_rail", new Vector3(0.1f, 3.6f, -3.9f), new Vector3(12.2f, 1.2f, 0.4f), Quaternion.Identity, wallColor),
        };

        var doors = new List<DynamicDoorSpec>
        {
            // Single access gate at the base of the ramp: X in [6.8, 12.2], Z=6.8.
            new("door.ramp", new Vector3(9.5f, 1.5f, 6.8f), new Vector3(5.4f, 3.0f, 1.0f), doorColor, rampDoorStartsClosed),
        };

        var zones = new List<CrossingZoneSpec>
        {
            new("zone.lower_start", new BoundingBox3(new Vector3(-7f, -0.2f, 3.5f), new Vector3(-0.5f, 1.2f, 9f)), FloorLevel: 0),
            new("zone.under_goal_lower", new BoundingBox3(new Vector3(-2.5f, -0.2f, -8.5f), new Vector3(2.5f, 1.2f, -3.5f)), FloorLevel: 0),
            new("zone.ramp_gate", new BoundingBox3(new Vector3(6.8f, -0.2f, 5.2f), new Vector3(11.8f, 1.2f, 8.2f)), FloorLevel: 0),
            new("zone.ramp_mid", new BoundingBox3(new Vector3(6.8f, 0.5f, -2.0f), new Vector3(11.8f, 2.8f, 4.0f)), FloorLevel: 0),
            new("zone.upper_goal", new BoundingBox3(new Vector3(-2.5f, 2.5f, -8.5f), new Vector3(2.5f, 3.8f, -3.5f)), FloorLevel: 1),
        };

        return new TraversalWorldLayout
        {
            Kind = TraversalLayoutKind.RampUpperLevel,
            Name = "layout-b-ramp-upper",
            Seed = seed,
            AgentStartFeet = startFeet,
            GoalFeet = goalFeet,
            GoalVisualSize = new Vector3(1.0f, 2.0f, 1.0f),
            ExpectedGoalFloorLevel = 1,
            ExpectedGoalFloorY = 3.0f,
            StaticSolids = solids,
            Doors = doors,
            Zones = zones,
            OffMeshLinks = []
        };
    }
}
