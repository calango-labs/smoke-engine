using Smoke.Navigation;
using Smoke.World;
using System.Numerics;
using System.Text;

namespace Smoke.Platform.Tests.IntegratedWorld;

internal enum RegionLoadBehaviorKind
{
    Immediate,
    DelaySteps,
    FailThenSucceed,
    AlwaysFail,
    HoldIndefinitely
}

internal readonly record struct RegionLoadDirective(
    RegionLoadBehaviorKind Kind,
    int DelaySteps = 0,
    int FailAttempts = 0);

/// <summary>
/// Deterministic, step-driven load gate that controls when async region loads complete, fail, or remain pending
/// without any wall-clock timers or thread sleeps.
/// </summary>
internal sealed class DeterministicRegionLoadController
{
    private sealed class PendingGate
    {
        public required string RegionId { get; init; }
        public required ulong Generation { get; init; }
        public required int ReadyAtStep { get; init; }
        public required bool HoldIndefinitely { get; init; }
        public required Func<CancellationToken, Task<object>> Materialize { get; init; }
        public required CancellationToken CancellationToken { get; init; }
        public required TaskCompletionSource<object> Completion { get; init; }
        public CancellationTokenRegistration Registration { get; set; }
    }

    private readonly Dictionary<string, RegionLoadDirective> _directives;
    private readonly Dictionary<string, int> _attemptCountByRegion = new(StringComparer.Ordinal);
    private readonly List<PendingGate> _pending = [];

    public DeterministicRegionLoadController(IReadOnlyDictionary<string, RegionLoadDirective>? directives = null)
    {
        _directives = directives is not null
            ? new Dictionary<string, RegionLoadDirective>(directives, StringComparer.Ordinal)
            : new Dictionary<string, RegionLoadDirective>(StringComparer.Ordinal);
    }

    public int PendingLoadCount => _pending.Count;

    public int GetAttemptCount(string regionId) =>
        _attemptCountByRegion.TryGetValue(regionId, out var count) ? count : 0;

    public async Task<T> GateLoadAsync<T>(
        string regionId,
        ulong generation,
        int currentStep,
        Func<CancellationToken, Task<T>> loadCore,
        CancellationToken cancellationToken)
        where T : class
    {
        var attempt = _attemptCountByRegion.TryGetValue(regionId, out var prev) ? prev + 1 : 1;
        _attemptCountByRegion[regionId] = attempt;

        var directive = _directives.TryGetValue(regionId, out var d)
            ? d
            : new RegionLoadDirective(RegionLoadBehaviorKind.Immediate);

        if (directive.Kind == RegionLoadBehaviorKind.AlwaysFail ||
            (directive.Kind == RegionLoadBehaviorKind.FailThenSucceed && attempt <= directive.FailAttempts))
        {
            throw new IOException($"Simulated deterministic load failure for region '{regionId}' (attempt {attempt}).");
        }

        if (directive.Kind == RegionLoadBehaviorKind.Immediate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await loadCore(cancellationToken).ConfigureAwait(false);
        }

        // Synchronous continuations ensure deterministic completion on the owner thread when Pump(step) runs.
        var tcs = new TaskCompletionSource<object>();
        var gate = new PendingGate
        {
            RegionId = regionId,
            Generation = generation,
            ReadyAtStep = currentStep + Math.Max(1, directive.DelaySteps),
            HoldIndefinitely = directive.Kind == RegionLoadBehaviorKind.HoldIndefinitely,
            Materialize = async ct => (object)await loadCore(ct).ConfigureAwait(false),
            CancellationToken = cancellationToken,
            Completion = tcs
        };

        gate.Registration = cancellationToken.Register(() =>
        {
            tcs.TrySetCanceled(cancellationToken);
        });

        _pending.Add(gate);

        var result = await tcs.Task.ConfigureAwait(false);
        return (T)result;
    }

