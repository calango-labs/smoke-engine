using Smoke.Core;
using Smoke.Extensions;
using Smoke.Hosting;
using Smoke.Platform;
using System.Globalization;
using System.Numerics;

namespace Smoke.Testing;

/// <summary>
/// Headless simulation session for driving a real <see cref="Smoke.Game"/> without a native window,
/// GPU, physical audio output, or wall-clock waiting.
/// </summary>
public sealed class GameTestSession<TGame> : IAsyncDisposable
    where TGame : Game
{
    private const double FloatingPointRemainderTolerance = 1e-12;

    private readonly GameWindow _window;
    private readonly TGame _game;
    private readonly KeyboardState _keyboard;
    private readonly GamepadState _gamepad;
    private readonly bool _recordCommandHistory;
    private readonly int _maxCommandHistoryEntries;
    private readonly int? _seed;
    private readonly IReadOnlyDictionary<string, string>? _parameters;
    private readonly Queue<SimulationCommandRecord>? _commandHistory;
    private readonly List<SimulationIssue> _issues = [];

    internal Action<ReplayEvent>? Capture { get; set; }
    internal Action<ulong>? AfterStep
    {
        set => _edgeConsumer.AfterStep = value;
    }

    private readonly FixedStepInputEdgeConsumer _edgeConsumer;

    private readonly List<KeyCode> _heldKeys = [];
    private Vector2 _pointer;
    private Vector3? _movementOverride;
    private long _commandSequence;
    private int _droppedCommands;
    private bool _disposed;

    private GameTestSession(
        GameWindow window,
        TGame game,
        KeyboardState keyboard,
        GamepadState gamepad,
        FixedStepInputEdgeConsumer edgeConsumer,
        bool recordCommandHistory,
        int maxCommandHistoryEntries,
        int? seed,
        IReadOnlyDictionary<string, string>? parameters)
    {
        _window = window;
        _game = game;
        _keyboard = keyboard;
        _gamepad = gamepad;
        _edgeConsumer = edgeConsumer;
        _recordCommandHistory = recordCommandHistory;
        _maxCommandHistoryEntries = maxCommandHistoryEntries;
        _seed = seed;
        _parameters = parameters;
        if (recordCommandHistory && maxCommandHistoryEntries > 0)
            _commandHistory = new Queue<SimulationCommandRecord>(Math.Min(maxCommandHistoryEntries, 64));
    }

    public TGame Game
    {
        get
        {
            ThrowIfDisposed();
            return _game;
        }
    }

    public ApplicationWindow Window
    {
        get
        {
            ThrowIfDisposed();
            return _window.Window;
        }
    }

    public SimulationClock Clock
    {
        get
        {
            ThrowIfDisposed();
            return _window.Host.Clock;
        }
    }

    public KeyboardState Keyboard
    {
        get
        {
            ThrowIfDisposed();
            return _keyboard;
        }
    }

    public GamepadState Gamepad
    {
        get
        {
            ThrowIfDisposed();
            return _gamepad;
        }
    }

    public ulong FrameIndex => _disposed ? _lastFrameIndex : _window.Host.FrameIndex;
    public ulong SimulationStep => _disposed ? _lastSimulationStep : _window.Host.Clock.SimulationTick;
    public bool IsSceneSealed => _game.IsSceneSealed;
    public bool IsCloseRequested => _window.Window.IsCloseRequested;
    public bool IsDisposed => _disposed;
    public double TotalRequestedSeconds { get; private set; }
    public double TotalSimulatedSeconds { get; private set; }
    public double TotalDiscardedSeconds { get; private set; }
    public SimulationReportStatus Status { get; private set; } = SimulationReportStatus.Passed;
    public SimulationIssue? FirstDivergence { get; private set; }
    public IReadOnlyList<SimulationIssue> Issues => _issues;
    public Exception? LastEvidenceExportError { get; private set; }

    private ulong _lastFrameIndex;
    private ulong _lastSimulationStep;
    private SimulationTimingSummary? _lastTiming;

    public IReadOnlyList<SimulationCommandRecord> CommandHistory =>
        _commandHistory is { Count: > 0 } ? [.. _commandHistory] : [];

    public static ValueTask<GameTestSession<TGame>> CreateAsync(
        Func<TGame> gameFactory,
        GameTestSessionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gameFactory);
        return CreateAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(gameFactory());
        }, options, cancellationToken);
    }

    public static ValueTask<GameTestSession<TGame>> CreateAsync(
        Func<TGame> gameFactory,
        Action<GameOptions> configureGame,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configureGame);
        var gameOptions = new GameOptions();
        configureGame(gameOptions);
        return CreateAsync(gameFactory, new GameTestSessionOptions { GameOptions = gameOptions }, cancellationToken);
    }

    public static ValueTask<GameTestSession<TGame>> CreateAsync(
        Func<CancellationToken, ValueTask<TGame>> gameFactory,
        Action<GameOptions> configureGame,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configureGame);
        var gameOptions = new GameOptions();
        configureGame(gameOptions);
        return CreateAsync(gameFactory, new GameTestSessionOptions { GameOptions = gameOptions }, cancellationToken);
    }

    public static async ValueTask<GameTestSession<TGame>> CreateAsync(
        Func<CancellationToken, ValueTask<TGame>> gameFactory,
        GameTestSessionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gameFactory);
        var frozen = (options ?? new GameTestSessionOptions()).ValidateAndFreeze();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var game = await gameFactory(cancellationToken).ConfigureAwait(false);
            ArgumentNullException.ThrowIfNull(game, nameof(gameFactory));

            var keyboard = new KeyboardState();
            var gamepad = new GamepadState();
            var edgeConsumer = new FixedStepInputEdgeConsumer(keyboard, gamepad);

            var window = await GameWindow.CreateAsync(
                game,
                frozen.GameOptions,
                builder =>
                {
                    if (frozen.FixedStepSeconds is not null || frozen.MaxCatchUpSteps is not null || frozen.MaxFrameDeltaSeconds is not null)
                    {
                        builder.UseFixedStep(
                            frozen.FixedStepSeconds ?? 1.0 / 60.0,
                            frozen.MaxCatchUpSteps ?? 5,
                            frozen.MaxFrameDeltaSeconds ?? 0.25);
                    }
                    builder.AddSubsystem(edgeConsumer);
                },
                cancellationToken).ConfigureAwait(false);

            if (!game.IsSceneSealed)
            {
                await window.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"Game '{typeof(TGame).Name}' completed initialization without sealing its scene.");
            }

            return new GameTestSession<TGame>(
                window,
                game,
                keyboard,
                gamepad,
                edgeConsumer,
                frozen.RecordCommandHistory,
                frozen.MaxCommandHistoryEntries,
                frozen.Seed,
                frozen.Parameters);
        }
        catch (Exception ex)
        {
            await TryWriteLoadFailureEvidenceAsync(frozen, ex).ConfigureAwait(false);
            throw;
        }
    }

    public TValue Read<TValue>(Func<TGame, TValue> selector)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(selector);
        return selector(_game);
    }

    public void SetMovement(Vector3 movement)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNotFinite(movement);
        _movementOverride = movement;
        Capture?.Invoke(new("movement", Movement: movement));
        RecordCommand(SimulationCommandCategory.Simulation, "set_movement", vector: movement);
    }

    public void ClearMovement()
    {
        ThrowIfDisposed();
        _movementOverride = null;
        Capture?.Invoke(new("clearMovement"));
        RecordCommand(SimulationCommandCategory.Simulation, "clear_movement");
    }

    public void Restart()
    {
        ThrowIfDisposed();
        _movementOverride = null;
        _window.Restart();
        Capture?.Invoke(new("restart"));
        RecordCommand(SimulationCommandCategory.Simulation, "restart");
    }

    public bool KeyDown(KeyCode key, ModifierKeys modifiers = ModifierKeys.None, bool isRepeat = false) =>
        InjectInput(new InputEvent(InputEventKind.Key, (int)key, IsDown: true, Modifiers: modifiers, IsRepeat: isRepeat));

    public bool KeyUp(KeyCode key, ModifierKeys modifiers = ModifierKeys.None) =>
        InjectInput(new InputEvent(InputEventKind.Key, (int)key, IsDown: false, Modifiers: modifiers));

    public bool PressKey(KeyCode key, ModifierKeys modifiers = ModifierKeys.None)
    {
        var keepOpen = KeyDown(key, modifiers);
        KeyUp(key, modifiers);
        return keepOpen;
    }

    /// <summary>Holds exactly these keys. Presses the ones that are up and releases those that the call before it held and are not listed.</summary>
    public void HoldKeys(params ReadOnlySpan<KeyCode> keys)
    {
        ThrowIfDisposed();
        for (var i = _heldKeys.Count - 1; i >= 0; i--)
        {
            var key = _heldKeys[i];
            if (keys.Contains(key))
                continue;
            _heldKeys.RemoveAt(i);
            if (_keyboard.IsDown(key))
                KeyUp(key);
        }
        foreach (var key in keys)
        {
            if (!_heldKeys.Contains(key))
                _heldKeys.Add(key);
            if (!_keyboard.IsDown(key))
                KeyDown(key);
        }
    }

    /// <summary>Moves the pointer to a position in window pixels. Buttons and the wheel act there.</summary>
    public void MoveMouse(float x, float y)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(x);
        ArgumentOutOfRangeException.ThrowIfNotFinite(y);
        InjectInput(new InputEvent(InputEventKind.MousePosition, X: x, Y: y));
    }

    /// <summary>Turns the view in a game that locks the pointer. Positive is right and down, in pixels.</summary>
    public void MoveMouseBy(float deltaX, float deltaY)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(deltaX);
        ArgumentOutOfRangeException.ThrowIfNotFinite(deltaY);
        InjectInput(new InputEvent(InputEventKind.MouseDelta, X: deltaX, Y: deltaY));
    }

    public void MouseButtonDown(MouseButton button = MouseButton.Left) => SendMouseButton(button, true);

    public void MouseButtonUp(MouseButton button = MouseButton.Left) => SendMouseButton(button, false);

    /// <summary>Presses and releases a button at the pointer. A game that reads the button once per step needs a step in between.</summary>
    public void ClickMouse(MouseButton button = MouseButton.Left)
    {
        MouseButtonDown(button);
        MouseButtonUp(button);
    }

    /// <summary>Turns the wheel. Positive is away from the player.</summary>
    public void ScrollMouse(float notches)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(notches);
        InjectInput(new InputEvent(InputEventKind.MouseWheel, X: 0f, Y: notches));
    }

    private void SendMouseButton(MouseButton button, bool isDown) =>
        InjectInput(new InputEvent(InputEventKind.MouseButton, (int)button, _pointer.X, _pointer.Y, isDown));

    public void GamepadConnect(int controllerIndex = 0) =>
        InjectInput(InputEvent.FromGamepadConnected(true, controllerIndex));

    public void GamepadDisconnect(int controllerIndex = 0) =>
        InjectInput(InputEvent.FromGamepadConnected(false, controllerIndex));

    public void GamepadButtonDown(GamepadButton button, bool isRepeat = false) =>
        InjectInput(new InputEvent(InputEventKind.GamepadButton, (int)button, IsDown: true, IsRepeat: isRepeat));

    public void GamepadButtonUp(GamepadButton button) =>
        InjectInput(InputEvent.FromGamepadButton(button, false));

    public void PressGamepadButton(GamepadButton button)
    {
        GamepadButtonDown(button);
        GamepadButtonUp(button);
    }

    public void SetGamepadAxis(GamepadAxis axis, float value)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(value);
        InjectInput(InputEvent.FromGamepadAxis(axis, value));
    }

    public void ClearInput()
    {
        ThrowIfDisposed();
        _keyboard.Clear();
        _gamepad.Clear();
        _movementOverride = null;
        Capture?.Invoke(new("clearInput"));
        RecordCommand(SimulationCommandCategory.Simulation, "clear_input");
    }

    public void ResizeWindow(int width, int height)
    {
        ThrowIfDisposed();
        _window.Window.Resize(width, height);
        Capture?.Invoke(new("resize", Width: width, Height: height));
        RecordCommand(SimulationCommandCategory.Window, "resize_window", argument: $"{width}x{height}");
    }

    public void CloseWindow()
    {
        ThrowIfDisposed();
        _window.Window.Close();
        Capture?.Invoke(new("close"));
        RecordCommand(SimulationCommandCategory.Window, "close_window");
    }

    public void SetWindowFocus(bool focused)
    {
        ThrowIfDisposed();
        if (!focused)
            _movementOverride = null;
        InjectInput(new InputEvent(InputEventKind.Focus, IsDown: focused));
    }

    /// <summary>
    /// Dispatches a portable <see cref="InputEvent"/> through the real <see cref="KeyboardState"/>,
    /// <see cref="GamepadState"/>, and <see cref="GameWindow.ProcessInput"/> path.
    /// </summary>
    public bool InjectInput(in InputEvent input)
    {
        ThrowIfDisposed();
        Capture?.Invoke(new("input", Input: input));
        _keyboard.Process(in input);
        _gamepad.Process(in input);

        if (input.Kind == InputEventKind.MousePosition)
            _pointer = new(input.X, input.Y);
        if (input.Kind == InputEventKind.Focus && !input.IsDown)
            _movementOverride = null;
        else if (input.Kind == InputEventKind.Key && input.IsDown && !input.IsRepeat && input.Key == KeyCode.R)
            _movementOverride = null;

        var keepRunning = _window.ProcessInput(in input);
        RecordInputCommand(in input);
        return keepRunning;
    }

    public SimulationAdvanceResult StepFrame(
        double deltaSeconds,
        bool pauseSimulation = false,
        Action<GameTestObservation<TGame>>? onCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        cancellationToken.ThrowIfCancellationRequested();

        var result = ExecuteSingleFrame(deltaSeconds, explicitMovement: null, pauseSimulation);
        onCompleted?.Invoke(CreateObservation(result));
        return result;
    }

    public SimulationAdvanceResult StepFrame(
        double deltaSeconds,
        Vector3 movement,
        bool pauseSimulation = false,
        Action<GameTestObservation<TGame>>? onCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinite(movement);
        cancellationToken.ThrowIfCancellationRequested();

        RecordCommand(SimulationCommandCategory.Simulation, "step_frame_movement", vector: movement);
        var result = ExecuteSingleFrame(deltaSeconds, explicitMovement: movement, pauseSimulation);
        onCompleted?.Invoke(CreateObservation(result));
        return result;
    }

    public SimulationAdvanceResult StepFrames(
        int frameCount,
        double frameDeltaSeconds,
        bool pauseSimulation = false,
        Action<GameTestObservation<TGame>>? onCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegative(frameCount);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(frameDeltaSeconds);
        cancellationToken.ThrowIfCancellationRequested();

        var totalFixedSteps = 0;
        var totalRequested = 0.0;
        var totalSimulated = 0.0;
        var totalDiscarded = 0.0;

        for (var i = 0; i < frameCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = ExecuteSingleFrame(frameDeltaSeconds, explicitMovement: null, pauseSimulation);
            totalFixedSteps += step.FixedStepsExecuted;
            totalRequested += step.RequestedSeconds;
            totalSimulated += step.SimulatedSeconds;
            totalDiscarded += step.DiscardedSeconds;
        }

        var result = new SimulationAdvanceResult(
            FramesExecuted: frameCount,
            FixedStepsExecuted: totalFixedSteps,
            FrameIndex: _window.Host.FrameIndex,
            SimulationStep: _window.Host.Clock.SimulationTick,
            RequestedSeconds: totalRequested,
            SimulatedSeconds: totalSimulated,
            DiscardedSeconds: totalDiscarded,
            AccumulatedSeconds: _window.Host.Clock.AccumulatedSeconds,
            IsSimulationPaused: pauseSimulation || _window.Host.Clock.IsPaused);

        onCompleted?.Invoke(CreateObservation(result));
        return result;
    }

    /// <summary>
    /// Advances by <paramref name="durationSeconds"/>, subdividing into frames that respect the host clock's
    /// lossless per-frame ceiling and processing any fractional remainder in the final frame.
    /// </summary>
    public SimulationAdvanceResult AdvanceBy(
        double durationSeconds,
        double? frameDeltaSeconds = null,
        bool pauseSimulation = false,
        Action<GameTestObservation<TGame>>? onCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(durationSeconds);
        if (frameDeltaSeconds is { } explicitSlice)
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(explicitSlice, nameof(frameDeltaSeconds));
        cancellationToken.ThrowIfCancellationRequested();

        var clock = _window.Host.Clock;
        if (durationSeconds == 0.0)
        {
            var zeroResult = new SimulationAdvanceResult(
                FramesExecuted: 0,
                FixedStepsExecuted: 0,
                FrameIndex: _window.Host.FrameIndex,
                SimulationStep: clock.SimulationTick,
                RequestedSeconds: 0.0,
                SimulatedSeconds: 0.0,
                DiscardedSeconds: 0.0,
                AccumulatedSeconds: clock.AccumulatedSeconds,
                IsSimulationPaused: pauseSimulation || clock.IsPaused);
            onCompleted?.Invoke(CreateObservation(zeroResult));
            return zeroResult;
        }

        var preferredSlice = frameDeltaSeconds ?? clock.FixedStepSeconds;
        if (durationSeconds - preferredSlice == durationSeconds && preferredSlice < durationSeconds)
            throw new ArgumentOutOfRangeException(nameof(frameDeltaSeconds),
                "Frame delta is too small relative to durationSeconds to make forward progress.");

        var framesExecuted = 0;
        var totalFixedSteps = 0;
        var totalRequested = 0.0;
        var totalSimulated = 0.0;
        var totalDiscarded = 0.0;
        var snapEpsilon = durationSeconds * FloatingPointRemainderTolerance;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = durationSeconds - totalRequested;
            if (remaining <= 0.0)
                break;

            var safeCeiling = pauseSimulation
                ? clock.MaxFrameDeltaSeconds
                : Math.Min(clock.MaxFrameDeltaSeconds, (clock.MaxCatchUpSteps * clock.FixedStepSeconds) - clock.AccumulatedSeconds);

            var maxSlice = Math.Min(preferredSlice, safeCeiling);
            if (maxSlice <= 0.0 || (remaining > maxSlice && totalRequested + maxSlice == totalRequested))
                throw new ArgumentOutOfRangeException(nameof(frameDeltaSeconds),
                    "Frame delta cannot make forward progress under the active SimulationClock limits.");

            double chunk;
            bool isFinalChunk;
            if (Math.Abs(remaining - maxSlice) <= snapEpsilon && maxSlice <= safeCeiling)
            {
                chunk = maxSlice;
                isFinalChunk = true;
            }
            else if (remaining <= maxSlice + snapEpsilon && remaining <= safeCeiling)
            {
                chunk = remaining;
                isFinalChunk = true;
            }
            else
            {
                chunk = Math.Min(remaining, maxSlice);
                isFinalChunk = chunk == remaining;
            }

            var step = ExecuteSingleFrame(chunk, explicitMovement: null, pauseSimulation);
            framesExecuted++;
            totalFixedSteps += step.FixedStepsExecuted;
            totalRequested += step.RequestedSeconds;
            totalSimulated += step.SimulatedSeconds;
            totalDiscarded += step.DiscardedSeconds;

            if (isFinalChunk)
                break;
        }

        var result = new SimulationAdvanceResult(
            FramesExecuted: framesExecuted,
            FixedStepsExecuted: totalFixedSteps,
            FrameIndex: _window.Host.FrameIndex,
            SimulationStep: clock.SimulationTick,
            RequestedSeconds: totalRequested,
            SimulatedSeconds: totalSimulated,
            DiscardedSeconds: totalDiscarded,
            AccumulatedSeconds: clock.AccumulatedSeconds,
            IsSimulationPaused: pauseSimulation || clock.IsPaused);

        onCompleted?.Invoke(CreateObservation(result));
        return result;
    }

    public SimulationAdvanceResult RunUntil(
        string conditionName,
        Func<TGame, bool> predicate,
        double frameDeltaSeconds,
        int maxFrames,
        double? maxSimulatedSeconds = null,
        bool pauseSimulation = false,
        Action<GameTestObservation<TGame>>? onCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return RunUntil(
            conditionName,
            predicate,
            static matched => matched,
            frameDeltaSeconds,
            maxFrames,
            maxSimulatedSeconds,
            pauseSimulation,
            onCompleted,
            cancellationToken);
    }

    public SimulationAdvanceResult RunUntil<TValue>(
        string conditionName,
        Func<TGame, TValue> selector,
        Func<TValue, bool> predicate,
        double frameDeltaSeconds,
        int maxFrames,
        double? maxSimulatedSeconds = null,
        bool pauseSimulation = false,
        Action<GameTestObservation<TGame>>? onCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(conditionName);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(frameDeltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFrames);
        if (maxSimulatedSeconds is { } maxSim)
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxSim, nameof(maxSimulatedSeconds));
        cancellationToken.ThrowIfCancellationRequested();

        var clock = _window.Host.Clock;
        var lastValue = selector(_game);
        if (predicate(lastValue))
        {
            var immediate = new SimulationAdvanceResult(
                FramesExecuted: 0,
                FixedStepsExecuted: 0,
                FrameIndex: _window.Host.FrameIndex,
                SimulationStep: clock.SimulationTick,
                RequestedSeconds: 0.0,
                SimulatedSeconds: 0.0,
                DiscardedSeconds: 0.0,
                AccumulatedSeconds: clock.AccumulatedSeconds,
                IsSimulationPaused: pauseSimulation || clock.IsPaused);
            onCompleted?.Invoke(CreateObservation(immediate));
            return immediate;
        }

        var framesExecuted = 0;
        var totalFixedSteps = 0;
        var totalRequested = 0.0;
        var totalSimulated = 0.0;
        var totalDiscarded = 0.0;

        while (framesExecuted < maxFrames && (maxSimulatedSeconds is null || totalSimulated < maxSimulatedSeconds.Value))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = ExecuteSingleFrame(frameDeltaSeconds, explicitMovement: null, pauseSimulation);
            framesExecuted++;
            totalFixedSteps += step.FixedStepsExecuted;
            totalRequested += step.RequestedSeconds;
            totalSimulated += step.SimulatedSeconds;
            totalDiscarded += step.DiscardedSeconds;

            lastValue = selector(_game);
            if (predicate(lastValue))
            {
                var reached = new SimulationAdvanceResult(
                    FramesExecuted: framesExecuted,
                    FixedStepsExecuted: totalFixedSteps,
                    FrameIndex: _window.Host.FrameIndex,
                    SimulationStep: clock.SimulationTick,
                    RequestedSeconds: totalRequested,
                    SimulatedSeconds: totalSimulated,
                    DiscardedSeconds: totalDiscarded,
                    AccumulatedSeconds: clock.AccumulatedSeconds,
                    IsSimulationPaused: pauseSimulation || clock.IsPaused);
                onCompleted?.Invoke(CreateObservation(reached));
                return reached;
            }
        }

        var formattedValue = FormatObservedValue(lastValue);
        var frameIndex = _window.Host.FrameIndex;
        var simulationStep = clock.SimulationTick;
        var limitText = maxSimulatedSeconds is { } simLimit
            ? $"maxFrames={maxFrames}, maxSimulatedSeconds={simLimit.ToString("G", CultureInfo.InvariantCulture)}"
            : $"maxFrames={maxFrames}";
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Condition '{conditionName}' was not satisfied within {limitText}. Last value: {formattedValue}; frameDeltaSeconds={frameDeltaSeconds:G}; framesExecuted={framesExecuted}; frameIndex={frameIndex}; simulationStep={simulationStep}.");

        var details = new Dictionary<string, SimulationDetailValue>(StringComparer.Ordinal)
        {
            ["condition"] = SimulationDetailValue.FromString(conditionName),
            ["frameDeltaSeconds"] = SimulationDetailValue.FromDouble(frameDeltaSeconds),
            ["frameIndex"] = SimulationDetailValue.FromUInt64(frameIndex),
            ["framesExecuted"] = SimulationDetailValue.FromInt64(framesExecuted),
            ["lastValue"] = ToDetailValue(lastValue),
            ["maxFrames"] = SimulationDetailValue.FromInt64(maxFrames),
            ["simulatedSeconds"] = SimulationDetailValue.FromDouble(totalSimulated),
            ["simulationStep"] = SimulationDetailValue.FromUInt64(simulationStep)
        };
        if (maxSimulatedSeconds is { } simLimitValue)
            details["maxSimulatedSeconds"] = SimulationDetailValue.FromDouble(simLimitValue);

        var issue = new SimulationIssue(
            Code: "wait_condition_timeout",
            Severity: SimulationIssueSeverity.Error,
            Message: message,
            EntityId: null,
            Details: details);

        RecordFailure(issue, SimulationReportStatus.Failed);
        throw new SimulationExpectationException(
            conditionName,
            formattedValue,
            frameDeltaSeconds,
            frameIndex,
            simulationStep,
            maxFrames,
            maxSimulatedSeconds,
            issue,
            message);
    }

    /// <summary>
    /// Advances until <paramref name="predicate"/> succeeds, failing early with
    /// <see cref="SimulationWaitFailureKind.NoProgress"/> if the caller-supplied
    /// <paramref name="progress"/> metric stalls before the simulation budget expires.
    /// </summary>
    public SimulationAdvanceResult RunUntil(
        string conditionName,
        Func<TGame, bool> predicate,
        double frameDeltaSeconds,
        int maxFrames,
        SimulationProgressRule<TGame> progress,
        int? maxSimulationSteps = null,
        double? maxSimulatedSeconds = null,
        bool pauseSimulation = false,
        string? entityId = null,
        Action<GameTestObservation<TGame>>? onCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return RunUntil(
            conditionName,
            predicate,
            static matched => matched,
            frameDeltaSeconds,
            maxFrames,
            progress,
            maxSimulationSteps,
            maxSimulatedSeconds,
            pauseSimulation,
            entityId,
            onCompleted,
            cancellationToken);
    }

    /// <summary>
    /// Advances until <paramref name="predicate"/> succeeds on <paramref name="selector"/>,
    /// distinguishing lack of progress (<see cref="SimulationWaitFailureKind.NoProgress"/>),
    /// non-finite progress (<see cref="SimulationWaitFailureKind.InvalidProgress"/>),
    /// and budget exhaustion (<see cref="SimulationWaitFailureKind.Timeout"/>).
    /// </summary>
    public SimulationAdvanceResult RunUntil<TValue>(
        string conditionName,
        Func<TGame, TValue> selector,
        Func<TValue, bool> predicate,
        double frameDeltaSeconds,
        int maxFrames,
        SimulationProgressRule<TGame> progress,
        int? maxSimulationSteps = null,
        double? maxSimulatedSeconds = null,
        bool pauseSimulation = false,
        string? entityId = null,
        Action<GameTestObservation<TGame>>? onCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(conditionName);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(progress);
        progress.Validate();
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(frameDeltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFrames);
        if (maxSimulationSteps is { } maxSteps)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSteps, nameof(maxSimulationSteps));
        if (maxSimulatedSeconds is { } maxSim)
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxSim, nameof(maxSimulatedSeconds));
        cancellationToken.ThrowIfCancellationRequested();

        var clock = _window.Host.Clock;
        var resolvedEntityId = entityId ?? progress.EntityId;
        var lastValue = selector(_game);
        if (predicate(lastValue))
        {
            var immediate = new SimulationAdvanceResult(
                FramesExecuted: 0,
                FixedStepsExecuted: 0,
                FrameIndex: _window.Host.FrameIndex,
                SimulationStep: clock.SimulationTick,
                RequestedSeconds: 0.0,
                SimulatedSeconds: 0.0,
                DiscardedSeconds: 0.0,
                AccumulatedSeconds: clock.AccumulatedSeconds,
                IsSimulationPaused: pauseSimulation || clock.IsPaused);
            onCompleted?.Invoke(CreateObservation(immediate));
            return immediate;
        }

        var initialProgress = progress.Selector(_game);
        if (!double.IsFinite(initialProgress))
        {
            throw RecordAndCreateProgressFailure(
                conditionName,
                lastValue,
                frameDeltaSeconds,
                maxFrames,
                maxSimulationSteps,
                maxSimulatedSeconds,
                progress,
                resolvedEntityId,
                SimulationWaitFailureKind.InvalidProgress,
                framesExecuted: 0,
                totalFixedSteps: 0,
                totalSimulated: 0.0,
                initialProgress: initialProgress,
                bestProgress: initialProgress,
                lastProgress: initialProgress,
                stalledFrames: 0,
                stalledSteps: 0,
                stalledSimulatedSeconds: 0.0);
        }

        var bestProgress = initialProgress;
        var lastProgress = initialProgress;
        var framesExecuted = 0;
        var totalFixedSteps = 0;
        var totalRequested = 0.0;
        var totalSimulated = 0.0;
        var totalDiscarded = 0.0;
        var stalledFrames = 0;
        var stalledSteps = 0;
        var stalledSimulatedSeconds = 0.0;

        while (framesExecuted < maxFrames &&
               (maxSimulationSteps is null || totalFixedSteps < maxSimulationSteps.Value) &&
               (maxSimulatedSeconds is null || totalSimulated < maxSimulatedSeconds.Value))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = ExecuteSingleFrame(frameDeltaSeconds, explicitMovement: null, pauseSimulation);
            framesExecuted++;
            totalFixedSteps += step.FixedStepsExecuted;
            totalRequested += step.RequestedSeconds;
            totalSimulated += step.SimulatedSeconds;
            totalDiscarded += step.DiscardedSeconds;

            lastValue = selector(_game);
            if (predicate(lastValue))
            {
                var reached = new SimulationAdvanceResult(
                    FramesExecuted: framesExecuted,
                    FixedStepsExecuted: totalFixedSteps,
                    FrameIndex: _window.Host.FrameIndex,
                    SimulationStep: clock.SimulationTick,
                    RequestedSeconds: totalRequested,
                    SimulatedSeconds: totalSimulated,
                    DiscardedSeconds: totalDiscarded,
                    AccumulatedSeconds: clock.AccumulatedSeconds,
                    IsSimulationPaused: pauseSimulation || clock.IsPaused);
                onCompleted?.Invoke(CreateObservation(reached));
                return reached;
            }

            lastProgress = progress.Selector(_game);
            if (!double.IsFinite(lastProgress))
            {
                throw RecordAndCreateProgressFailure(
                    conditionName,
                    lastValue,
                    frameDeltaSeconds,
                    maxFrames,
                    maxSimulationSteps,
                    maxSimulatedSeconds,
                    progress,
                    resolvedEntityId,
                    SimulationWaitFailureKind.InvalidProgress,
                    framesExecuted,
                    totalFixedSteps,
                    totalSimulated,
                    initialProgress,
                    bestProgress,
                    lastProgress,
                    stalledFrames,
                    stalledSteps,
                    stalledSimulatedSeconds);
            }

            if (progress.HasImproved(bestProgress, lastProgress))
            {
                bestProgress = lastProgress;
                stalledFrames = 0;
                stalledSteps = 0;
                stalledSimulatedSeconds = 0.0;
            }
            else
            {
                stalledFrames++;
                stalledSteps += step.FixedStepsExecuted;
                stalledSimulatedSeconds += step.SimulatedSeconds;

                if (progress.IsStalled(stalledFrames, stalledSteps, stalledSimulatedSeconds))
                {
                    throw RecordAndCreateProgressFailure(
                        conditionName,
                        lastValue,
                        frameDeltaSeconds,
                        maxFrames,
                        maxSimulationSteps,
                        maxSimulatedSeconds,
                        progress,
                        resolvedEntityId,
                        SimulationWaitFailureKind.NoProgress,
                        framesExecuted,
                        totalFixedSteps,
                        totalSimulated,
                        initialProgress,
                        bestProgress,
                        lastProgress,
                        stalledFrames,
                        stalledSteps,
                        stalledSimulatedSeconds);
                }
            }
        }

        throw RecordAndCreateProgressFailure(
            conditionName,
            lastValue,
            frameDeltaSeconds,
            maxFrames,
            maxSimulationSteps,
            maxSimulatedSeconds,
            progress,
            resolvedEntityId,
            SimulationWaitFailureKind.Timeout,
            framesExecuted,
            totalFixedSteps,
            totalSimulated,
            initialProgress,
            bestProgress,
            lastProgress,
            stalledFrames,
            stalledSteps,
            stalledSimulatedSeconds);
    }

    private SimulationExpectationException RecordAndCreateProgressFailure<TValue>(
        string conditionName,
        TValue lastValue,
        double frameDeltaSeconds,
        int maxFrames,
        int? maxSimulationSteps,
        double? maxSimulatedSeconds,
        SimulationProgressRule<TGame> progress,
        string? entityId,
        SimulationWaitFailureKind failureKind,
        int framesExecuted,
        int totalFixedSteps,
        double totalSimulated,
        double initialProgress,
        double bestProgress,
        double lastProgress,
        int stalledFrames,
        int stalledSteps,
        double stalledSimulatedSeconds)
    {
        var formattedValue = FormatObservedValue(lastValue);
        var frameIndex = _window.Host.FrameIndex;
        var simulationStep = _window.Host.Clock.SimulationTick;
        var metricName = progress.EffectiveMetricName;
        var directionText = progress.Direction == SimulationProgressDirection.Decreasing ? "decreasing" : "increasing";

        var code = failureKind switch
        {
            SimulationWaitFailureKind.NoProgress => "wait_no_progress",
            SimulationWaitFailureKind.InvalidProgress => "wait_invalid_progress",
            _ => "wait_condition_timeout"
        };

        var failureKindText = failureKind switch
        {
            SimulationWaitFailureKind.NoProgress => "no_progress",
            SimulationWaitFailureKind.InvalidProgress => "invalid_progress",
            _ => "timeout"
        };

        var message = failureKind switch
        {
            SimulationWaitFailureKind.NoProgress => string.Create(
                CultureInfo.InvariantCulture,
                $"Condition '{conditionName}' stalled without sufficient progress on '{metricName}' ({directionText}, minDelta={progress.MinDelta:G}). Initial={initialProgress:G}, best={bestProgress:G}, last={lastProgress:G}; stalledFrames={stalledFrames}; stalledSteps={stalledSteps}; stalledSimulatedSeconds={stalledSimulatedSeconds:G}; lastValue={formattedValue}; frameIndex={frameIndex}; simulationStep={simulationStep}."),
            SimulationWaitFailureKind.InvalidProgress => string.Create(
                CultureInfo.InvariantCulture,
                $"Condition '{conditionName}' observed a non-finite progress value ({lastProgress:G}) on '{metricName}'. Last value={formattedValue}; frameIndex={frameIndex}; simulationStep={simulationStep}."),
            _ => string.Create(
                CultureInfo.InvariantCulture,
                $"Condition '{conditionName}' was not satisfied within budget (maxFrames={maxFrames}{(maxSimulationSteps is { } ms ? $", maxSimulationSteps={ms}" : string.Empty)}{(maxSimulatedSeconds is { } mt ? $", maxSimulatedSeconds={mt.ToString("G", CultureInfo.InvariantCulture)}" : string.Empty)}). Metric '{metricName}' initial={initialProgress:G}, best={bestProgress:G}, last={lastProgress:G}; lastValue={formattedValue}; framesExecuted={framesExecuted}; fixedStepsExecuted={totalFixedSteps}; frameIndex={frameIndex}; simulationStep={simulationStep}.")
        };

        var details = new Dictionary<string, SimulationDetailValue>(StringComparer.Ordinal)
        {
            ["condition"] = SimulationDetailValue.FromString(conditionName),
            ["direction"] = SimulationDetailValue.FromString(directionText),
            ["failureKind"] = SimulationDetailValue.FromString(failureKindText),
            ["fixedStepsExecuted"] = SimulationDetailValue.FromInt64(totalFixedSteps),
            ["frameDeltaSeconds"] = SimulationDetailValue.FromDouble(frameDeltaSeconds),
            ["frameIndex"] = SimulationDetailValue.FromUInt64(frameIndex),
            ["framesExecuted"] = SimulationDetailValue.FromInt64(framesExecuted),
            ["lastValue"] = ToDetailValue(lastValue),
            ["maxFrames"] = SimulationDetailValue.FromInt64(maxFrames),
            ["metric"] = SimulationDetailValue.FromString(metricName),
            ["minDelta"] = SimulationDetailValue.FromDouble(progress.MinDelta),
            ["simulatedSeconds"] = SimulationDetailValue.FromDouble(totalSimulated),
            ["simulationStep"] = SimulationDetailValue.FromUInt64(simulationStep),
            ["stalledFrames"] = SimulationDetailValue.FromInt64(stalledFrames),
            ["stalledSimulatedSeconds"] = SimulationDetailValue.FromDouble(stalledSimulatedSeconds),
            ["stalledSteps"] = SimulationDetailValue.FromInt64(stalledSteps)
        };

        if (double.IsFinite(initialProgress))
            details["initialProgress"] = SimulationDetailValue.FromDouble(initialProgress);
        else
            details["initialProgress"] = SimulationDetailValue.FromString(initialProgress.ToString("G", CultureInfo.InvariantCulture));

        if (double.IsFinite(bestProgress))
            details["bestProgress"] = SimulationDetailValue.FromDouble(bestProgress);
        else
            details["bestProgress"] = SimulationDetailValue.FromString(bestProgress.ToString("G", CultureInfo.InvariantCulture));

        if (double.IsFinite(lastProgress))
            details["lastProgress"] = SimulationDetailValue.FromDouble(lastProgress);
        else
            details["lastProgress"] = SimulationDetailValue.FromString(lastProgress.ToString("G", CultureInfo.InvariantCulture));

        if (maxSimulationSteps is { } maxStepValue)
            details["maxSimulationSteps"] = SimulationDetailValue.FromInt64(maxStepValue);
        if (maxSimulatedSeconds is { } simLimitValue)
            details["maxSimulatedSeconds"] = SimulationDetailValue.FromDouble(simLimitValue);
        if (progress.MaxStallSteps is { } stallStepsLimit)
            details["maxStallSteps"] = SimulationDetailValue.FromInt64(stallStepsLimit);
        if (progress.MaxStallSimulatedSeconds is { } stallSecondsLimit)
            details["maxStallSimulatedSeconds"] = SimulationDetailValue.FromDouble(stallSecondsLimit);
        if (progress.MaxStallFrames is { } stallFramesLimit)
            details["maxStallFrames"] = SimulationDetailValue.FromInt64(stallFramesLimit);

        var issue = new SimulationIssue(
            Code: code,
            Severity: SimulationIssueSeverity.Error,
            Message: message,
            EntityId: entityId,
            Details: details);

        RecordFailure(issue, SimulationReportStatus.Failed);
        return new SimulationExpectationException(
            conditionName,
            formattedValue,
            frameDeltaSeconds,
            frameIndex,
            simulationStep,
            maxFrames,
            maxSimulatedSeconds,
            issue,
            message,
            failureKind);
    }

    /// <summary>
    /// Runs an observation and assertion block using the test runner's existing assertions while capturing
    /// the first divergent expectation for <c>simulation.json</c>.
    /// </summary>
    public void Checkpoint(
        string checkpointName,
        Action<GameTestObservation<TGame>> assertAndObserve,
        string? entityId = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointName);
        ArgumentNullException.ThrowIfNull(assertAndObserve);
        Capture?.Invoke(new("checkpoint", Name: checkpointName));

        var clock = _window.Host.Clock;
        var observation = CreateObservation(new SimulationAdvanceResult(
            FramesExecuted: 0,
            FixedStepsExecuted: 0,
            FrameIndex: _window.Host.FrameIndex,
            SimulationStep: clock.SimulationTick,
            RequestedSeconds: 0.0,
            SimulatedSeconds: 0.0,
            DiscardedSeconds: 0.0,
            AccumulatedSeconds: clock.AccumulatedSeconds,
            IsSimulationPaused: clock.IsPaused));

        try
        {
            assertAndObserve(observation);
        }
        catch (Exception ex)
        {
            var details = new Dictionary<string, SimulationDetailValue>(StringComparer.Ordinal)
            {
                ["checkpoint"] = SimulationDetailValue.FromString(checkpointName),
                ["exceptionType"] = SimulationDetailValue.FromString(ex.GetType().FullName ?? ex.GetType().Name),
                ["frameIndex"] = SimulationDetailValue.FromUInt64(_window.Host.FrameIndex),
                ["simulationStep"] = SimulationDetailValue.FromUInt64(clock.SimulationTick)
            };
            var issue = new SimulationIssue(
                Code: "expectation_failed",
                Severity: SimulationIssueSeverity.Error,
                Message: $"Checkpoint '{checkpointName}' failed at frame {_window.Host.FrameIndex}, step {clock.SimulationTick}: {ex.Message}",
                EntityId: entityId,
                Details: details);
            RecordFailure(issue, SimulationReportStatus.Failed);
            throw;
        }
    }

    /// <summary>
    /// Evaluates a typed selector and runs an existing assertion delegate, recording the first divergent expectation if it fails.
    /// </summary>
    public TValue Expect<TValue>(
        string expectationName,
        Func<TGame, TValue> selector,
        Action<TValue> assert,
        string? entityId = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(expectationName);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(assert);

        var observed = selector(_game);
        try
        {
            assert(observed);
            return observed;
        }
        catch (Exception ex)
        {
            var clock = _window.Host.Clock;
            var details = new Dictionary<string, SimulationDetailValue>(StringComparer.Ordinal)
            {
                ["exceptionType"] = SimulationDetailValue.FromString(ex.GetType().FullName ?? ex.GetType().Name),
                ["expectation"] = SimulationDetailValue.FromString(expectationName),
                ["frameIndex"] = SimulationDetailValue.FromUInt64(_window.Host.FrameIndex),
                ["observedValue"] = ToDetailValue(observed),
                ["simulationStep"] = SimulationDetailValue.FromUInt64(clock.SimulationTick)
            };
            var issue = new SimulationIssue(
                Code: "expectation_failed",
                Severity: SimulationIssueSeverity.Error,
                Message: $"Expectation '{expectationName}' failed at frame {_window.Host.FrameIndex}, step {clock.SimulationTick} (observed: {FormatObservedValue(observed)}): {ex.Message}",
                EntityId: entityId,
                Details: details);
            RecordFailure(issue, SimulationReportStatus.Failed);
            throw;
        }
    }

    public void RecordIssue(SimulationIssue issue, SimulationReportStatus? statusOverride = null)
    {
        ArgumentNullException.ThrowIfNull(issue);
        if (issue.Severity == SimulationIssueSeverity.Error)
            statusOverride ??= SimulationReportStatus.Failed;
        RecordFailure(issue, statusOverride);
    }

    public SimulationReport BuildReport(string scenario, string checkpoint)
    {
        SimulationArtifactPath.ValidateSegment(scenario, nameof(scenario));
        SimulationArtifactPath.ValidateSegment(checkpoint, nameof(checkpoint));

        var timing = _disposed
            ? _lastTiming
            : CaptureTiming();

        var history = new SimulationHistorySummary(
            Enabled: _recordCommandHistory,
            MaxEntries: _maxCommandHistoryEntries,
            RecordedCount: _commandHistory?.Count ?? 0,
            DroppedCount: _droppedCommands);

        return new SimulationReport(
            SchemaVersion: SimulationReport.CurrentSchemaVersion,
            Kind: SimulationReport.SimulationKind,
            Scenario: scenario,
            Checkpoint: checkpoint,
            FrameIndex: FrameIndex,
            SimulationStep: SimulationStep,
            Status: Status,
            Phase: "simulation",
            Timing: timing,
            History: history,
            Commands: CommandHistory,
            FirstDivergence: FirstDivergence,
            Issues: [.. _issues])
        {
            Seed = _seed,
            Parameters = _parameters
        };
    }

    public Task<string> ExportReportAsync(
        string runDirectory,
        string scenario,
        string checkpoint,
        CancellationToken cancellationToken = default) =>
        BuildReport(scenario, checkpoint).WriteToRunDirectoryAsync(runDirectory, cancellationToken);

    /// <summary>
    /// Exports <c>simulation.json</c> without throwing I/O errors so failure-path evidence saving never masks the original exception.
    /// </summary>
    public async Task<(bool Succeeded, string? Path, Exception? Error)> TryExportReportAsync(
        string runDirectory,
        string scenario,
        string checkpoint,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var report = BuildReport(scenario, checkpoint);
            var result = await report.TryWriteToRunDirectoryAsync(runDirectory, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
                LastEvidenceExportError = result.Error;
            return result;
        }
        catch (Exception ex)
        {
            LastEvidenceExportError = ex;
            return (false, null, ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _lastFrameIndex = _window.Host.FrameIndex;
        _lastSimulationStep = _window.Host.Clock.SimulationTick;
        _lastTiming = CaptureTiming();
        _disposed = true;
        await _window.DisposeAsync().ConfigureAwait(false);
    }

    private SimulationAdvanceResult ExecuteSingleFrame(double deltaSeconds, Vector3? explicitMovement, bool pauseSimulation)
    {
        var clock = _window.Host.Clock;
        var accBefore = clock.AccumulatedSeconds;

        Capture?.Invoke(new("frame", Delta: deltaSeconds, Movement: explicitMovement, Pause: pauseSimulation));
        _window.UpdateInput(_keyboard, _gamepad);

        SimulationFrameStep frameStep;
        try
        {
            var pauseOverride = pauseSimulation ? (bool?)true : null;
            var movementToApply = explicitMovement ?? _movementOverride;
            frameStep = movementToApply is { } movement
                ? _window.StepFrame(deltaSeconds, movement, pauseOverride)
                : _window.StepFrame(deltaSeconds, pauseOverride);
        }
        catch (Exception ex)
        {
            Capture?.Invoke(new("fault", Name: ex.GetType().FullName ?? ex.GetType().Name));
            var details = new Dictionary<string, SimulationDetailValue>(StringComparer.Ordinal)
            {
                ["deltaSeconds"] = SimulationDetailValue.FromDouble(deltaSeconds),
                ["exceptionType"] = SimulationDetailValue.FromString(ex.GetType().FullName ?? ex.GetType().Name),
                ["frameIndex"] = SimulationDetailValue.FromUInt64(_window.Host.FrameIndex),
                ["simulationStep"] = SimulationDetailValue.FromUInt64(clock.SimulationTick)
            };
            var issue = new SimulationIssue(
                Code: "simulation_step_exception",
                Severity: SimulationIssueSeverity.Error,
                Message: $"Simulation threw {ex.GetType().Name} at frame {_window.Host.FrameIndex}, step {clock.SimulationTick}: {ex.Message}",
                EntityId: null,
                Details: details);
            RecordFailure(issue, SimulationReportStatus.Error);
            throw;
        }

        var accAfter = clock.AccumulatedSeconds;
        var simulated = frameStep.FixedStepCount * frameStep.FixedStepSeconds;
        var rawDiscarded = (accBefore + deltaSeconds) - (simulated + accAfter);
        var discarded = rawDiscarded > 1e-15 ? rawDiscarded : 0.0;

        TotalRequestedSeconds += deltaSeconds;
        TotalSimulatedSeconds += simulated;
        TotalDiscardedSeconds += discarded;

        return new SimulationAdvanceResult(
            FramesExecuted: 1,
            FixedStepsExecuted: frameStep.FixedStepCount,
            FrameIndex: _window.Host.FrameIndex,
            SimulationStep: frameStep.SimulationTick,
            RequestedSeconds: deltaSeconds,
            SimulatedSeconds: simulated,
            DiscardedSeconds: discarded,
            AccumulatedSeconds: accAfter,
            IsSimulationPaused: frameStep.IsSimulationPaused);
    }

    private GameTestObservation<TGame> CreateObservation(SimulationAdvanceResult advance) =>
        new(_game, _window.Window, _window.Host.Clock, _window.Host.FrameIndex, _window.Host.Clock.SimulationTick, advance);

    private SimulationTimingSummary CaptureTiming()
    {
        var clock = _window.Host.Clock;
        return new SimulationTimingSummary(
            FixedStepSeconds: clock.FixedStepSeconds,
            RequestedSeconds: TotalRequestedSeconds,
            SimulatedSeconds: TotalSimulatedSeconds,
            DiscardedSeconds: TotalDiscardedSeconds,
            AccumulatedSeconds: clock.AccumulatedSeconds,
            TotalRenderSeconds: clock.TotalRenderTimeSeconds,
            IsPaused: clock.IsPaused);
    }

    private void RecordFailure(SimulationIssue issue, SimulationReportStatus? statusOverride)
    {
        _issues.Add(issue);
        if (FirstDivergence is null && issue.Severity == SimulationIssueSeverity.Error)
            FirstDivergence = issue;

        if (statusOverride is { } next)
        {
            if (next == SimulationReportStatus.Error)
                Status = SimulationReportStatus.Error;
            else if (next == SimulationReportStatus.Failed && Status != SimulationReportStatus.Error)
                Status = SimulationReportStatus.Failed;
            else if (next == SimulationReportStatus.Skipped && Status == SimulationReportStatus.Passed)
                Status = SimulationReportStatus.Skipped;
        }
    }

    private void RecordInputCommand(in InputEvent input)
    {
        switch (input.Kind)
        {
            case InputEventKind.Focus:
                RecordCommand(SimulationCommandCategory.Window, input.IsDown ? "window_focus_gained" : "window_focus_lost");
                break;
            case InputEventKind.Key when input.IsDown && !input.IsRepeat && input.Key == KeyCode.Escape:
                RecordCommand(SimulationCommandCategory.Window, "key_down", argument: "Escape");
                break;
            case InputEventKind.Key:
                var keyAction = input.IsDown ? (input.IsRepeat ? "key_repeat" : "key_down") : "key_up";
                RecordCommand(SimulationCommandCategory.Simulation, keyAction, argument: input.Key.ToString());
                break;
            case InputEventKind.GamepadConnected:
                RecordCommand(SimulationCommandCategory.Simulation, input.IsDown ? "gamepad_connect" : "gamepad_disconnect",
                    argument: input.Code.ToString(CultureInfo.InvariantCulture));
                break;
            case InputEventKind.GamepadButton:
                RecordCommand(SimulationCommandCategory.Simulation, input.IsDown ? "gamepad_button_down" : "gamepad_button_up",
                    argument: input.GamepadButton.ToString());
                break;
            case InputEventKind.GamepadAxis:
                RecordCommand(SimulationCommandCategory.Simulation, "gamepad_axis",
                    argument: string.Create(CultureInfo.InvariantCulture, $"{input.GamepadAxis}={input.AxisValue:0.###}"));
                break;
            default:
                RecordCommand(SimulationCommandCategory.Simulation, "input_event", argument: input.Kind.ToString());
                break;
        }
    }

    private void RecordCommand(
        SimulationCommandCategory category,
        string name,
        Vector3? vector = null,
        string? argument = null)
    {
        if (!_recordCommandHistory)
            return;

        _commandSequence++;
        if (_commandHistory is null || _maxCommandHistoryEntries == 0)
        {
            _droppedCommands++;
            return;
        }

        if (_commandHistory.Count == _maxCommandHistoryEntries)
        {
            _commandHistory.Dequeue();
            _droppedCommands++;
        }

        _commandHistory.Enqueue(new SimulationCommandRecord(
            Sequence: _commandSequence,
            Category: category,
            Name: name,
            FrameIndex: _window.Host.FrameIndex,
            SimulationStep: _window.Host.Clock.SimulationTick,
            Vector: vector,
            Argument: argument));
    }

    private static async ValueTask TryWriteLoadFailureEvidenceAsync(FrozenTestSessionOptions options, Exception exception)
    {
        if (string.IsNullOrWhiteSpace(options.EvidenceRunDirectory) || string.IsNullOrWhiteSpace(options.Scenario))
            return;

        try
        {
            var checkpoint = options.DefaultCheckpoint ?? "load";
            ReplayEvidence.CheckPath(SimulationArtifactPath.Resolve(options.EvidenceRunDirectory, options.Scenario, checkpoint));
            var report = SimulationReport.FromLoadFailure(options.Scenario, checkpoint, exception) with
            {
                Seed = options.Seed,
                Parameters = options.Parameters
            };
            await report.WriteToRunDirectoryAsync(options.EvidenceRunDirectory, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exportError)
        {
            try
            {
                options.OnEvidenceExportError?.Invoke(exportError);
            }
            catch (Exception)
            {
                // A diagnostic callback must never replace the original load exception.
            }
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static string FormatObservedValue<TValue>(TValue value) => value switch
    {
        null => "null",
        Vector3 v => string.Create(CultureInfo.InvariantCulture, $"[{v.X:G}, {v.Y:G}, {v.Z:G}]"),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    private static SimulationDetailValue ToDetailValue<TValue>(TValue value) => value switch
    {
        null => SimulationDetailValue.Null,
        bool b => SimulationDetailValue.FromBool(b),
        int i => SimulationDetailValue.FromInt64(i),
        long l => SimulationDetailValue.FromInt64(l),
        ulong ul => SimulationDetailValue.FromUInt64(ul),
        float f when float.IsFinite(f) => SimulationDetailValue.FromDouble(f),
        double d when double.IsFinite(d) => SimulationDetailValue.FromDouble(d),
        Vector3 v when v.IsAllFinite => SimulationDetailValue.FromVector3(v),
        _ => SimulationDetailValue.FromString(FormatObservedValue(value))
    };

    private sealed class FixedStepInputEdgeConsumer(KeyboardState keyboard, GamepadState gamepad) : GameSubsystem
    {
        internal Action<ulong>? AfterStep { get; set; }
        public override int ExecutionOrder => int.MaxValue;

        protected override void OnFixedUpdate(in FixedStepContext step)
        {
            AfterStep?.Invoke(step.SimulationTick);
            keyboard.EndFrame();
            gamepad.EndFrame();
        }
    }
}
