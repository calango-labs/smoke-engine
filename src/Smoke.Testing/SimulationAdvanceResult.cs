using Smoke.Core;
using System.Numerics;

namespace Smoke.Testing;

/// <summary>Summary of time, logical frames, and fixed simulation steps processed by an advance call.</summary>
public readonly record struct SimulationAdvanceResult(
    int FramesExecuted,
    int FixedStepsExecuted,
    ulong FrameIndex,
    ulong SimulationStep,
    double RequestedSeconds,
    double SimulatedSeconds,
    double DiscardedSeconds,
    double AccumulatedSeconds,
    bool IsSimulationPaused)
{
    public bool WasSaturated => DiscardedSeconds > 0.0 && !IsSimulationPaused;
}

/// <summary>Per-advance observation passed to a one-shot callback without registering permanent host hooks.</summary>
public readonly record struct GameTestObservation<TGame>(
    TGame Game,
    ApplicationWindow Window,
    SimulationClock Clock,
    ulong FrameIndex,
    ulong SimulationStep,
    SimulationAdvanceResult Advance)
    where TGame : Game;

/// <summary>Thrown when a bounded wait condition expires before becoming satisfied.</summary>
public sealed class SimulationExpectationException : Exception
{
    public SimulationExpectationException(
        string condition,
        string? lastObservedValue,
        double frameDeltaSeconds,
        ulong frameIndex,
        ulong simulationStep,
        int maxFrames,
        double? maxSimulatedSeconds,
        SimulationIssue issue,
        string message)
        : base(message)
    {
        Condition = condition;
        LastObservedValue = lastObservedValue;
        FrameDeltaSeconds = frameDeltaSeconds;
        FrameIndex = frameIndex;
        SimulationStep = simulationStep;
        MaxFrames = maxFrames;
        MaxSimulatedSeconds = maxSimulatedSeconds;
        Issue = issue;
    }

    public string Condition { get; }
    public string? LastObservedValue { get; }
    public double FrameDeltaSeconds { get; }
    public ulong FrameIndex { get; }
    public ulong SimulationStep { get; }
    public int MaxFrames { get; }
    public double? MaxSimulatedSeconds { get; }
    public SimulationIssue Issue { get; }
}
