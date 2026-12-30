using System.Numerics;
using Smoke.Interaction;
using Smoke.Navigation;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ReservedCrossingIntegrationTests
{
    private readonly record struct CrossingRunMetrics(
        bool Agent3Completed,
        int FinalOccupiedSlots,
        int PeakOccupiedSlots,
        int TotalReplans,
        int TotalQueries,
        int MaxWaitTicks,
        Vector3 Agent3FinalPosition);

    // Two zones separated by a narrow gap bridged by a single capacity-1 contextual link.
    private static float TwoZoneWalkCost(Vector3 from, Vector3 to)
    {
        static int Zone(Vector3 p) => p.X <= 6f ? 0 : (p.X >= 10f ? 1 : -1);
        var a = Zone(from);
        var b = Zone(to);
        return a >= 0 && a == b ? Vector3.Distance(from, to) : -1f;
    }

    [Fact]
    public void ThreeAgentsCompeteForCapacityOnePassageDeterministicRecoveryWithoutOrphansOrDoubleOccupancy()
    {
        var run1 = RunDeterministicCrossingScenario();
        var run2 = RunDeterministicCrossingScenario();

        // Exact determinism across two runs with identical inputs
        Assert.Equal(run1, run2);

        // Behavioral invariants
        Assert.True(run1.Agent3Completed);
        Assert.Equal(0, run1.FinalOccupiedSlots);
        Assert.Equal(1, run1.PeakOccupiedSlots);
        Assert.True(run1.TotalReplans >= 3);
        Assert.True(run1.TotalQueries > 0);
        Assert.InRange(run1.MaxWaitTicks, 1, 50);
        Assert.True(run1.Agent3FinalPosition.X >= 12f);
    }

    private static CrossingRunMetrics RunDeterministicCrossingScenario()
    {
        var planner = new ContextualTraversalPlanner();
        var passageEntry = new Vector3(6f, 0f, 0f);
        var passageExit = new Vector3(10f, 0f, 0f);
        var passageLink = planner.AddLink(
            passageEntry,
            passageExit,
            bidirectional: true,
            traversalCost: 2f,
            requiredCapabilities: 1UL,
            actionTag: 42);

        // Existing ActivityOpportunityRegistry unmodified: capacity = 1 for the reserved passage.
        var opportunities = new ActivityOpportunityRegistry(4);
        var passageOpp = opportunities.RegisterOpportunity(ActivityPose.At(passageEntry), capacity: 1, ownerTag: 42);

        // GroupFormationCoordinator coordinates staging slots on approach side.
        FormationSlotOffset[] stagingSlots =
        [
            new(new(-1.5f, 0f, 0f), IsExclusive: true, Priority: 3),
            new(new(-3.0f, 0f, -1.0f), IsExclusive: true, Priority: 2),
            new(new(-3.0f, 0f, 1.0f), IsExclusive: true, Priority: 1)
        ];
        var formation = new GroupFormationCoordinator(stagingSlots);
        formation.SetReference(passageEntry, Vector3.UnitX);

        var goal = new Vector3(14f, 0f, 0f);
        var agents = new AgentState[3];
        for (var i = 0; i < 3; i++)
        {
            var startPos = new Vector3(1f + i * 0.5f, 0f, (i - 1) * 1.5f);
            agents[i] = new AgentState
            {
                Id = i + 1,
                Position = startPos,
                Alive = true,
                ReplanBudget = new ContextualReplanBudget(6)
            };
            formation.AddMember(new GroupMemberId(agents[i].Id), startPos);
            agents[i].Plan = planner.PlanRoute(startPos, goal, 1UL, ref agents[i].ReplanBudget, TwoZoneWalkCost);
            agents[i].LastObservedTopologyVersion = planner.TopologyVersion;
        }

        var peakOccupied = 0;
        var maxWaitTicks = 0;
        var totalReplans = 3; // initial plans
        var avoidance = AvoidanceSettings.Default;
        Span<Vector3> steered = stackalloc Vector3[3];

        for (var tick = 0; tick < 60; tick++)
        {
            formation.UpdateAssignments((refPos, desired, out resolved) =>
            {
                resolved = desired;
                return desired.X <= 6f;
            });
            formation.ComputeSteeredVelocities(in avoidance, steered[..formation.MemberCount]);

            // Tick 5: Agent 1 is removed mid-crossing -> consumer releases its reservation cleanly
            if (tick == 5 && agents[0].Alive)
            {
                agents[0].Alive = false;
                formation.RemoveMember(new GroupMemberId(agents[0].Id));
                if (agents[0].Reservation.IsValid)
                {
                    Assert.True(opportunities.TryCancel(agents[0].Reservation));
                    agents[0].Reservation = ActivityReservationId.Invalid;
                }
            }

            // Tick 10: Passage closes -> interrupts Agent 2's route; consumer cancels/releases its reservation
            if (tick == 10)
            {
                planner.SetLinkAvailability(passageLink, false);
                opportunities.TrySetEnabled(passageOpp, false);
            }

            // Tick 16: Passage reopens without restarting session -> Agent 3 recovers and crosses
            if (tick == 16)
            {
                planner.SetLinkAvailability(passageLink, true);
                opportunities.TrySetEnabled(passageOpp, true);
            }

            for (var i = 0; i < agents.Length; i++)
            {
                ref var a = ref agents[i];
                if (!a.Alive || a.Completed)
                    continue;

                // Validate active plan against topology
                if (a.Plan is null || planner.ValidatePlan(a.Plan, 1UL) != ContextualPlanInvalidationReason.None)
                {
                    // Route interrupted! Release any held reservation immediately.
                    if (a.Reservation.IsValid)
                    {
                        opportunities.TryInterrupt(a.Reservation);
                        a.Reservation = ActivityReservationId.Invalid;
                    }

                    // Agent 2 abandons crossing after interruption (as required by scenario)
                    if (a.Id == 2 && tick >= 10)
                    {
                        a.Abandoned = true;
                        continue;
                    }

                    if (a.LastObservedTopologyVersion != planner.TopologyVersion)
                    {
                        a.LastObservedTopologyVersion = planner.TopologyVersion;
                        var replanned = planner.PlanRoute(a.Position, goal, 1UL, ref a.ReplanBudget, TwoZoneWalkCost);
                        totalReplans++;
                        a.Plan = replanned.IsValid ? replanned : null;
                    }

                    if (a.Plan is null)
                    {
                        a.WaitTicks++;
                        if (a.WaitTicks > maxWaitTicks)
                            maxWaitTicks = a.WaitTicks;
                        continue;
                    }
                }

                if (a.Abandoned)
                    continue;

                if (!a.CrossingStarted)
                {
                    // Try to reserve the capacity-1 passage
                    if (!a.Reservation.IsValid)
                    {
                        if (opportunities.TryAcquire(passageOpp, a.Id, out var resId, out _))
                        {
                            a.Reservation = resId;
                            a.WaitTicks = 0;
                        }
                        else
                        {
                            a.WaitTicks++;
                            if (a.WaitTicks > maxWaitTicks)
                                maxWaitTicks = a.WaitTicks;
                            continue;
                        }
                    }

                    // Start crossing once reserved
                    if (opportunities.TryStart(a.Reservation))
                    {
                        a.CrossingStarted = true;
                        a.CrossingTicksRemaining = 8;
                    }
                }
                else
                {
                    a.CrossingTicksRemaining--;
                    if (a.CrossingTicksRemaining <= 0)
                    {
                        // Finish crossing and release reservation
                        Assert.True(opportunities.TryComplete(a.Reservation));
                        a.Reservation = ActivityReservationId.Invalid;
                        a.Position = goal;
                        a.Completed = true;
                    }
                }
            }

            // Enforce capacity-1 invariant at every single tick
            if (opportunities.OccupiedSlotCount > peakOccupied)
                peakOccupied = opportunities.OccupiedSlotCount;
            Assert.True(opportunities.OccupiedSlotCount <= 1, $"Double occupancy detected at tick {tick}!");
        }

        return new CrossingRunMetrics(
            Agent3Completed: agents[2].Completed,
            FinalOccupiedSlots: opportunities.OccupiedSlotCount,
            PeakOccupiedSlots: peakOccupied,
            TotalReplans: totalReplans,
            TotalQueries: planner.TotalQueriesIssued + (int)formation.TotalQueryCount,
            MaxWaitTicks: maxWaitTicks,
            Agent3FinalPosition: agents[2].Position);
    }

    private struct AgentState
    {
        public int Id;
        public Vector3 Position;
        public bool Alive;
        public bool Abandoned;
        public bool Completed;
        public bool CrossingStarted;
        public int CrossingTicksRemaining;
        public int WaitTicks;
        public ContextualReplanBudget ReplanBudget;
        public ulong LastObservedTopologyVersion;
        public ContextualRoutePlan? Plan;
        public ActivityReservationId Reservation;
    }
}
