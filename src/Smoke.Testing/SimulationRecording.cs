using System.Buffers;
using System.Text.Json;

namespace Smoke.Testing;

public sealed class SimulationRecording<TGame> : IAsyncDisposable where TGame : Game
{
    private readonly ReplayScenario<TGame> _scenario;
    private readonly ReplayData _data;
    private readonly ReplayEvidence _evidence = new();
    private readonly ArrayBufferWriter<byte> _scratch = new();
    private readonly Utf8JsonWriter _writer;
    private int _remainingBytes;
    private bool _stopped;
    private bool _overflow;
    private bool _faulted;
    /// <summary>The seed and parameters this run was created from.</summary>
    public ReplaySetup Setup => _data.Setup;
    public GameTestSession<TGame> Session { get; }

    private SimulationRecording(GameTestSession<TGame> session, ReplayScenario<TGame> scenario, ReplaySetup setup,
        int maxEvents, int maxBytes)
    {
        Session = session;
        _scenario = scenario;
        var clock = session.Clock;
        _data = new(1, setup, clock.FixedStepSeconds, clock.MaxCatchUpSteps, clock.MaxFrameDeltaSeconds,
            maxEvents, maxBytes, false, []);
        _remainingBytes = maxBytes - JsonSerializer.SerializeToUtf8Bytes(_data, ReplayJson.Default.ReplayData).Length;
        if (_remainingBytes < 0)
            throw new ArgumentException("The replay header exceeds the byte budget.", nameof(maxBytes));
        _writer = new(_scratch);
        session.Capture = Add;
        session.AfterStep = tick => Add(new("step", Tick: tick));
    }

    public static async Task<SimulationRecording<TGame>> StartAsync(ReplayScenario<TGame> scenario,
        ReplaySetup setup, int maxEvents = 100_000, GameTestSessionOptions? options = null,
        int maxBytes = SimulationReplay.ByteLimit, CancellationToken cancellationToken = default)
    {
        if (maxEvents is < 1 or > SimulationReplay.EventLimit)
            throw new ArgumentOutOfRangeException(nameof(maxEvents));
        if (maxBytes is < 1 or > SimulationReplay.ByteLimit)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        setup = SimulationReplayRunner.Freeze(scenario, setup);
        options ??= new();
        if (options.GameOptions != null)
            throw new ArgumentException("Replay requires default headless game options.", nameof(options));
        var session = await GameTestSession<TGame>.CreateAsync(() => scenario.Create(setup),
            new GameTestSessionOptions
            {
                Scenario = setup.Scenario, Seed = setup.Seed, Parameters = setup.Parameters,
                FixedStepSeconds = options.FixedStepSeconds, MaxCatchUpSteps = options.MaxCatchUpSteps,
                MaxFrameDeltaSeconds = options.MaxFrameDeltaSeconds,
                MaxCommandHistoryEntries = options.MaxCommandHistoryEntries,
                RecordCommandHistory = options.RecordCommandHistory,
                EvidenceRunDirectory = options.EvidenceRunDirectory, OnEvidenceExportError = options.OnEvidenceExportError,
                DefaultCheckpoint = options.DefaultCheckpoint
            }, cancellationToken);
        try
        {
            return new(session, scenario, setup, maxEvents, maxBytes);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public void Apply(string command, string argument)
    {
        ObjectDisposedException.ThrowIf(_stopped, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(argument);
        var apply = _scenario.Apply ?? throw new InvalidOperationException("Missing external command handler.");
        Add(new("external", Name: command, Argument: argument));
        apply(Session.Game, command, argument);
    }

    private void Add(ReplayEvent item)
    {
        if (_overflow)
            return;
        if (_data.Events.Count < _data.MaxEvents)
        {
            item = item with { Sequence = _data.Events.Count + 1 };
            if (item.Kind is "step" or "checkpoint" or "end")
                item = item with { State = SimulationReplayRunner.Snapshot(_scenario, Session) };
            _scratch.ResetWrittenCount();
            _writer.Reset(_scratch);
            JsonSerializer.Serialize(_writer, item, ReplayJson.Default.ReplayEvent);
            _remainingBytes -= _scratch.WrittenCount + 1;
        }
        if (_data.Events.Count == _data.MaxEvents || _remainingBytes < 0)
        {
            _overflow = true;
            Session.AfterStep = null;
            Session.Capture = null;
            return;
        }
        _data.Events.Add(item);
        if (item.Kind == "fault")
        {
            _faulted = true;
            Session.Capture = null;
            Session.AfterStep = null;
            _evidence.Capture(_scenario, Session, "failure");
        }
        else if (item.Kind == "checkpoint")
            _evidence.Capture(_scenario, Session, item.Name!);
    }

    public SimulationReplay Finish()
    {
        ObjectDisposedException.ThrowIf(_stopped, this);
        if (!_faulted)
            Add(new("end"));
        _stopped = true;
        Session.AfterStep = null;
        Session.Capture = null;
        var data = _data with { Complete = !_overflow };
        SimulationReplay.Validate(data);
        return new(data);
    }

    public async Task<SimulationReplay> ExportAsync(string runDirectory, CancellationToken cancellationToken = default)
    {
        var replay = Finish();
        await _evidence.WriteAsync(runDirectory, replay, Session.BuildReport(_scenario.Scenario, "end"), null, cancellationToken);
        return replay;
    }

    public async Task<SimulationReplay> RunAndExportAsync(string runDirectory, Action<SimulationRecording<TGame>> run,
        CancellationToken cancellationToken = default)
    {
        await RunAsync(runDirectory, run);
        return await ExportAsync(runDirectory, cancellationToken);
    }

    /// <summary>Runs the script and writes the recording only when it fails.</summary>
    internal async Task RunAsync(string runDirectory, Action<SimulationRecording<TGame>> run)
    {
        try
        {
            run(this);
        }
        catch (Exception failure)
        {
            try
            {
                if (Session.FirstDivergence == null)
                    Session.RecordIssue(new("scenario_failure", SimulationIssueSeverity.Error, failure.Message));
                await ExportAsync(runDirectory, CancellationToken.None);
            }
            catch (Exception exportError)
            {
                failure.Data["ReplayExportError"] = exportError;
            }
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        _stopped = true;
        _writer.Dispose();
        return Session.DisposeAsync();
    }
}
