using System.Globalization;
using System.Text;

namespace Smoke.Testing;

/// <summary>A run that failed with one seed.</summary>
/// <param name="Seed">The seed given to the game.</param>
/// <param name="Error">What the script threw.</param>
/// <param name="ReplayPath">The recording, or null when it could not be saved. The reason is then in <c>Error.Data["ReplayExportError"]</c>.</param>
public sealed record SeedFailure(int Seed, Exception Error, string? ReplayPath);

/// <summary>One or more seeds failed. The message names each recording.</summary>
public sealed class SimulationSeedsException : Exception
{
    internal SimulationSeedsException(string scenario, int count, IReadOnlyList<SeedFailure> failures)
        : base(Describe(scenario, count, failures), failures[0].Error) => Failures = failures;

    /// <summary>The failures in the order of the seeds.</summary>
    public IReadOnlyList<SeedFailure> Failures { get; }

    private static string Describe(string scenario, int count, IReadOnlyList<SeedFailure> failures)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{failures.Count} of {count} seeds failed in '{scenario}'.");
        foreach (var failure in failures)
        {
            text.AppendLine();
            text.Append(CultureInfo.InvariantCulture, $"Seed {failure.Seed}: {failure.Error.Message}");
            text.AppendLine();
            text.Append(failure.ReplayPath is { } path ? $"  Recording: {path}" : $"  The recording was not saved: {(failure.Error.Data["ReplayExportError"] as Exception)?.Message}");
        }
        text.AppendLine();
        text.Append("To repeat one, load it with SimulationReplay.LoadAsync and pass it with the same scenario to SimulationReplayRunner.RunAsync.");
        return text.ToString();
    }
}

/// <summary>Runs one script with several seeds and keeps the recording of the runs that fail.</summary>
public static class SimulationSeeds
{
    /// <summary>Runs <paramref name="script"/> once per seed, each in a new game, and throws after the last one when any failed.</summary>
    /// <param name="scenario">Creates the game from <see cref="ReplaySetup.Seed"/> and names the state that a replay compares.</param>
    /// <param name="seeds">The seeds to try, without repetition.</param>
    /// <param name="script">Plays and asserts. It may act only through the recording and its session, so that a replay can repeat it.</param>
    /// <param name="runDirectory">Receives one folder per failed seed. Nothing is written for the others.</param>
    /// <param name="parameters">Parameters given to every run.</param>
    /// <param name="options">Options of every session.</param>
    /// <param name="maxParallelism">Sessions that run at once. Raise it only when the game and the script share no mutable state,
    /// such as static fields or files. Sessions share only identifier counters of the engine.</param>
    /// <param name="cancellationToken">Stops the remaining runs.</param>
    /// <exception cref="SimulationSeedsException">At least one seed failed.</exception>
    public static async Task RunAsync<TGame>(ReplayScenario<TGame> scenario, IEnumerable<int> seeds, Action<SimulationRecording<TGame>> script,
        string runDirectory, IReadOnlyDictionary<string, string>? parameters = null, GameTestSessionOptions? options = null,
        int maxParallelism = 1, CancellationToken cancellationToken = default) where TGame : Game
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(script);
        ArgumentException.ThrowIfNullOrWhiteSpace(runDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxParallelism);
        int[] all = [.. seeds];
        if (all.Length == 0 || all.Distinct().Count() != all.Length)
            throw new ArgumentException("Give at least one seed and no seed twice.", nameof(seeds));

        var failures = new SeedFailure?[all.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, all.Length),
            new ParallelOptions { MaxDegreeOfParallelism = maxParallelism, CancellationToken = cancellationToken },
            async (index, cancellation) => failures[index] = await RunOneAsync(all[index], cancellation));

        SeedFailure[] failed = [.. failures.OfType<SeedFailure>()];
        if (failed.Length > 0)
            throw new SimulationSeedsException(scenario.Scenario, all.Length, failed);

        async Task<SeedFailure?> RunOneAsync(int seed, CancellationToken cancellation)
        {
            var setup = new ReplaySetup(scenario.Scenario, seed, parameters ?? new Dictionary<string, string>(), scenario.ContentVersion);
            var folder = Path.Combine(runDirectory, string.Create(CultureInfo.InvariantCulture, $"seed-{seed}"));
            await using var recording = await SimulationRecording<TGame>.StartAsync(scenario, setup, options: options, cancellationToken: cancellation);
            try
            {
                await recording.RunAsync(folder, script);
                return null;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                var path = SimulationArtifactPath.Resolve(folder, scenario.Scenario, "end", fileName: "replay.json");
                return new(seed, error, error.Data["ReplayExportError"] is null ? path : null);
            }
        }
    }
}