    /// <summary>Completes any delayed loads whose scheduled step has been reached.</summary>
    public void Pump(int currentStep)
    {
        for (var i = _pending.Count - 1; i >= 0; i--)
        {
            var gate = _pending[i];
            if (gate.Completion.Task.IsCompleted)
            {
                gate.Registration.Dispose();
                _pending.RemoveAt(i);
                continue;
            }

            if (gate.HoldIndefinitely || currentStep < gate.ReadyAtStep)
                continue;

            gate.Registration.Dispose();
            _pending.RemoveAt(i);

            if (gate.CancellationToken.IsCancellationRequested)
            {
                gate.Completion.TrySetCanceled(gate.CancellationToken);
                continue;
            }

            try
            {
                var payloadTask = gate.Materialize(gate.CancellationToken);
                var payload = payloadTask.GetAwaiter().GetResult();
                gate.Completion.TrySetResult(payload);
            }
            catch (OperationCanceledException oce)
            {
                gate.Completion.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                gate.Completion.TrySetException(ex);
            }
        }
    }

    /// <summary>Cancels all held/pending gates (e.g. if a test wants to verify teardown with in-flight loads).</summary>
    public void ReleaseAllPendingAsCanceled()
    {
        for (var i = _pending.Count - 1; i >= 0; i--)
        {
            var gate = _pending[i];
            gate.Registration.Dispose();
            gate.Completion.TrySetCanceled();
            _pending.RemoveAt(i);
        }
    }
}

internal readonly record struct StepDiagnosticRecord(
    int Step,
    Vector3 Position,
    float YawRadians,
    bool IsGrounded,
    string CurrentRegion,
    string RequestedRegions,
    string ResidentRegions,
    Vector3 RequestedMotion,
    Vector3 AcceptedMotion,
    NavMeshPathStatus PlanStatus,
    NavMeshPathFlags PlanFlags,
    int WaypointIndex,
    int WaypointCount,
    string? InvalidationReason,
    string? ObstacleEvent,
    string? StreamingEvent,
    string? AnimationEvents);

internal readonly record struct StreamingLifecycleRecord(
    int Step,
    string RegionId,
    string EventKind,
    WorldRegionState StateAfter,
    int ResidentCount,
    int ActiveSharedAssets);

internal readonly record struct ObstacleLifecycleRecord(
    int Step,
    string ObstacleId,
    string EventKind,
    Vector3 Center,
    Vector3 Size);

internal readonly record struct PlanLifecycleRecord(
    int Step,
    int Sequence,
    string Reason,
    Vector3 Start,
    Vector3 Goal,
    NavMeshPathStatus Status,
    NavMeshPathFlags Flags,
    int WaypointCount,
    int VisitedNodes,
    int BufferCapacity,
    int MaxSearchNodes);

internal readonly record struct AnimationEventOccurrence(
    int Step,
    float ClipTimeBefore,
    float ClipTimeAfter,
    string EventName,
    float EventTimeSeconds);

internal sealed class IntegratedDiagnosticsLog
{
    private const int MaxStepRecords = 2400;

    public List<StepDiagnosticRecord> Steps { get; } = new(256);
    public List<StreamingLifecycleRecord> StreamingEvents { get; } = new(32);
    public List<ObstacleLifecycleRecord> ObstacleEvents { get; } = new(16);
    public List<PlanLifecycleRecord> PlanEvents { get; } = new(32);
    public List<AnimationEventOccurrence> AnimationEvents { get; } = new(128);

    public void RecordStep(in StepDiagnosticRecord record)
    {
        if (Steps.Count < MaxStepRecords)
            Steps.Add(record);
    }

    public string FormatKeyTimeline()
    {
        var sb = new StringBuilder();
        foreach (var e in StreamingEvents)
            sb.AppendLine($"[step {e.Step,4}] STREAM  {e.EventKind,-12} region={e.RegionId} state={e.StateAfter} resident={e.ResidentCount} shared={e.ActiveSharedAssets}");
        foreach (var e in ObstacleEvents)
            sb.AppendLine($"[step {e.Step,4}] OBST    {e.EventKind,-24} id={e.ObstacleId} center=({e.Center.X:F1},{e.Center.Y:F1},{e.Center.Z:F1})");
        foreach (var e in PlanEvents)
            sb.AppendLine($"[step {e.Step,4}] PLAN#{e.Sequence,-2} {e.Reason,-26} status={e.Status} flags={e.Flags} pts={e.WaypointCount} visited={e.VisitedNodes} buf={e.BufferCapacity}");
        return sb.ToString();
    }
}
