using Smoke.Core;
using Smoke.Hosting;
using Smoke.Persistence;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class WorldSequenceAndIntegrationTests
{
    [Fact]
    public void TriggerVolumesEmitExactEdgesRespectCooldownOneShotAndZeroAllocations()
    {
        var tracker = new WorldTriggerTracker(capacity: 4);
        tracker.Register(new TriggerVolumeDefinition(
            TriggerId: 1,
            Center: new Vector3(0, 0, 0),
            Size: new Vector3(2, 2, 2),
            OneShot: true));
        tracker.Register(new TriggerVolumeDefinition(
            TriggerId: 2,
            Center: new Vector3(5, 0, 0),
            Size: new Vector3(2, 2, 2),
            OneShot: false,
            CooldownMicroseconds: 1_000_000,
            ConditionId: 10));

        var bus = new GameEventBus();
        bus.Reserve<TriggerVolumeEvent>(16);

        bool conditionMet = false;
        var t0 = new SimulationTime(0);
        tracker.Evaluate(new Vector3(0, 0, 0), t0, id => id == 10 && conditionMet, bus);
        Assert.Equal(1, bus.Count<TriggerVolumeEvent>());
        Assert.Equal(TriggerEdgeKind.Enter, bus.Read<TriggerVolumeEvent>()[0].Edge);
        Assert.True(tracker.IsConsumed(1));

        // Exit then re-enter one-shot volume does NOT fire Enter again.
        bus.ClearAll();
        tracker.Evaluate(new Vector3(-10, 0, 0), new SimulationTime(100_000), id => conditionMet, bus);
        Assert.Equal(TriggerEdgeKind.Exit, bus.Read<TriggerVolumeEvent>()[0].Edge);
        bus.ClearAll();
        tracker.Evaluate(new Vector3(0, 0, 0), new SimulationTime(200_000), id => conditionMet, bus);
        Assert.Equal(0, bus.Count<TriggerVolumeEvent>());

        // Conditioned volume does not fire Enter while condition is false (moving out of volume 1 emits Exit for volume 1).
        tracker.Evaluate(new Vector3(5, 0, 0), new SimulationTime(300_000), id => id == 10 && conditionMet, bus);
        Assert.DoesNotContain(bus.Read<TriggerVolumeEvent>().ToArray(), e => e.TriggerId == 2 && e.Edge == TriggerEdgeKind.Enter);

        // Exit, set condition true, enter -> fires; exit and re-enter during cooldown -> blocked; after cooldown -> fires.
        tracker.Evaluate(new Vector3(10, 0, 0), new SimulationTime(400_000), id => id == 10 && conditionMet, bus);
        conditionMet = true;
        bus.ClearAll();
        tracker.Evaluate(new Vector3(5, 0, 0), new SimulationTime(500_000), id => id == 10 && conditionMet, bus);
        Assert.Equal(1, bus.Count<TriggerVolumeEvent>());
        tracker.Evaluate(new Vector3(10, 0, 0), new SimulationTime(600_000), id => id == 10 && conditionMet, bus);
        bus.ClearAll();
        tracker.Evaluate(new Vector3(5, 0, 0), new SimulationTime(700_000), id => id == 10 && conditionMet, bus);
        Assert.Equal(0, bus.Count<TriggerVolumeEvent>()); // within 1s cooldown
        tracker.Evaluate(new Vector3(10, 0, 0), new SimulationTime(1_600_000), id => id == 10 && conditionMet, bus);
        bus.ClearAll();
        tracker.Evaluate(new Vector3(5, 0, 0), new SimulationTime(1_700_000), id => id == 10 && conditionMet, bus);
        Assert.Equal(1, bus.Count<TriggerVolumeEvent>());

        // Zero allocations in steady-state Evaluate.
        Func<int, bool> cond = static _ => true;
        bus.ClearAll();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            bus.ClearAll();
            tracker.Evaluate(new Vector3(20, 0, 0), new SimulationTime(2_000_000 + i * 16_666), cond, bus);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void SequenceRunnerEnforcesWorkBudgetSignalsPauseUnloadCancelAndRateIndependence()
    {
        // Work budget prevents infinite instant chains.
        var runner = new WorldSequenceRunner(sequenceCapacity: 4, signalQueueCapacity: 4, maxStepsPerTick: 5);
        var longSteps = new SequenceStep[12];
        for (int i = 0; i < longSteps.Length; i++)
            longSteps[i] = new SequenceStep(SequenceStepKind.InvokeAction, PayloadId: i + 1);
        runner.Register(new SequenceDefinition(1, longSteps, oneShot: true, ownerTag: 42));
        Assert.True(runner.TryStart(1));

        var log = new List<int>();
        runner.Step(16_666, id => log.Add(id));
        Assert.True(runner.LastTickHitWorkBudget);
        Assert.Equal(5, log.Count);

        // Pause halts advancement.
        runner.IsPaused = true;
        runner.Step(16_666, id => log.Add(id));
        Assert.Equal(5, log.Count);
        runner.IsPaused = false;

        // Cancel by scene unload ownerTag stops running sequence cleanly.
        Assert.Equal(1, runner.CancelByOwnerTag(42));
        Assert.Equal(SequenceRunState.Cancelled, runner.GetState(1));

        // Signal queue overflow returns false without silently dropping.
        for (int i = 0; i < 4; i++)
            Assert.True(runner.TryEmitSignal(100 + i));
        Assert.False(runner.TryEmitSignal(999));

        // Same fixed-step simulation across 30/60/120 Hz render rates produces identical trace.
        string trace30 = RunAtRenderRate(30);
        string trace60 = RunAtRenderRate(60);
        string trace120 = RunAtRenderRate(120);
        Assert.Equal(trace60, trace30);
        Assert.Equal(trace60, trace120);

        static string RunAtRenderRate(int renderHz)
        {
            var seq = new WorldSequenceRunner(sequenceCapacity: 4, signalQueueCapacity: 8);
            seq.Register(new SequenceDefinition(1, [
                new SequenceStep(SequenceStepKind.InvokeAction, 10),
                new SequenceStep(SequenceStepKind.WaitDuration, DurationMicroseconds: 500_000),
                new SequenceStep(SequenceStepKind.EmitSignal, 77),
                new SequenceStep(SequenceStepKind.InvokeAction, 20)
            ]));
            seq.Register(new SequenceDefinition(2, [
                new SequenceStep(SequenceStepKind.WaitSignal, 77),
                new SequenceStep(SequenceStepKind.InvokeAction, 30)
            ]));
            seq.TryStart(1);
            seq.TryStart(2);

            const long fixedStepUs = 16_667; // ~60 Hz sim
            long renderStepUs = 1_000_000 / renderHz;
            long accum = 0;
            long totalUs = 0;
            var events = new List<string>();
            while (totalUs < 1_000_000)
            {
                totalUs += renderStepUs;
                accum += renderStepUs;
                while (accum >= fixedStepUs)
                {
                    accum -= fixedStepUs;
                    seq.Step(fixedStepUs, id => events.Add($"act:{id}"));
                }
            }
            return string.Join(",", events);
        }
    }

    [Fact]
    public async Task IntegratedFlow02_03_04_HandlesFailureRetryOneShotSequenceAndCheckpointRestore()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new StageCatalog(
            [
                new StageDefinition("area-a", [new EntryPointDefinition("start", new(0, 0, 0), Quaternion.Identity)]),
                new StageDefinition("area-b", [new EntryPointDefinition("north-entry", new(10, 0, 0), Quaternion.Identity)])
            ],
            [
                new StageTransitionDefinition("area-a", "area-b", "north-entry"),
                new StageTransitionDefinition("area-b", "area-a", "start")
            ]);

        var residency = new SceneResidencyController(maxResidentScenes: 4);
        var bus = new GameEventBus();
        bus.Reserve<TriggerVolumeEvent>(16);
        var transitions = new StageTransitionCoordinator(catalog, residency, bus);
        var triggers = new WorldTriggerTracker(capacity: 4);
        var sequences = new WorldSequenceRunner(sequenceCapacity: 4);
        var checkpoint = new CheckpointCoordinator(catalog, "area-a", "start");
        checkpoint.RegisterParticipant(triggers);
        checkpoint.RegisterParticipant(sequences);

        triggers.Register(new TriggerVolumeDefinition(
            TriggerId: 100,
            Center: new Vector3(10, 0, 0),
            Size: new Vector3(2, 2, 2),
            OneShot: true,
            OwnerTag: 2));
        sequences.Register(new SequenceDefinition(
            sequenceId: 200,
            [
                new SequenceStep(SequenceStepKind.InvokeAction, 1),
                new SequenceStep(SequenceStepKind.WaitDuration, DurationMicroseconds: 50_000),
                new SequenceStep(SequenceStepKind.InvokeAction, 2)
            ],
            oneShot: true,
            ownerTag: 2));

        var trace = new List<string>();
        transitions.EnterDirect("area-a", "start", new PreparedScene(new GameScene()));
        trace.Add($"enter:{transitions.CurrentStageId}");

        // First transition attempt fails during preparation -> Area A stays valid.
        transitions.RequestTransition("area-b", "north-entry",
            _ => ValueTask.FromException<PreparedScene>(new InvalidOperationException("transient prep error")),
            cancellationToken: ct);
        await transitions.WaitPendingPreparationAsync(ct);
        Assert.Equal("area-a", transitions.CurrentStageId);
        trace.Add("prep-failed-stayed-a");

        // Retry succeeds and commits at frame boundary.
        transitions.RequestTransition("area-b", "north-entry",
            _ => ValueTask.FromResult(new PreparedScene(new GameScene())),
            cancellationToken: ct);
        await transitions.WaitPendingPreparationAsync(ct);
        Assert.True(transitions.TryCommitPending(renderer: null, out var entryB));
        checkpoint.SetLocation("area-b", entryB.EntryId, simulationStep: 10);
        trace.Add($"committed:{transitions.CurrentStageId}@{entryB.EntryId}");

        // Arriving at entryB enters trigger 100 -> starts one-shot sequence 200.
        triggers.Evaluate(entryB.Position, new SimulationTime(100_000), eventBus: bus, onEdge: e =>
        {
            if (e.TriggerId == 100 && e.Edge == TriggerEdgeKind.Enter)
            {
                trace.Add("trigger:100");
                sequences.TryStart(200);
            }
        });
        sequences.Step(60_000, actionId => trace.Add($"seq-action:{actionId}"));
        Assert.Equal(SequenceRunState.Completed, sequences.GetState(200));
        Assert.True(sequences.IsConsumed(200));

        // Save checkpoint AFTER one-shot sequence completed.
        byte[] saved = checkpoint.CaptureBytes(transitions);

        // Restore checkpoint and re-evaluate volume at entryB: one-shot trigger & sequence must NOT repeat!
        int countBeforeRestore = trace.Count;
        checkpoint.RestoreBytes(saved);
        triggers.Evaluate(entryB.Position, new SimulationTime(200_000), eventBus: bus, onEdge: e =>
        {
            if (e.TriggerId == 100 && e.Edge == TriggerEdgeKind.Enter)
            {
                trace.Add("DUPLICATE-TRIGGER");
                sequences.TryStart(200);
            }
        });
        sequences.Step(60_000, actionId => trace.Add($"DUPLICATE-ACTION:{actionId}"));

        Assert.Equal(countBeforeRestore, trace.Count);
        Assert.Equal(
            "enter:area-a,prep-failed-stayed-a,committed:area-b@north-entry,trigger:100,seq-action:1,seq-action:2",
            string.Join(",", trace));
    }
}
