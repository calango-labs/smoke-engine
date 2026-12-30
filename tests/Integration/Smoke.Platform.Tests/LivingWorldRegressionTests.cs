using System.Numerics;
using Smoke.Animation;
using Smoke.Navigation;
using Smoke.Perception;
using Smoke.World;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class LivingWorldRegressionTests
{
    [Fact]
    public void LargeLoopJumpOnlyWritesAvailableContacts()
    {
        var sync = new InteractionSyncCoordinator(loop: true);
        sync.AddParticipant(new(1, 1, 0.5f));
        sync.Start();
        var output = new SyncContactEvent[2];
        Assert.Equal(2, sync.Step(33554432f, output));
        Assert.Equal(33554432, sync.TotalContactsEmitted);
        Assert.Equal(33554432L, sync.CycleIndex);
        Assert.Equal(1, sync.Step(0.5f, output));
        Assert.Throws<OverflowException>(() => sync.Step(float.MaxValue, output));
        Assert.Equal(0.5f, sync.Phase);
    }

    [Fact]
    public void SameChannelRespectsEachHopLimit()
    {
        var graph = new EnvironmentGraph3D();
        var a = graph.AddVolume(default, Vector3.One);
        var b = graph.AddVolume(Vector3.UnitX, Vector3.One);
        graph.AddPassage(a, b, default);
        Assert.True(graph.QueryConnectivity(a, b, 0, static _ => 1, 1).IsConnected);
        Assert.False(graph.QueryConnectivity(a, b, 0, static _ => 1, 0).IsConnected);
    }

    [Fact]
    public void ShorterWeakerRouteCanBeTheOnlyOneWithinBudget()
    {
        var graph = new EnvironmentGraph3D();
        var a = graph.AddVolume(default, Vector3.One);
        var b = graph.AddVolume(Vector3.UnitX, Vector3.One);
        var c = graph.AddVolume(Vector3.UnitY, Vector3.One);
        var d = graph.AddVolume(Vector3.UnitZ, Vector3.One);
        graph.AddPassage(a, b, default);
        graph.AddPassage(b, c, default);
        graph.AddPassage(a, c, default, 1);
        graph.AddPassage(c, d, default);
        var result = graph.QueryConnectivity(a, d, 0, static p => p.StateFlags == 1 ? 0.5f : 1f, 2);
        Assert.Equal(0.5f, result.BestTransmission);
    }

    [Fact]
    public void ExistingAssignmentsCannotMonopolizeQueryBudget()
    {
        var group = new GroupFormationCoordinator([new(default), new(Vector3.UnitX)]);
        group.AddMember(new(1), default);
        group.AddMember(new(2), Vector3.UnitX);
        for (var i = 0; i < 4; i++)
            group.UpdateAssignments(static (Vector3 _, Vector3 p, out Vector3 target) =>
            {
                target = p;
                return true;
            }, maxQueriesPerStep: 1);
        Assert.True(group.TryGetAssignment(new(2), out var assignment));
        Assert.True(assignment.IsReachable);
    }

    [Fact]
    public void DeduplicationFollowsObserverIdentityAcrossInterleavedEvents()
    {
        var propagation = new StimulusPropagator(1);
        var output = new DeliveredStimulus[1];
        propagation.RebuildObservers([new(7, default)]);
        var first = new PropagatedStimulus(1, 5, 0, default, 1, 5, default);
        Assert.Equal(1, propagation.Propagate(first, default, static _ => 1, output));
        Assert.Equal(1, propagation.Propagate(first with { EventId = 2 }, default, static _ => 1, output));
        Assert.Equal(0, propagation.Propagate(first, default, static _ => 1, output));
        propagation.RebuildObservers([new(8, default)]);
        Assert.Equal(1, propagation.Propagate(first, default, static _ => 1, output));
    }

    [Fact]
    public void RollbackFailureLeavesNoPartialPopulationOrRepeatedCleanup()
    {
        var pop = new RegionalPopulation(1);
        pop.Add(0, 3);
        var calls = 0;
        Assert.Throws<InvalidOperationException>(() => pop.TryActivate<int>(0, 3, [0, 1, 2],
            (i, _) => i == 2 ? default : new PersistentEntityId((ulong)i + 1),
            id =>
            {
                calls++;
                if (id.Value == 2) throw new InvalidOperationException();
            }, out _));
        Assert.Equal(3, pop.TotalCount);
        Assert.Equal(2, calls);
    }
}
