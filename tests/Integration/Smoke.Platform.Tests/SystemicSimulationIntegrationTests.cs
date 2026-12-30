using Smoke.Core;
using Smoke.Hosting;
using Smoke.Navigation;
using Smoke.Physics;
using Smoke.Simulation;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SystemicSimulationIntegrationTests
{
    [Fact]
    public void AttributesAndSpatialFieldComposeWithSimulationTimelineAndResumeAfterSave()
    {
        const int speedAttrId = 1;
        const long hazardSourceId = 700;

        var timeline = new SimulationTimeline(SimulationTime.FromSeconds(10));
        var field = new SpatialScalarField3D(new SpatialScalarField3DOptions
        {
            CellSizeMeters = 1f,
            MaxActiveCells = 256,
            DissipationRatePerSecond = 0.8f,
            DiffusionRate = 0.5f,
            SleepThreshold = 1e-3f,
            MaxCellValue = 1000f
        });
        var attributes = new AttributeModifierSet();
        attributes.DefineAttribute(speedAttrId, baseValue: 10.0, minValue: 1.0, maxValue: 20.0);

        var entityPos = new Vector3(1.5f, 0.5f, 1.5f);
        field.AddOrUpdateSource(1, new Vector3(0.5f, 0.5f, 0.5f), emissionRatePerSecond: 60f);

        var stepDelta = SimulationTime.FromMilliseconds(200);
        for (var i = 0; i < 15; i++)
        {
            var applied = timeline.Advance(stepDelta);
            field.Step(applied);
            if (field.Sample(entityPos) > 0.25f)
            {
                attributes.AddTimedModifier(
                    speedAttrId,
                    hazardSourceId,
                    AttributeModifierOperation.Multiplicative,
                    0.5,
                    timeline.CurrentTime,
                    SimulationTime.FromSeconds(2),
                    AttributeStackingPolicy.RefreshExpiration);
            }
            attributes.PruneExpired(timeline.CurrentTime);
        }

        // Entity is slowed by the spatial field exposure.
        Assert.Equal(5.0, attributes.EvaluateCached(speedAttrId), precision: 12);

        // Save timeline + attributes state and remove the field source.
        field.RemoveSource(1);
        var timeSnap = timeline.CaptureSnapshot();
        var attrSnap = attributes.CaptureSnapshot();

        var restoredTimeline = new SimulationTimeline();
        restoredTimeline.Restore(in timeSnap);
        var restoredAttributes = new AttributeModifierSet();
        restoredAttributes.Restore(attrSnap);

        // Advance past modifier expiration (3 seconds) on both continuous and restored timelines.
        var postSaveDelta = SimulationTime.FromSeconds(3);
        timeline.Advance(postSaveDelta);
        restoredTimeline.Advance(postSaveDelta);
        field.Step(postSaveDelta);

        attributes.PruneExpired(timeline.CurrentTime);
        restoredAttributes.PruneExpired(restoredTimeline.CurrentTime);

        Assert.Equal(10.0, attributes.EvaluateCached(speedAttrId), precision: 12);
        Assert.Equal(
            attributes.EvaluateCached(speedAttrId),
            restoredAttributes.EvaluateCached(speedAttrId));
    }

    [Fact]
    public void StructuralSupportLossTriggersConsumerToSeverNetworkTransferWithPersistence()
    {
        var support = new StructuralSupportGraph();
        // Bridge: Pier 1 (anchor) -- Deck 2 -- Deck 3
        support.AddPiece(1, isAnchor: true);
        support.AddPiece(2);
        support.AddPiece(3);
        support.AddLink(1, 2);
        support.AddLink(2, 3);

        var network = new ResourceTransferNetwork();
        network.AddNode(1, capacity: 100, initialStock: 80);
        network.AddNode(2, capacity: 100, initialStock: 0);
        network.AddNode(3, capacity: 100, initialStock: 0);
        network.AddConnection(10, fromNodeId: 1, toNodeId: 2, capacityPerStep: 20);
        network.AddConnection(20, fromNodeId: 2, toNodeId: 3, capacityPerStep: 20);

        // While supported, transfer flows normally.
        network.Step();
        Assert.Equal(60, network.GetStock(1));
        Assert.Equal(20, network.GetStock(2));
        Assert.Equal((Int128)80, network.ComputeTotalStock());

        // Plan next step, then bridge link 2-3 fails before application.
        Assert.Equal(2, network.PlanStep());
        support.RemoveLink(2, 3);

        // Consumer rule: sever any transfer connection touching an unsupported structural piece.
        if (support.GetStatus(3) == StructuralSupportStatus.Unsupported)
            network.RemoveConnection(20);

        network.ApplyPlannedStep();
        Assert.Equal(40, network.GetStock(1));
        Assert.Equal(40, network.GetStock(2));
        Assert.Equal(0, network.GetStock(3)); // Severed connection transferred nothing.
        Assert.Equal((Int128)80, network.ComputeTotalStock());

        // Save and restore network state, continue stepping, and verify identical conservation.
        var snap = network.CaptureSnapshot();
        var restored = new ResourceTransferNetwork();
        restored.Restore(snap);

        network.Step();
        restored.Step();

        Assert.Equal(network.GetStock(1), restored.GetStock(1));
        Assert.Equal(network.GetStock(2), restored.GetStock(2));
        Assert.Equal(network.GetStock(3), restored.GetStock(3));
        Assert.Equal((Int128)80, restored.ComputeTotalStock());
    }

    [Fact]
    public async Task VehicleNavigationComposesWithWorldRegionStreamerUnloadAndReload()
    {
        var graph = new VehicleRouteGraph();
        graph.AddNode(1, new Vector3(0f, 0f, 0f), regionId: 1);
        graph.AddNode(2, new Vector3(20f, 0f, 0f), regionId: 1);
        graph.AddNode(3, new Vector3(45f, 0f, 0f), regionId: 2);
        graph.AddSegment(10, 1, 2, laneWidthMeters: 4f, regionId: 1);
        graph.AddSegment(11, 2, 3, laneWidthMeters: 4f, regionId: 2);
        // Start with both regions unloaded until streamer publishes them.
        graph.SetRegionLoaded(1, false);
        graph.SetRegionLoaded(2, false);

        var descriptors = new[]
        {
            new WorldRegionDescriptor("r1", new Vector3(-5f, -5f, -5f), new Vector3(25f, 5f, 5f), 1024),
            new WorldRegionDescriptor("r2", new Vector3(25f, -5f, -5f), new Vector3(55f, 5f, 5f), 1024)
        };

        static long ParseRegionId(string id) => id == "r1" ? 1L : 2L;

        await using var streamer = new WorldRegionStreamer<string>(
            descriptors,
            loadAsync: (desc, _, _) => Task.FromResult(desc.RegionId),
            publishOnOwnerThread: (desc, _) => graph.SetRegionLoaded(ParseRegionId(desc.RegionId), true),
            unpublishOnOwnerThread: (desc, _) => graph.SetRegionLoaded(ParseRegionId(desc.RegionId), false),
            disposePayload: _ => { },
            new WorldRegionStreamerOptions
            {
                MaxResidentRegions = 2,
                MaxConcurrentLoads = 2,
                MaxPublishPerUpdate = 2,
                EnterRadiusMeters = 20f,
                ExitRadiusMeters = 25f
            });

        // Position near border so both r1 and r2 stream in (stays strictly on owner thread).
        for (var i = 0; i < 6; i++)
            streamer.Update(new Vector3(20f, 0f, 0f));

        Assert.True(graph.IsRegionLoaded(1));
        Assert.True(graph.IsRegionLoaded(2));

        var planner = new VehicleRoutePlanner();
        var profile = VehicleNavigationProfile.DefaultUtility;
        var follower = new VehicleRouteFollower(planner);

        var plan = planner.PlanRoute(graph, 1, 3, in profile);
        Assert.Equal(VehicleRouteStatus.Found, plan.Status);
        follower.SetPlan(plan, goalNodeId: 3);

        // Shift interest far left so r2 unloads beyond ExitRadiusMeters.
        for (var i = 0; i < 6; i++)
            streamer.Update(new Vector3(-15f, 0f, 0f));

        Assert.True(graph.IsRegionLoaded(1));
        Assert.False(graph.IsRegionLoaded(2));

        var cmdStopped = follower.ComputeCommand(
            graph, in profile,
            position: new Vector3(10f, 0f, 0f),
            forward: Vector3.UnitX,
            currentSpeedMetersPerSecond: 10f);
        Assert.Equal(VehicleFollowState.StoppedSafely, cmdStopped.State);
        Assert.Equal(1f, cmdStopped.Brake);

        // Move interest back to border so r2 reloads, then replan succeeds.
        for (var i = 0; i < 6; i++)
            streamer.Update(new Vector3(20f, 0f, 0f));

        Assert.True(graph.IsRegionLoaded(2));
        var replanned = planner.PlanRoute(graph, 1, 3, in profile);
        Assert.Equal(VehicleRouteStatus.Found, replanned.Status);
    }

    [Fact]
    public void HostWithPhysicsActiveAndNoVehiclesRunsWithoutOptionalSimulationOverhead()
    {
        using var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        physics.AddStaticBox(new Vector3(50f, 1f, 50f), new Vector3(0f, -0.5f, 0f), Quaternion.Identity);
        var body = physics.AddDynamicBox(Vector3.One, new Vector3(0f, 3f, 0f), Quaternion.Identity, mass: 10f);

        var host = new GameHostBuilder()
            .AddPhysics(physics)
            .Build();

        try
        {
            host.Initialize();

            // Warmup frames.
            for (var i = 0; i < 10; i++)
                host.StepFrame(1.0 / 60.0);

            // Verify body actually simulated under physics and no vehicle contact tracking was attached.
            var posBefore = physics.GetBodyState(body).Position;
            for (var i = 0; i < 20; i++)
                host.StepFrame(1.0 / 60.0);
            var posAfter = physics.GetBodyState(body).Position;

            Assert.True(posAfter.Y < posBefore.Y, "Rigid body should fall under gravity in active physics host.");
            Assert.Equal(0, physics.BreakableConstraintCount);
        }
        finally
        {
            host.Dispose();
        }
    }
}
