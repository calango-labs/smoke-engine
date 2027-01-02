using Smoke.Extensions;

namespace Smoke.Testing;

/// <summary>Direction in which a game-supplied progress metric must move to count as progress.</summary>
public enum SimulationProgressDirection
{
    /// <summary>Lower values represent progress (for example, distance to a target).</summary>
    Decreasing,

    /// <summary>Higher values represent progress (for example, completion fraction or score).</summary>
    Increasing
}

/// <summary>Distinguishes why a bounded <see cref="GameTestSession{TGame}.RunUntil"/> wait failed.</summary>
public enum SimulationWaitFailureKind
{
    /// <summary>The frame, simulation-step, or simulated-time budget expired before the condition was met.</summary>
    Timeout,

    /// <summary>The progress metric failed to improve by at least <see cref="SimulationProgressRule{TGame}.MinDelta"/> within the stall window.</summary>
    NoProgress,

    /// <summary>The progress selector produced a non-finite value (NaN or Infinity).</summary>
    InvalidProgress,

    /// <summary>No way to the destination of a <see cref="ScriptedPlayer{TGame}"/> exists.</summary>
    NoPath
}

/// <summary>
/// Game-supplied progress criterion for detecting stalled objectives during bounded simulation waits.
/// Keeps gameplay policy (distance, score, waypoint metric) in the caller while letting
/// <see cref="GameTestSession{TGame}"/> fail early with reproducible diagnostics.
/// </summary>
public sealed record SimulationProgressRule<TGame>(
    Func<TGame, double> Selector,
    SimulationProgressDirection Direction = SimulationProgressDirection.Decreasing,
    double MinDelta = 1e-3,
    int? MaxStallSteps = null,
    double? MaxStallSimulatedSeconds = null,
    int? MaxStallFrames = null,
    string? MetricName = null,
    string? EntityId = null)
    where TGame : Game
{
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Selector);
        if (!Enum.IsDefined(Direction))
            throw new ArgumentOutOfRangeException(nameof(Direction), Direction, "Unsupported progress direction.");
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(MinDelta, nameof(MinDelta));

        if (MaxStallSteps is { } steps)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(steps, nameof(MaxStallSteps));
        if (MaxStallSimulatedSeconds is { } seconds)
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(seconds, nameof(MaxStallSimulatedSeconds));
        if (MaxStallFrames is { } frames)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frames, nameof(MaxStallFrames));

        if (MaxStallSteps is null && MaxStallSimulatedSeconds is null && MaxStallFrames is null)
            throw new ArgumentException("At least one stall limit (MaxStallSteps, MaxStallSimulatedSeconds, or MaxStallFrames) must be specified.");
    }

    internal bool HasImproved(double bestValue, double currentValue) => Direction switch
    {
        SimulationProgressDirection.Decreasing => bestValue - currentValue >= MinDelta,
        SimulationProgressDirection.Increasing => currentValue - bestValue >= MinDelta,
        _ => false
    };

    internal bool IsStalled(int stalledFrames, int stalledSteps, double stalledSimulatedSeconds) =>
        (MaxStallSteps is { } stepLimit && stalledSteps >= stepLimit) ||
        (MaxStallSimulatedSeconds is { } timeLimit && stalledSimulatedSeconds >= timeLimit) ||
        (MaxStallFrames is { } frameLimit && stalledFrames >= frameLimit);

    internal string EffectiveMetricName => string.IsNullOrWhiteSpace(MetricName) ? "progress" : MetricName;
}
