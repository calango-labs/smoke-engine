using Smoke.Extensions;

namespace Smoke.Testing;

/// <summary>Configuration for a headless <see cref="GameTestSession{TGame}"/>.</summary>
public sealed class GameTestSessionOptions
{
    public const int DefaultMaxCommandHistoryEntries = 256;

    /// <summary>Real game options passed to <see cref="GameWindow"/> before <c>LoadAsync</c>.</summary>
    public GameOptions? GameOptions { get; set; }

    /// <summary>Optional fixed-step override for the host <see cref="Smoke.Core.SimulationClock"/>.</summary>
    public double? FixedStepSeconds { get; set; }

    /// <summary>Optional catch-up step limit override for the host <see cref="Smoke.Core.SimulationClock"/>.</summary>
    public int? MaxCatchUpSteps { get; set; }

    /// <summary>Optional per-frame delta clamp override for the host <see cref="Smoke.Core.SimulationClock"/>.</summary>
    public double? MaxFrameDeltaSeconds { get; set; }

    /// <summary>Enables bounded command history recording inside this test session only.</summary>
    public bool RecordCommandHistory { get; set; } = true;

    /// <summary>Maximum command entries retained in the session ring buffer when history is enabled.</summary>
    public int MaxCommandHistoryEntries { get; set; } = DefaultMaxCommandHistoryEntries;

    /// <summary>Optional scenario identifier used when automatically exporting load-failure evidence.</summary>
    public string? Scenario { get; set; }

    /// <summary>Optional default checkpoint identifier used when automatically exporting load-failure evidence.</summary>
    public string? DefaultCheckpoint { get; set; }

    /// <summary>
    /// Optional exclusive run directory for automatic <c>simulation.json</c> export on load failure.
    /// Any I/O error while saving evidence is reported through <see cref="OnEvidenceExportError"/> and never masks the original exception.
    /// </summary>
    public string? EvidenceRunDirectory { get; set; }

    /// <summary>Optional observer invoked if saving failure evidence fails.</summary>
    public Action<Exception>? OnEvidenceExportError { get; set; }

    /// <summary>Optional deterministic seed recorded in <c>simulation.json</c> for reproducible re-runs.</summary>
    public int? Seed { get; set; }

    /// <summary>Optional key/value scenario parameters recorded in <c>simulation.json</c> for reproducible re-runs.</summary>
    public IReadOnlyDictionary<string, string>? Parameters { get; set; }

    internal FrozenTestSessionOptions ValidateAndFreeze()
    {
        if (FixedStepSeconds is { } fixedStep)
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(fixedStep, nameof(FixedStepSeconds));
        if (MaxCatchUpSteps is { } maxCatchUp)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCatchUp, nameof(MaxCatchUpSteps));
        if (MaxFrameDeltaSeconds is { } maxFrameDelta)
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxFrameDelta, nameof(MaxFrameDeltaSeconds));
        ArgumentOutOfRangeException.ThrowIfNegative(MaxCommandHistoryEntries);

        if (Scenario is not null)
            SimulationArtifactPath.ValidateSegment(Scenario, nameof(Scenario));
        if (DefaultCheckpoint is not null)
            SimulationArtifactPath.ValidateSegment(DefaultCheckpoint, nameof(DefaultCheckpoint));

        Dictionary<string, string>? frozenParameters = null;
        if (Parameters is { Count: > 0 })
        {
            frozenParameters = new Dictionary<string, string>(Parameters.Count, StringComparer.Ordinal);
            foreach (var pair in Parameters)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(pair.Key, nameof(Parameters));
                frozenParameters[pair.Key] = pair.Value ?? string.Empty;
            }
        }

        return new FrozenTestSessionOptions(
            GameOptions,
            FixedStepSeconds,
            MaxCatchUpSteps,
            MaxFrameDeltaSeconds,
            RecordCommandHistory,
            MaxCommandHistoryEntries,
            Scenario,
            DefaultCheckpoint,
            EvidenceRunDirectory,
            OnEvidenceExportError,
            Seed,
            frozenParameters);
    }
}

internal readonly record struct FrozenTestSessionOptions(
    GameOptions? GameOptions,
    double? FixedStepSeconds,
    int? MaxCatchUpSteps,
    double? MaxFrameDeltaSeconds,
    bool RecordCommandHistory,
    int MaxCommandHistoryEntries,
    string? Scenario,
    string? DefaultCheckpoint,
    string? EvidenceRunDirectory,
    Action<Exception>? OnEvidenceExportError,
    int? Seed,
    IReadOnlyDictionary<string, string>? Parameters);
