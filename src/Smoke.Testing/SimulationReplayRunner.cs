using Smoke.Core;
using Smoke.Extensions;
using System.Collections.ObjectModel;

namespace Smoke.Testing;

public sealed record ReplayResult(SimulationReport Report, ReplayDifference? Difference, string? Limitation)
{
    public bool Matched => Report.Status == SimulationReportStatus.Passed && Limitation == null;
    public bool ReproducedFault { get; init; }
}

public static class SimulationReplayRunner
{
    internal static ReplaySetup Freeze<TGame>(ReplayScenario<TGame> scenario, ReplaySetup setup) where TGame : Game
    {
        if (scenario.Scenario != setup.Scenario || scenario.ContentVersion != setup.ContentVersion)
            throw new InvalidDataException("Unknown scenario or incompatible content version.");
        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in setup.Parameters)
            parameters.Add(pair.Key, pair.Value);
        return setup with { Parameters = new ReadOnlyDictionary<string, string>(parameters) };
    }

    internal static Dictionary<string, ReplayValue> Snapshot<TGame>(ReplayScenario<TGame> scenario,
        GameTestSession<TGame> session) where TGame : Game
    {
        var fields = scenario.Observe(session).OrderBy(p => p.Key, StringComparer.Ordinal)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        SimulationReplay.ValidateState(fields);
        return fields;
    }

    public static async Task<ReplayResult> RunAsync<TGame>(SimulationReplay replay, ReplayScenario<TGame> scenario,
        CancellationToken cancellationToken = default, string? untilCheckpoint = null, int maxSteps = 1_000_000,
        double maxSeconds = 3600, string? runDirectory = null) where TGame : Game
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(maxSteps);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(maxSeconds);
        var data = replay.Data;
        if (!data.Complete)
            throw new InvalidDataException("Incomplete recording.");
        var setup = Freeze(scenario, data.Setup);
        var events = data.Events;
        int end = untilCheckpoint == null ? events.Count - 1 :
            events.FindIndex(e => e.Kind == "checkpoint" && e.Name == untilCheckpoint);
        if (end < 0)
            throw new InvalidDataException("Unknown checkpoint.");
        var evidence = new ReplayEvidence();
        if (untilCheckpoint != null)
            SimulationArtifactPath.ValidateSegment(untilCheckpoint, nameof(untilCheckpoint));
        await using var session = await GameTestSession<TGame>.CreateAsync(() => scenario.Create(setup),
            new GameTestSessionOptions
            {
                Scenario = setup.Scenario, Seed = setup.Seed, Parameters = setup.Parameters,
                FixedStepSeconds = data.FixedStepSeconds, MaxCatchUpSteps = data.MaxCatchUpSteps,
                MaxFrameDeltaSeconds = data.MaxFrameDeltaSeconds, EvidenceRunDirectory = runDirectory
            }, cancellationToken);

        int cursor = 0, steps = 0;
        var budgetClock = new SimulationClock(data.FixedStepSeconds, data.MaxCatchUpSteps, data.MaxFrameDeltaSeconds);
        bool reproducedFault = false;
        ulong frame = 0;
        ReplayDifference? difference = null;
        string? limitation = setup.UncontrolledDependency;

        void Compare(ReplayEvent item, ulong tick)
        {
            var expected = item.State!;
            var actual = Snapshot(scenario, session);
            foreach (var key in expected.Keys.Union(actual.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                expected.TryGetValue(key, out var a);
                actual.TryGetValue(key, out var b);
                if (a != null && b != null && a.Exact == b.Exact &&
                    (a.Number is double x ? b.Number is double y && Math.Abs(x - y) <= a.Tolerance : b.Number == null))
                    continue;
                difference = new(frame, tick, key, a, b);
                evidence.Capture(scenario, session, "divergence");
                break;
            }
        }

        session.AfterStep = tick =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (difference != null)
                return;
            if (cursor <= end && events[cursor].Kind == "fault")
            {
                difference = new(frame, tick, "exception", new(events[cursor].Name), null);
                return;
            }
            if (cursor > end || events[cursor].Kind != "step" || events[cursor].Tick != tick)
            {
                difference = new(frame, tick, "simulationTick", new(Number: cursor <= end ? events[cursor].Tick : null), new(Number: tick));
                return;
            }
            steps++;
            Compare(events[cursor++], tick);
        };

        try
        {
            Execute();
        }
        catch (Exception failure) when (failure is not OperationCanceledException && runDirectory != null)
        {
            try
            {
                if (session.FirstDivergence == null)
                    session.RecordIssue(new("replay_failure", SimulationIssueSeverity.Error, failure.Message));
                await evidence.WriteAsync(runDirectory, replay, session.BuildReport(setup.Scenario, "failure"),
                    difference, CancellationToken.None);
            }
            catch (Exception exportError)
            {
                failure.Data["ReplayExportError"] = exportError;
            }
            throw;
        }
        if (difference is { } d)
            session.RecordIssue(new("replay_divergence", SimulationIssueSeverity.Error,
                $"Field '{d.Field}' diverged at frame {d.Frame}, step {d.Step}."));
        var report = session.BuildReport(setup.Scenario, untilCheckpoint ?? "end");
        if (runDirectory != null)
            await evidence.WriteAsync(runDirectory, replay, report, difference, cancellationToken);
        return new(report, difference, limitation) { ReproducedFault = reproducedFault };

        void Execute()
        {
            while (cursor <= end && difference == null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = events[cursor++];
                switch (item.Kind)
                {
                    case "frame":
                        var delta = item.Delta!.Value;
                        var planned = budgetClock.Advance(delta, item.Pause);
                        if (planned.FixedStepCount > maxSteps - steps || session.TotalRequestedSeconds + delta > maxSeconds)
                        {
                            session.RecordIssue(new("replay_limit", SimulationIssueSeverity.Error, "Frame exceeds execution budget."));
                            cursor = end + 1;
                            break;
                        }
                        frame++;
                        try
                        {
                            if (item.Movement is { } movement)
                                session.StepFrame(delta, movement, item.Pause);
                            else
                                session.StepFrame(delta, item.Pause);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException &&
                            cursor == end && events[end].Kind == "fault" && difference == null)
                        {
                            var type = ex.GetType().FullName ?? ex.GetType().Name;
                            reproducedFault = events[end].Name == type;
                            if (!reproducedFault)
                                difference = new(frame, (ulong)steps + 1, "exception", new(events[end].Name), new(type));
                            evidence.Capture(scenario, session, "failure");
                            return;
                        }
                        break;
                    case "fault":
                        difference = new(frame, session.SimulationStep, "exception", new(item.Name), null);
                        break;
                    case "step":
                        difference = new(frame, item.Tick!.Value, "simulationTick", new(Number: item.Tick), null);
                        break;
                    case "input": session.InjectInput(item.Input!.Value); break;
                    case "movement": session.SetMovement(item.Movement!.Value); break;
                    case "clearMovement": session.ClearMovement(); break;
                    case "restart": session.Restart(); break;
                    case "clearInput": session.ClearInput(); break;
                    case "resize": session.ResizeWindow(item.Width!.Value, item.Height!.Value); break;
                    case "close": session.CloseWindow(); break;
                    case "external":
                        if (scenario.Apply == null)
                        {
                            limitation = $"No handler for {item.Name}.";
                            session.RecordIssue(new("external_unavailable", SimulationIssueSeverity.Error, limitation));
                            cursor = end + 1;
                        }
                        else
                            scenario.Apply(session.Game, item.Name!, item.Argument!);
                        break;
                    case "checkpoint":
                        evidence.Capture(scenario, session, item.Name!);
                        goto case "end";
                    case "end":
                        Compare(item, session.SimulationStep);
                        break;
                }
            }
        }
    }
}
