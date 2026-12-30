using Smoke.Navigation;
using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class VehicleNavigationTests
{
    [Fact]
    public void OneWaySegmentsEnforceDirectionality()
    {
        var graph = new VehicleRouteGraph();
        graph.AddNode(1, new Vector3(0f, 0f, 0f));
        graph.AddNode(2, new Vector3(20f, 0f, 0f));
        graph.AddSegment(10, fromNodeId: 1, toNodeId: 2, laneWidthMeters: 3.5f);

        var planner = new VehicleRoutePlanner();
        var profile = VehicleNavigationProfile.DefaultUtility;

        var forward = planner.PlanRoute(graph, 1, 2, in profile);
        Assert.Equal(VehicleRouteStatus.Found, forward.Status);
        Assert.Equal([1, 2], forward.NodeIds);
        Assert.Equal([10], forward.SegmentIds);

        var reverse = planner.PlanRoute(graph, 2, 1, in profile);
        Assert.Equal(VehicleRouteStatus.Unreachable, reverse.Status);
    }

    [Fact]
    public void InfeasibleCurveAndNarrowLaneAreRejectedWhileDetourSucceeds()
    {
        var graph = new VehicleRouteGraph();
        graph.AddNode(1, new Vector3(0f, 0f, 0f));
        graph.AddNode(2, new Vector3(20f, 0f, 0f));
        graph.AddNode(3, new Vector3(10f, 0f, 15f));

        // Direct segment 1->2 has tight curve radius (3m < 5.5m) -> infeasible for truck/utility.
        graph.AddSegment(10, fromNodeId: 1, toNodeId: 2, laneWidthMeters: 4f, minCurveRadiusMeters: 3f);
        // Detour 1->3->2 has wide radius and sufficient width.
        graph.AddSegment(20, fromNodeId: 1, toNodeId: 3, laneWidthMeters: 4f, minCurveRadiusMeters: 12f);
        graph.AddSegment(21, fromNodeId: 3, toNodeId: 2, laneWidthMeters: 4f, minCurveRadiusMeters: 12f);

        var planner = new VehicleRoutePlanner();
        var truck = VehicleNavigationProfile.DefaultUtility; // MinTurningRadius = 5.5m

        var truckPlan = planner.PlanRoute(graph, 1, 2, in truck);
        Assert.Equal(VehicleRouteStatus.Found, truckPlan.Status);
        Assert.Equal([1, 3, 2], truckPlan.NodeIds);

        // Nimble motorbike (radius 2.5m) can take the direct tight curve.
        var bike = truck with { WidthMeters = 0.8f, MinTurningRadiusMeters = 2.5f };
        var bikePlan = planner.PlanRoute(graph, 1, 2, in bike);
        Assert.Equal(VehicleRouteStatus.Found, bikePlan.Status);
        Assert.Equal([1, 2], bikePlan.NodeIds);

        // Narrow destination lane rejects wide vehicle.
        graph.AddNode(4, new Vector3(40f, 0f, 0f));
        graph.AddSegment(30, fromNodeId: 2, toNodeId: 4, laneWidthMeters: 1.5f);
        var narrowPlan = planner.PlanRoute(graph, 1, 4, in truck);
        Assert.Equal(VehicleRouteStatus.Unreachable, narrowPlan.Status);
    }

    [Fact]
    public void MovingBlockageTriggersBoundedReplanOrSafeStop()
    {
        var graph = new VehicleRouteGraph();
        graph.AddNode(1, new Vector3(0f, 0f, 0f));
        graph.AddNode(2, new Vector3(25f, 0f, 0f));
        graph.AddNode(3, new Vector3(50f, 0f, 0f));
        graph.AddNode(4, new Vector3(37.5f, 0f, 18f));

        graph.AddSegment(10, 1, 2, laneWidthMeters: 4f);
        graph.AddSegment(11, 2, 3, laneWidthMeters: 4f); // Primary path ahead
        graph.AddSegment(12, 2, 4, laneWidthMeters: 4f); // Detour leg 1
        graph.AddSegment(13, 4, 3, laneWidthMeters: 4f); // Detour leg 2

        var planner = new VehicleRoutePlanner();
        var profile = VehicleNavigationProfile.DefaultUtility with { MaxReplanAttempts = 1 };
        var follower = new VehicleRouteFollower(planner);

        var initialPlan = planner.PlanRoute(graph, 1, 3, in profile);
        Assert.Equal([1, 2, 3], initialPlan.NodeIds);
        follower.SetPlan(initialPlan, goalNodeId: 3);

        // Vehicle is moving along segment 10 (1->2). Block segment 11 ahead!
        graph.SetSegmentBlocked(11, true);
        var cmdReplan = follower.ComputeCommand(
            graph, in profile,
            position: new Vector3(10f, 0f, 0f),
            forward: Vector3.UnitX,
            currentSpeedMetersPerSecond: 10f);

        Assert.Equal(VehicleFollowState.Replanned, cmdReplan.State);
        Assert.Equal(1, cmdReplan.ReplanAttemptsUsed);
        Assert.Equal([1, 2, 4, 3], follower.ActivePlan!.NodeIds);

        // Now block detour segment 13 too: replan budget (1) is exhausted -> safe stop!
        graph.SetSegmentBlocked(13, true);
        var cmdStop = follower.ComputeCommand(
            graph, in profile,
            position: new Vector3(20f, 0f, 0f),
            forward: Vector3.UnitX,
            currentSpeedMetersPerSecond: 10f);

        Assert.Equal(VehicleFollowState.StoppedSafely, cmdStop.State);
        Assert.Equal(0f, cmdStop.Throttle);
        Assert.Equal(1f, cmdStop.Brake);
    }

    [Fact]
    public void UnloadingAheadRegionCommandsSafeStopAndSyntheticKinematicTrajectoryArrives()
    {
        var graph = new VehicleRouteGraph();
        graph.AddNode(1, new Vector3(0f, 0f, 0f), regionId: 1);
        graph.AddNode(2, new Vector3(30f, 0f, 0f), regionId: 1);
        graph.AddNode(3, new Vector3(60f, 0f, 0f), regionId: 2);

        graph.AddSegment(10, 1, 2, laneWidthMeters: 4f, regionId: 1);
        graph.AddSegment(11, 2, 3, laneWidthMeters: 4f, regionId: 2);

        var planner = new VehicleRoutePlanner();
        var profile = VehicleNavigationProfile.DefaultUtility;
        var follower = new VehicleRouteFollower(planner);

        var plan = planner.PlanRoute(graph, 1, 3, in profile);
        Assert.Equal(VehicleRouteStatus.Found, plan.Status);
        follower.SetPlan(plan, goalNodeId: 3);

        // Unload region 2 while traveling in region 1: no detour exists -> safe stop!
        graph.SetRegionLoaded(2, false);
        var stopCmd = follower.ComputeCommand(
            graph, in profile,
            position: new Vector3(12f, 0f, 0f),
            forward: Vector3.UnitX,
            currentSpeedMetersPerSecond: 12f);

        Assert.Equal(VehicleFollowState.StoppedSafely, stopCmd.State);
        Assert.Equal(1f, stopCmd.Brake);

        // Reload region 2, replan, and drive a simple kinematic vehicle (no PhysicsWorld) to arrival.
        graph.SetRegionLoaded(2, true);
        var resumedPlan = planner.PlanRoute(graph, 1, 3, in profile);
        follower.SetPlan(resumedPlan, goalNodeId: 3);

        var pos = new Vector3(0f, 0f, 0f);
        var fwd = Vector3.UnitX;
        var speed = 0f;
        var arrived = false;
        const float dt = 0.05f;

        for (var step = 0; step < 300; step++)
        {
            var cmd = follower.ComputeCommand(graph, in profile, pos, fwd, speed, arrivalRadiusMeters: 1.5f);
            if (cmd.State == VehicleFollowState.Arrived)
            {
                arrived = true;
                break;
            }

            Assert.Equal(VehicleFollowState.Following, cmd.State);
            speed = Math.Clamp(speed + (cmd.Throttle * 5f - cmd.Brake * profile.MaxDecelerationMetersPerSecondSquared) * dt, 0f, profile.MaxSpeedMetersPerSecond);
            var yawRate = (speed / profile.MinTurningRadiusMeters) * cmd.Steer;
            var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -yawRate * dt);
            fwd = Vector3.Normalize(Vector3.Transform(fwd, rot));
            pos += fwd * (speed * dt);
        }

        Assert.True(arrived, $"Kinematic vehicle failed to reach goal; ended at {pos}.");
    }

    [Fact]
    public void NegativeSegmentIdDoesNotBypassTurnRadius()
    {
        var graph = new VehicleRouteGraph();
        graph.AddNode(1, Vector3.Zero);
        graph.AddNode(2, Vector3.UnitX);
        graph.AddNode(3, Vector3.UnitX + Vector3.UnitZ);
        graph.AddSegment(-1, 1, 2, 5f);
        graph.AddSegment(2, 2, 3, 5f);
        var plan = new VehicleRoutePlanner().PlanRoute(graph, 1, 3, VehicleNavigationProfile.DefaultUtility);
        Assert.Equal(VehicleRouteStatus.Unreachable, plan.Status);
    }

    [Fact]
    public void DetourMustFitTheShortIncomingSegment()
    {
        var graph = new VehicleRouteGraph();
        graph.AddNode(1, Vector3.Zero);
        graph.AddNode(2, Vector3.UnitX * 6);
        graph.AddNode(3, Vector3.UnitX * 46);
        graph.AddNode(4, new Vector3(6, 0, 40));
        graph.AddSegment(10, 1, 2, 4);
        graph.AddSegment(11, 2, 3, 4);
        graph.AddSegment(12, 2, 4, 4);
        graph.AddSegment(13, 4, 3, 4);
        var planner = new VehicleRoutePlanner();
        var profile = VehicleNavigationProfile.DefaultUtility;
        var follower = new VehicleRouteFollower(planner);
        follower.SetPlan(planner.PlanRoute(graph, 1, 3, profile), 3);
        graph.SetSegmentBlocked(11, true);
        var command = follower.ComputeCommand(graph, profile, Vector3.UnitX, Vector3.UnitX, 2);
        Assert.Equal(VehicleFollowState.StoppedSafely, command.State);
        Assert.Equal(1f, command.Brake);
    }
}
