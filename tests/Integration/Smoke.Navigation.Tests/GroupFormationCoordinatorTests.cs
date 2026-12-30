using System.Numerics;
using Smoke.Navigation;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class GroupFormationCoordinatorTests
{
    [Fact]
    public void AssignsStableExclusiveSlotsHandlesNarrowCorridorBlockAndRedistribution()
    {
        // 2 wide wing slots (X = +-3) + 3 narrow column slots (X = 0, Z = -1, -2, -3)
        FormationSlotOffset[] slots =
        [
            new(new(-3f, 0f, 0f), IsExclusive: true, Priority: 2),
            new(new(3f, 0f, 0f), IsExclusive: true, Priority: 2),
            new(new(0f, 0f, -1f), IsExclusive: true, Priority: 1),
            new(new(0f, 0f, -2f), IsExclusive: true, Priority: 1),
            new(new(0f, 0f, -3f), IsExclusive: true, Priority: 1)
        ];

        var coord = new GroupFormationCoordinator(slots);
        coord.SetReference(new(0, 0, 0), Vector3.UnitZ);

        var m1 = new GroupMemberId(1);
        var m2 = new GroupMemberId(2);
        var m3 = new GroupMemberId(3);
        Assert.True(coord.AddMember(m1, new(-2.8f, 0, 0)));
        Assert.True(coord.AddMember(m2, new(2.8f, 0, 0)));
        Assert.True(coord.AddMember(m3, new(0f, 0, -1.2f)));

        // Open ground: all slots reachable
        bool OpenGround(Vector3 _, Vector3 desired, out Vector3 resolved)
        {
            resolved = desired;
            return true;
        }

        coord.UpdateAssignments(OpenGround);
        Assert.True(coord.TryGetAssignment(m1, out var a1Before));
        Assert.True(coord.TryGetAssignment(m2, out var a2Before));
        Assert.True(coord.TryGetAssignment(m3, out var a3Before));
        Assert.Equal(3, new HashSet<int> { a1Before.SlotIndex, a2Before.SlotIndex, a3Before.SlotIndex }.Count);

        // Reference moves forward: assignments stay STABLE (no slot swapping)
        coord.SetReference(new(0, 0, 4f), Vector3.UnitZ);
        coord.UpdateAssignments(OpenGround);
        Assert.True(coord.TryGetAssignment(m1, out var a1Moved));
        Assert.True(coord.TryGetAssignment(m2, out var a2Moved));
        Assert.True(coord.TryGetAssignment(m3, out var a3Moved));
        Assert.Equal(a1Before.SlotIndex, a1Moved.SlotIndex);
        Assert.Equal(a2Before.SlotIndex, a2Moved.SlotIndex);
        Assert.Equal(a3Before.SlotIndex, a3Moved.SlotIndex);

        // Enter narrow corridor (|X| <= 1.5f walkable): wing slots become unreachable, members redistribute into column without collisions
        bool NarrowCorridor(Vector3 _, Vector3 desired, out Vector3 resolved)
        {
            if (MathF.Abs(desired.X) > 1.5f)
            {
                resolved = default;
                return false;
            }
            resolved = desired;
            return true;
        }

        coord.UpdateAssignments(NarrowCorridor);
        Span<GroupSlotAssignment> assignments = stackalloc GroupSlotAssignment[3];
        Assert.Equal(3, coord.CopyAssignments(assignments));

        var usedExclusiveSlots = new HashSet<int>();
        for (var i = 0; i < 3; i++)
        {
            Assert.True(assignments[i].IsReachable);
            Assert.InRange(assignments[i].SlotIndex, 2, 4);
            Assert.True(usedExclusiveSlots.Add(assignments[i].SlotIndex), "Duplicate exclusive slot assigned!");
        }

        // Member exits and a new member enters -> redistributes cleanly with zero collisions
        Assert.True(coord.RemoveMember(m2));
        var m4 = new GroupMemberId(4);
        Assert.True(coord.AddMember(m4, new(0, 0, -2.5f)));
        coord.UpdateAssignments(NarrowCorridor);

        usedExclusiveSlots.Clear();
        Assert.Equal(3, coord.CopyAssignments(assignments));
        for (var i = 0; i < 3; i++)
        {
            Assert.True(assignments[i].IsReachable);
            Assert.True(usedExclusiveSlots.Add(assignments[i].SlotIndex));
        }
    }

    [Fact]
    public void MeasuresBoundedQueriesPerStepAsGroupGrowsAndZeroAllocSteeredVelocities()
    {
        const int slotCount = 16;
        var slots = new FormationSlotOffset[slotCount];
        for (var i = 0; i < slotCount; i++)
            slots[i] = new FormationSlotOffset(new((i % 4 - 1.5f) * 1.5f, 0f, -(i / 4) * 1.5f));

        int[] groupSizes = [4, 8, 16];
        int[] queriesPerStepUnbounded = new int[groupSizes.Length];
        int[] queriesPerStepBudgeted = new int[groupSizes.Length];
        Span<Vector3> velocitiesBuf = stackalloc Vector3[16];

        for (var g = 0; g < groupSizes.Length; g++)
        {
            var coord = new GroupFormationCoordinator(slots);
            coord.SetReference(Vector3.Zero, Vector3.UnitZ);
            for (var i = 0; i < groupSizes[g]; i++)
                coord.AddMember(new GroupMemberId(i + 1), new(i * 0.5f, 0, -i * 0.5f));

            static bool AlwaysReachable(Vector3 _, Vector3 desired, out Vector3 resolved)
            {
                resolved = desired;
                return true;
            }

            // Initial assignment
            coord.UpdateAssignments(AlwaysReachable);
            // Steady-state step: each member only re-validates its own stable slot (at most groupSize queries, never groupSize * slotCount)
            coord.UpdateAssignments(AlwaysReachable);
            queriesPerStepUnbounded[g] = coord.LastStepQueryCount;
            Assert.Equal(groupSizes[g], queriesPerStepUnbounded[g]);

            // With tight per-step query budget (4): never exceeds budget
            coord.UpdateAssignments(AlwaysReachable, maxQueriesPerStep: 4);
            queriesPerStepBudgeted[g] = coord.LastStepQueryCount;
            Assert.True(queriesPerStepBudgeted[g] <= 4);

            // Warm up and verify zero allocations in ComputeSteeredVelocities
            var velocities = velocitiesBuf[..groupSizes[g]];
            var avoidance = AvoidanceSettings.Default;
            coord.ComputeSteeredVelocities(in avoidance, velocities);

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var step = 0; step < 50; step++)
                coord.ComputeSteeredVelocities(in avoidance, velocities);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0L, allocated);
        }

        // Queries grow linearly with assigned members (1 per member), never quadratically (members * slots)
        Assert.True(queriesPerStepUnbounded[0] < queriesPerStepUnbounded[1]);
        Assert.True(queriesPerStepUnbounded[1] < queriesPerStepUnbounded[2]);
        Assert.Equal(16, queriesPerStepUnbounded[2]);
    }
}
