using Smoke.Core;
using Smoke.Simulation;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed class AttributeModifierSetTests
{
    private const int MoveSpeedId = 1;
    private const int ArmorId = 2;

    [Fact]
    public void EvaluationIsBitIdenticalUnderInputOrderInversion()
    {
        var forward = new AttributeModifierSet();
        var reversed = new AttributeModifierSet();

        forward.DefineAttribute(MoveSpeedId, baseValue: 10.0, minValue: 0.0, maxValue: 100.0);
        reversed.DefineAttribute(MoveSpeedId, baseValue: 10.0, minValue: 0.0, maxValue: 100.0);

        var specs = new (long Source, AttributeModifierOperation Op, double Value)[]
        {
            (101, AttributeModifierOperation.Additive, 2.3),
            (102, AttributeModifierOperation.Additive, -0.7),
            (103, AttributeModifierOperation.AdditivePercent, 0.15),
            (104, AttributeModifierOperation.AdditivePercent, 0.07),
            (105, AttributeModifierOperation.Multiplicative, 1.125),
            (106, AttributeModifierOperation.Multiplicative, 0.85),
            (107, AttributeModifierOperation.Additive, 1.1)
        };

        foreach (var s in specs)
            forward.AddModifier(MoveSpeedId, s.Source, s.Op, s.Value);

        for (var i = specs.Length - 1; i >= 0; i--)
        {
            var s = specs[i];
            reversed.AddModifier(MoveSpeedId, s.Source, s.Op, s.Value);
        }

        var a = forward.Evaluate(MoveSpeedId, SimulationTime.Zero);
        var b = reversed.Evaluate(MoveSpeedId, SimulationTime.Zero);

        Assert.Equal(BitConverter.DoubleToInt64Bits(a), BitConverter.DoubleToInt64Bits(b));
        // Expected: (10 + 2.3 - 0.7 + 1.1) * (1 + 0.15 + 0.07) * 1.125 * 0.85 = 12.7 * 1.22 * 0.95625 = 14.8161375
        Assert.Equal(14.8161375, a, precision: 12);
    }

    [Fact]
    public void SameSourceStackingPoliciesAndRemoveBySourceWorkAsDocumented()
    {
        var set = new AttributeModifierSet();
        set.DefineAttribute(MoveSpeedId, baseValue: 10.0, minValue: 0.0, maxValue: 50.0);

        // Stack: two effects from the same source both apply and both vanish on RemoveBySource.
        set.AddModifier(MoveSpeedId, sourceId: 42, AttributeModifierOperation.Additive, 3.0, stackingPolicy: AttributeStackingPolicy.Stack);
        set.AddModifier(MoveSpeedId, sourceId: 42, AttributeModifierOperation.Additive, 2.0, stackingPolicy: AttributeStackingPolicy.Stack);
        Assert.Equal(15.0, set.Evaluate(MoveSpeedId, SimulationTime.Zero), precision: 12);

        // Replace: replaces previous effects from the same source & operation.
        set.AddModifier(MoveSpeedId, sourceId: 42, AttributeModifierOperation.Additive, 4.0, stackingPolicy: AttributeStackingPolicy.Replace);
        Assert.Equal(14.0, set.Evaluate(MoveSpeedId, SimulationTime.Zero), precision: 12);

        // KeepStrongest: weaker value ignored, stronger replaces.
        set.AddModifier(MoveSpeedId, sourceId: 42, AttributeModifierOperation.Additive, 1.5, stackingPolicy: AttributeStackingPolicy.KeepStrongest);
        Assert.Equal(14.0, set.Evaluate(MoveSpeedId, SimulationTime.Zero), precision: 12);
        set.AddModifier(MoveSpeedId, sourceId: 42, AttributeModifierOperation.Additive, 7.0, stackingPolicy: AttributeStackingPolicy.KeepStrongest);
        Assert.Equal(17.0, set.Evaluate(MoveSpeedId, SimulationTime.Zero), precision: 12);

        // RefreshExpiration: keeps value, extends deadline.
        var t0 = SimulationTime.FromSeconds(10);
        set.DefineAttribute(ArmorId, baseValue: 5.0);
        set.AddTimedModifier(ArmorId, sourceId: 99, AttributeModifierOperation.Additive, 10.0, t0, SimulationTime.FromSeconds(5));
        set.AddTimedModifier(ArmorId, sourceId: 99, AttributeModifierOperation.Additive, 20.0, t0, SimulationTime.FromSeconds(12), AttributeStackingPolicy.RefreshExpiration);
        Assert.Equal(15.0, set.Evaluate(ArmorId, SimulationTime.FromSeconds(18)), precision: 12);
        Assert.Equal(5.0, set.Evaluate(ArmorId, SimulationTime.FromSeconds(22)), precision: 12);

        // RemoveBySource removes all effects from source 42 and is idempotent on repeat.
        Assert.Equal(1, set.RemoveBySource(42));
        Assert.Equal(0, set.RemoveBySource(42));
        Assert.Equal(10.0, set.Evaluate(MoveSpeedId, SimulationTime.Zero), precision: 12);
    }

    [Fact]
    public void SimultaneousExpirationPrunesAllDueModifiersAtExactDeadline()
    {
        var timeline = new SimulationTimeline(SimulationTime.FromSeconds(100));
        var set = new AttributeModifierSet();
        set.DefineAttribute(MoveSpeedId, baseValue: 10.0);

        var duration = SimulationTime.FromSeconds(5);
        set.AddTimedModifier(MoveSpeedId, sourceId: 1, AttributeModifierOperation.Additive, 4.0, timeline.CurrentTime, duration);
        set.AddTimedModifier(MoveSpeedId, sourceId: 2, AttributeModifierOperation.Multiplicative, 2.0, timeline.CurrentTime, duration);
        set.AddTimedModifier(MoveSpeedId, sourceId: 3, AttributeModifierOperation.Additive, 1.0, timeline.CurrentTime, SimulationTime.FromSeconds(10));

        // 1 microsecond before deadline: all 3 active => (10 + 4 + 1) * 2 = 30.
        timeline.Advance(SimulationTime.FromMicroseconds(4_999_999));
        Assert.Equal(0, set.PruneExpired(timeline.CurrentTime));
        Assert.Equal(30.0, set.EvaluateCached(MoveSpeedId), precision: 12);

        // Exact deadline: both 5s modifiers expire simultaneously => 10 + 1 = 11.
        timeline.Advance(SimulationTime.FromMicroseconds(1));
        Assert.Equal(2, set.PruneExpired(timeline.CurrentTime));
        Assert.Equal(11.0, set.EvaluateCached(MoveSpeedId), precision: 12);
    }

    [Fact]
    public void RejectsInvalidValuesAndBoundsAndHandlesRepeatedRemoval()
    {
        var set = new AttributeModifierSet();
        Assert.Throws<ArgumentOutOfRangeException>(() => set.DefineAttribute(MoveSpeedId, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => set.DefineAttribute(MoveSpeedId, double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => set.DefineAttribute(MoveSpeedId, 5.0, minValue: 10.0, maxValue: 2.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => set.DefineAttribute(MoveSpeedId, 5.0, minValue: double.NaN));

        set.DefineAttribute(MoveSpeedId, baseValue: 5.0, minValue: 0.0, maxValue: 10.0);
        Assert.Throws<ArgumentOutOfRangeException>(() => set.AddModifier(MoveSpeedId, 1, AttributeModifierOperation.Additive, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => set.AddModifier(MoveSpeedId, 1, AttributeModifierOperation.Multiplicative, double.NegativeInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            set.AddTimedModifier(MoveSpeedId, 1, AttributeModifierOperation.Additive, 1.0, SimulationTime.Zero, SimulationTime.FromSeconds(-1)));
        Assert.Throws<KeyNotFoundException>(() => set.AddModifier(999, 1, AttributeModifierOperation.Additive, 1.0));

        // Clamping holds at both ends.
        var handle = set.AddModifier(MoveSpeedId, 1, AttributeModifierOperation.Additive, 50.0);
        Assert.Equal(10.0, set.Evaluate(MoveSpeedId, SimulationTime.Zero));

        // Repeated removal is safe and idempotent.
        Assert.True(set.RemoveModifier(handle));
        Assert.False(set.RemoveModifier(handle));
        Assert.False(set.RemoveModifier(default));
        Assert.Equal(5.0, set.Evaluate(MoveSpeedId, SimulationTime.Zero));
    }

    [Fact]
    public void SaveAndRestoreResumesWithRestoredSimulationTimeline()
    {
        var timeline = new SimulationTimeline(SimulationTime.FromSeconds(50));
        var original = new AttributeModifierSet();
        original.DefineAttribute(MoveSpeedId, baseValue: 10.0, minValue: 0.0, maxValue: 100.0);
        original.AddModifier(MoveSpeedId, sourceId: 10, AttributeModifierOperation.Additive, 5.0);
        original.AddTimedModifier(MoveSpeedId, sourceId: 20, AttributeModifierOperation.Multiplicative, 1.5, timeline.CurrentTime, SimulationTime.FromSeconds(8));

        timeline.Advance(SimulationTime.FromSeconds(3));
        var timeSnapshot = timeline.CaptureSnapshot();
        var attrSnapshot = original.CaptureSnapshot();

        var restoredTimeline = new SimulationTimeline();
        restoredTimeline.Restore(in timeSnapshot);
        var restored = new AttributeModifierSet();
        restored.Restore(attrSnapshot);

        Assert.Equal(
            original.Evaluate(MoveSpeedId, timeline.CurrentTime),
            restored.Evaluate(MoveSpeedId, restoredTimeline.CurrentTime));

        // Advance past expiration on both continuous and restored runs.
        timeline.Advance(SimulationTime.FromSeconds(5));
        restoredTimeline.Advance(SimulationTime.FromSeconds(5));

        Assert.Equal(1, original.PruneExpired(timeline.CurrentTime));
        Assert.Equal(1, restored.PruneExpired(restoredTimeline.CurrentTime));
        Assert.Equal(15.0, restored.EvaluateCached(MoveSpeedId), precision: 12);
        Assert.Equal(original.EvaluateCached(MoveSpeedId), restored.EvaluateCached(MoveSpeedId));
    }

    [Fact]
    public void DuplicateHandlesAreRejectedBeforeReplacingLiveState()
    {
        var set = new AttributeModifierSet();
        set.DefineAttribute(1, 10);
        var handle = set.AddModifier(1, 1, AttributeModifierOperation.Additive, 2);
        var snapshot = set.CaptureSnapshot();
        var item = snapshot.Modifiers[0];
        Assert.Throws<ArgumentException>(() => set.Restore(snapshot with { Modifiers = [item, item] }));
        Assert.True(set.RemoveModifier(handle));
        Assert.Equal(10, set.EvaluateCached(1));
    }

    [Fact]
    public void ExhaustedHandleSpaceDoesNotRemoveTheReplacedEffect()
    {
        var set = new AttributeModifierSet();
        set.DefineAttribute(1, 10);
        set.AddModifier(1, 1, AttributeModifierOperation.Additive, 2);
        set.Restore(set.CaptureSnapshot() with { NextHandle = ulong.MaxValue });
        Assert.Throws<OverflowException>(() => set.AddModifier(1, 1, AttributeModifierOperation.Additive,
            5, stackingPolicy: AttributeStackingPolicy.Replace));
        Assert.Equal(12, set.EvaluateCached(1));
    }
}
