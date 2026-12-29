using Smoke.Core;
using Smoke.Extensions;
using Smoke.Platform;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Testing;

public sealed record ReplaySetup(string Scenario, int Seed, IReadOnlyDictionary<string, string> Parameters,
    string? ContentVersion = null, string? InitialState = null, string? UncontrolledDependency = null);

public sealed record ReplayValue(string? Exact = null, double? Number = null, double Tolerance = 0);

public sealed record ReplayScenario<TGame>(
    string Scenario,
    Func<ReplaySetup, TGame> Create,
    Func<GameTestSession<TGame>, IReadOnlyDictionary<string, ReplayValue>> Observe,
    string? ContentVersion = null,
    Action<TGame, string, string>? Apply = null,
    Func<GameTestSession<TGame>, string, byte[]>? Inspect = null,
    Func<GameTestSession<TGame>, string, byte[]>? CapturePng = null) where TGame : Game;

public sealed record ReplayDifference(ulong Frame, ulong Step, string Field, ReplayValue? Expected, ReplayValue? Observed);

internal sealed record ReplayEvent(string Kind, double? Delta = null, Vector3? Movement = null,
    bool Pause = false, InputEvent? Input = null, int? Width = null, int? Height = null,
    string? Name = null, string? Argument = null, ulong? Tick = null,
    Dictionary<string, ReplayValue>? State = null, int Sequence = 0);

internal sealed record ReplayData(int Version, ReplaySetup Setup, double FixedStepSeconds, int MaxCatchUpSteps,
    double MaxFrameDeltaSeconds, int MaxEvents, int MaxBytes, bool Complete, List<ReplayEvent> Events);

[JsonSourceGenerationOptions(IncludeFields = true, IgnoreReadOnlyProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(ReplayData))]
[JsonSerializable(typeof(ReplayEvent))]
[JsonSerializable(typeof(ReplayDifference))]
internal partial class ReplayJson : JsonSerializerContext;

public sealed class SimulationReplay
{
    internal const int EventLimit = 1_000_000;
    public const int ByteLimit = 64 * 1024 * 1024;
    internal ReplayData Data { get; }
    internal SimulationReplay(ReplayData data) => Data = data;
    public ReplaySetup Setup => Data.Setup;
    public bool Complete => Data.Complete;
    public int EventCount => Data.Events.Count;

    public static async Task<SimulationReplay> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        ReplayEvidence.CheckPath(path);
        await using var stream = File.OpenRead(path);
        if (stream.Length > ByteLimit)
            throw new InvalidDataException("Replay exceeds 64 MiB.");
        var data = await JsonSerializer.DeserializeAsync(stream, ReplayJson.Default.ReplayData, cancellationToken)
            ?? throw new InvalidDataException("Empty replay.");
        Validate(data);
        var parameters = new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(data.Setup.Parameters, StringComparer.Ordinal));
        return new(data with { Setup = data.Setup with { Parameters = parameters } });
    }

    internal static void Validate(ReplayData data)
    {
        if (data.Version != 1)
            throw new InvalidDataException("Unsupported replay version.");
        SimulationArtifactPath.ValidateSegment(data.Setup.Scenario, "Scenario");
        if (data.MaxEvents is < 1 or > EventLimit || data.Events.Count > data.MaxEvents ||
            data.MaxBytes is < 1 or > ByteLimit ||
            !(data.FixedStepSeconds > 0) || !(data.MaxFrameDeltaSeconds > 0) || data.MaxCatchUpSteps < 1 ||
            data.Setup.Parameters.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Value is null))
            throw new InvalidDataException("Invalid replay configuration.");

        var clock = new SimulationClock(data.FixedStepSeconds, data.MaxCatchUpSteps, data.MaxFrameDeltaSeconds);
        int pending = 0;
        for (int i = 0; i < data.Events.Count; i++)
        {
            var e = data.Events[i] ?? throw new InvalidDataException("Null event.");
            if (e.Sequence != i + 1 || (pending > 0 && e.Kind is not ("step" or "fault")))
                throw new InvalidDataException($"Missing replay event at {i}.");
            if (e.Movement is { } v && !v.IsAllFinite)
                throw new InvalidDataException("Invalid movement.");
            switch (e.Kind)
            {
                case "step" when pending > 0 && e.Tick == clock.SimulationTick - (ulong)pending + 1:
                    pending--;
                    ValidateState(e.State);
                    continue;
                case "frame" when e.Delta is >= 0:
                    pending = clock.Advance(e.Delta.Value, e.Pause).FixedStepCount;
                    continue;
                case "fault" when i == data.Events.Count - 1 && i > 0 &&
                    data.Events[i - 1].Kind is "frame" or "step" && !string.IsNullOrWhiteSpace(e.Name):
                    break;
                case "input" when e.Input is { } input && Enum.IsDefined(input.Kind):
                case "movement" when e.Movement.HasValue:
                case "clearMovement" or "clearInput" or "close" or "restart":
                case "resize" when e.Width.HasValue && e.Height.HasValue:
                case "external" when !string.IsNullOrWhiteSpace(e.Name) && e.Argument != null:
                    break;
                case "checkpoint" when !string.IsNullOrWhiteSpace(e.Name):
                case "end" when i == data.Events.Count - 1:
                    ValidateState(e.State);
                    break;
                default:
                    throw new InvalidDataException($"Invalid replay event {i}.");
            }
        }
        if (data.Complete && data.Events.LastOrDefault()?.Kind is not ("end" or "fault"))
            throw new InvalidDataException("Missing replay end.");
    }

    internal static void ValidateState(Dictionary<string, ReplayValue>? state)
    {
        if (state is not { Count: > 0 } || state.Any(p => string.IsNullOrWhiteSpace(p.Key) ||
            p.Value is not { } v || (v.Exact == null) == (v.Number == null) ||
            !double.IsFinite(v.Tolerance) || v.Tolerance < 0 ||
            (v.Number is double n ? !double.IsFinite(n) : v.Tolerance != 0)))
            throw new InvalidDataException("Expected named, finite replay fields.");
    }
}
