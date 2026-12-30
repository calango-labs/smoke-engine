using System.Numerics;
using Smoke.Navigation;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class ContextualTraversalTests
{
    private const ulong CapVault = 1UL << 0;
    private const ulong CapClimb = 1UL << 1;

    // Two disjoint islands: Island A (x in [0, 10]) and Island B (x in [20, 30]).
    // Points on the same island are directly walkable at Euclidean distance; cross-island walk is impossible (-1).
    private static float TwoIslandWalkCost(Vector3 from, Vector3 to)
    {
        static int Island(Vector3 p) => p.X <= 12f ? 0 : (p.X >= 18f ? 1 : -1);
        var a = Island(from);
        var b = Island(to);
        return a >= 0 && a == b ? Vector3.Distance(from, to) : -1f;
    }

    [Fact]
    public void DifferentiatesWalkFromContextualActionAndSelectsAlternativeRoute()
    {
        var planner = new ContextualTraversalPlanner();
        var fastVault = planner.AddLink(new(10, 0, 0), new(20, 0, 0), bidirectional: false, traversalCost: 2f, requiredCapabilities: CapVault, actionTag: 101);
        var slowBridge = planner.AddLink(new(10, 0, 5), new(20, 0, 5), bidirectional: true, traversalCost: 12f, requiredCapabilities: 0, actionTag: 102);

        var budget = new ContextualReplanBudget(4);
        var plan = planner.PlanRoute(new(0, 0, 0), new(30, 0, 0), CapVault, ref budget, TwoIslandWalkCost);

        Assert.Equal(ContextualRouteStatus.Found, plan.Status);
        Assert.Contains(plan.Segments, s => s.Kind == TraversalSegmentKind.Walk);
        Assert.Contains(plan.Segments, s => s.Kind == TraversalSegmentKind.ContextualAction && s.LinkId == fastVault && s.ActionTag == 101);

        // Disable fastVault -> ValidatePlan detects invalidation, replan selects slowBridge alternative
        Assert.True(planner.SetLinkAvailability(fastVault, false));
        Assert.Equal(ContextualPlanInvalidationReason.LinkUnavailable, planner.ValidatePlan(plan, CapVault));

        var altPlan = planner.PlanRoute(new(0, 0, 0), new(30, 0, 0), CapVault, ref budget, TwoIslandWalkCost);
        Assert.Equal(ContextualRouteStatus.Found, altPlan.Status);
        Assert.Contains(altPlan.Segments, s => s.Kind == TraversalSegmentKind.ContextualAction && s.LinkId == slowBridge && s.ActionTag == 102);
    }

    [Fact]
    public void EnforcesOneWayDirectionAndAgentCapabilities()
    {
        var planner = new ContextualTraversalPlanner();
        planner.AddLink(new(10, 0, 0), new(20, 0, 0), bidirectional: false, traversalCost: 2f, requiredCapabilities: CapClimb, actionTag: 201);

        var budget = new ContextualReplanBudget(8);

        // Incompatible agent (no CapClimb) cannot traverse
        var incompatible = planner.PlanRoute(new(0, 0, 0), new(30, 0, 0), agentCapabilities: CapVault, ref budget, TwoIslandWalkCost);
        Assert.Equal(ContextualRouteStatus.Unreachable, incompatible.Status);

        // Compatible agent succeeds forward (A -> B)
        var forward = planner.PlanRoute(new(0, 0, 0), new(30, 0, 0), agentCapabilities: CapClimb, ref budget, TwoIslandWalkCost);
        Assert.Equal(ContextualRouteStatus.Found, forward.Status);
        Assert.Equal(ContextualPlanInvalidationReason.None, planner.ValidatePlan(forward, CapClimb));
        // Losing capability invalidates existing plan
        Assert.Equal(ContextualPlanInvalidationReason.AgentIncompatible, planner.ValidatePlan(forward, CapVault));

        // Reverse direction (B -> A) is forbidden for one-way link
        var reverse = planner.PlanRoute(new(30, 0, 0), new(0, 0, 0), agentCapabilities: CapClimb, ref budget, TwoIslandWalkCost);
        Assert.Equal(ContextualRouteStatus.Unreachable, reverse.Status);
    }

    [Fact]
    public void TileUnloadInvalidatesPlanAndReplanBudgetCapsUnlimitedReplanning()
    {
        var planner = new ContextualTraversalPlanner();
        planner.AddLink(new(10, 0, 0), new(20, 0, 0), bidirectional: true, traversalCost: 3f, requiredCapabilities: 0, actionTag: 301, tileKey: 42);

        var budget = new ContextualReplanBudget(maxReplans: 2);
        var plan1 = planner.PlanRoute(new(0, 0, 0), new(30, 0, 0), 0, ref budget, TwoIslandWalkCost);
        Assert.Equal(ContextualRouteStatus.Found, plan1.Status);
        Assert.Equal(1, budget.UsedReplans);

        // Unload tile 42 -> existing plan invalidated, replan returns Unreachable
        planner.NotifyTileUnloaded(42);
        Assert.Equal(ContextualPlanInvalidationReason.TileUnloaded, planner.ValidatePlan(plan1, 0));

        var plan2 = planner.PlanRoute(new(0, 0, 0), new(30, 0, 0), 0, ref budget, TwoIslandWalkCost);
        Assert.Equal(ContextualRouteStatus.Unreachable, plan2.Status);
        Assert.Equal(2, budget.UsedReplans);

        // Reload tile 42, but budget is exhausted -> prevents unlimited replanning
        planner.NotifyTileLoaded(42);
        var exhausted = planner.PlanRoute(new(0, 0, 0), new(30, 0, 0), 0, ref budget, TwoIslandWalkCost);
        Assert.Equal(ContextualRouteStatus.ReplanBudgetExhausted, exhausted.Status);

        // Resetting budget window allows planning again
        budget.Reset();
        var recovered = planner.PlanRoute(new(0, 0, 0), new(30, 0, 0), 0, ref budget, TwoIslandWalkCost);
        Assert.Equal(ContextualRouteStatus.Found, recovered.Status);
    }

    [Fact]
    public void PlansContextualLinkAcrossDisconnectedRealNavMeshPlatforms()
    {
        var settings = NavMeshBuildSettings.HumanoidDefault;
        var geom = new NavMeshGeometryBuilder();
        // Platform A: X in [0, 8], Z in [0, 8], Y = 0
        geom.AddBox(new Vector3(4, -0.5f, 4), new Vector3(8, 1f, 8), Quaternion.Identity);
        // Platform B: X in [14, 22], Z in [0, 8], Y = 0 (6m gap -> not walkable directly)
        geom.AddBox(new Vector3(18, -0.5f, 4), new Vector3(8, 1f, 8), Quaternion.Identity);

        var world = NavMeshWorld.BuildSolo(geom, settings);
        var query = world.CreateQuery();
        var extents = new Vector3(2f, 2f, 2f);

        // Direct NavMesh path fails to reach Platform B
        Span<Vector3> direct = stackalloc Vector3[16];
        var directResult = query.PlanPath(new(2, 0, 4), new(20, 0, 4), direct, extents);
        Assert.False(directResult.IsComplete);

        // Adding contextual link bridges the gap
        var planner = new ContextualTraversalPlanner();
        var zipLine = planner.AddLink(new(7, 0, 4), new(15, 0, 4), bidirectional: false, traversalCost: 4f, requiredCapabilities: CapVault, actionTag: 77);
        var budget = new ContextualReplanBudget(3);

        var plan = planner.PlanRoute(query, new(2, 0, 4), new(20, 0, 4), extents, CapVault, ref budget);
        Assert.Equal(ContextualRouteStatus.Found, plan.Status);
        Assert.Equal(3, plan.Segments.Length);
        Assert.Equal(TraversalSegmentKind.Walk, plan.Segments[0].Kind);
        Assert.Equal(TraversalSegmentKind.ContextualAction, plan.Segments[1].Kind);
        Assert.Equal(zipLine, plan.Segments[1].LinkId);
        Assert.Equal(77, plan.Segments[1].ActionTag);
        Assert.Equal(TraversalSegmentKind.Walk, plan.Segments[2].Kind);
        Assert.Equal(ContextualPlanInvalidationReason.None, planner.ValidatePlan(plan, CapVault, navQuery: query, queryHalfExtents: extents));
    }
}
