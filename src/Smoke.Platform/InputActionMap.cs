using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Platform;

/// <summary>
/// Allocation-free action map binding keyboard, mouse button, gamepad button, and gamepad axis inputs to typed
/// <typeparamref name="TAction"/> actions with multi-binding support, runtime remapping, 1D/2D unit-disk queries, and
/// focus-loss clearing.
/// </summary>
public sealed class InputActionMap<TAction> where TAction : struct, Enum
{
    private const int InitialBindingStride = 8;
    private const int MouseButtonCount = 5;
    private const float PointerMoveSwitchThresholdSq = 16f; // 4 px

    private readonly TypeCode _actionTypeCode;
    private readonly int[]? _valueToSlot;
    private readonly Dictionary<TAction, int>? _sparseSlots;
    private readonly int _actionCount;

    private int _bindingStride = InitialBindingStride;
    private InputBinding[] _bindings;
    private int[] _bindingCounts;
    private int _defaultStride = InitialBindingStride;
    private InputBinding[] _defaultBindings;
    private int[] _defaultBindingCounts;

    private readonly bool[] _actionDown;
    private readonly bool[] _actionPressed;
    private readonly bool[] _actionReleased;

    private byte _mouseDownMask;
    private byte _mousePressedMask;
    private byte _mouseReleasedMask;
    private bool _hasPointerPosition;
    private float _lastPointerX;
    private float _lastPointerY;

    public InputActionMap(KeyboardState? keyboard = null, GamepadState? gamepad = null)
    {
        Keyboard = keyboard ?? new KeyboardState();
        Gamepad = gamepad ?? new GamepadState();
        _actionTypeCode = Type.GetTypeCode(typeof(TAction));

        var values = Enum.GetValues<TAction>();
        var distinctValues = new List<TAction>(values.Length);
        var seen = new HashSet<TAction>();
        var maxDenseValue = -1L;
        var denseCompatible = true;

        foreach (var value in values)
        {
            if (!seen.Add(value))
                continue;
            distinctValues.Add(value);
            if (!TryGetNonNegativeInt64(value, _actionTypeCode, out var raw) || raw > 255)
                denseCompatible = false;
            else if (raw > maxDenseValue)
                maxDenseValue = raw;
        }

        _actionCount = distinctValues.Count;
        if (denseCompatible && _actionCount > 0)
        {
            _valueToSlot = new int[(int)maxDenseValue + 1];
            Array.Fill(_valueToSlot, -1);
            for (var slot = 0; slot < distinctValues.Count; slot++)
            {
                TryGetNonNegativeInt64(distinctValues[slot], _actionTypeCode, out var raw);
                _valueToSlot[(int)raw] = slot;
            }
        }
        else
        {
            _sparseSlots = new Dictionary<TAction, int>(_actionCount);
            for (var slot = 0; slot < distinctValues.Count; slot++)
                _sparseSlots[distinctValues[slot]] = slot;
        }

        _bindings = new InputBinding[_actionCount * _bindingStride];
        _bindingCounts = new int[_actionCount];
        _defaultBindings = new InputBinding[_actionCount * _defaultStride];
        _defaultBindingCounts = new int[_actionCount];
        _actionDown = new bool[_actionCount];
        _actionPressed = new bool[_actionCount];
        _actionReleased = new bool[_actionCount];
    }

    public KeyboardState Keyboard { get; }
    public GamepadState Gamepad { get; }
    public InputDeviceKind ActiveDevice { get; private set; } = InputDeviceKind.KeyboardMouse;

    public void AddDefaultBinding(TAction action, InputBinding binding)
    {
        if (binding.Kind == InputBindingKind.None)
            return;
        var slot = GetSlot(action);
        AppendBinding(ref _defaultBindings, _defaultBindingCounts, ref _defaultStride, slot, binding);
        AppendBinding(ref _bindings, _bindingCounts, ref _bindingStride, slot, binding);
        UpdateActionDigitalState(slot);
    }

    public void BindDefaults(TAction action, params ReadOnlySpan<InputBinding> bindings)
    {
        foreach (var binding in bindings)
            AddDefaultBinding(action, binding);
    }

    public void AddBinding(TAction action, InputBinding binding)
    {
        if (binding.Kind == InputBindingKind.None)
            return;
        var slot = GetSlot(action);
        AppendBinding(ref _bindings, _bindingCounts, ref _bindingStride, slot, binding);
        UpdateActionDigitalState(slot);
    }

    public void SetBinding(TAction action, InputBinding binding, int slotIndex = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slotIndex);
        var slot = GetSlot(action);
        var count = _bindingCounts[slot];
        if (slotIndex > count)
            throw new ArgumentOutOfRangeException(nameof(slotIndex),
                $"Slot index {slotIndex} exceeds active binding count {count}.");

        if (binding.Kind == InputBindingKind.None)
        {
            if (slotIndex < count)
            {
                var baseIndex = slot * _bindingStride;
                for (var i = slotIndex; i < count - 1; i++)
                    _bindings[baseIndex + i] = _bindings[baseIndex + i + 1];
                _bindingCounts[slot] = count - 1;
                _bindings[baseIndex + count - 1] = default;
            }
            UpdateActionDigitalState(slot);
            return;
        }

        if (slotIndex == count)
        {
            EnsureCapacity(ref _bindings, _bindingCounts, ref _bindingStride, slot, count + 1);
            _bindings[slot * _bindingStride + count] = binding;
            _bindingCounts[slot] = count + 1;
        }
        else
        {
            _bindings[slot * _bindingStride + slotIndex] = binding;
        }
        UpdateActionDigitalState(slot);
    }

    public void SetBindings(TAction action, ReadOnlySpan<InputBinding> bindings)
    {
        var slot = GetSlot(action);
        _bindingCounts[slot] = 0;
        foreach (var binding in bindings)
        {
            if (binding.Kind != InputBindingKind.None)
                AppendBinding(ref _bindings, _bindingCounts, ref _bindingStride, slot, binding);
        }
        UpdateActionDigitalState(slot);
    }

    public void ClearBindings(TAction action)
    {
        var slot = GetSlot(action);
        var baseIndex = slot * _bindingStride;
        Array.Clear(_bindings, baseIndex, _bindingCounts[slot]);
        _bindingCounts[slot] = 0;
        UpdateActionDigitalState(slot);
    }

    public void ClearAllBindings()
    {
        Array.Clear(_bindings);
        Array.Clear(_bindingCounts);
        UpdateActionDigitalStates();
    }

    public void ResetDefaults()
    {
        for (var slot = 0; slot < _actionCount; slot++)
            CopyDefaultsToActive(slot);
        UpdateActionDigitalStates();
    }

    public void ResetDefaults(TAction action)
    {
        var slot = GetSlot(action);
        CopyDefaultsToActive(slot);
        UpdateActionDigitalState(slot);
    }

    public ReadOnlySpan<InputBinding> GetBindings(TAction action)
    {
        var slot = GetSlot(action);
        return _bindings.AsSpan(slot * _bindingStride, _bindingCounts[slot]);
    }

    public ReadOnlySpan<InputBinding> GetDefaultBindings(TAction action)
    {
        var slot = GetSlot(action);
        return _defaultBindings.AsSpan(slot * _defaultStride, _defaultBindingCounts[slot]);
    }

    public InputBinding GetPrimaryBinding(TAction action, InputDeviceKind preferredDevice)
    {
        var bindings = GetBindings(action);
        if (bindings.IsEmpty)
            return InputBinding.None;
        for (var i = 0; i < bindings.Length; i++)
        {
            var binding = bindings[i];
            if (binding.Kind != InputBindingKind.None && binding.DeviceKind == preferredDevice)
                return binding;
        }
        return bindings[0];
    }

    public InputBinding GetPrimaryBinding(TAction action) => GetPrimaryBinding(action, ActiveDevice);

    /// <summary>Updates <see cref="ActiveDevice"/> from an input event without modifying action states (e.g. while a modal menu is open).</summary>
    public void ObserveDevice(in InputEvent input) => UpdateActiveDevice(in input, useProcessedGamepadAxes: false);

    /// <summary>
    /// Tracks mouse button transitions, focus loss, and <see cref="ActiveDevice"/> from an <see cref="InputEvent"/>
    /// without mutating <see cref="Keyboard"/> or <see cref="Gamepad"/>. Pair with
    /// <see cref="EvaluateFromSnapshots(KeyboardState, GamepadState)"/> when the host owns keyboard/gamepad snapshots.
    /// </summary>
    public void ProcessMouseAndFocus(in InputEvent input)
    {
        if (input.Kind == InputEventKind.Focus && !input.IsDown)
        {
            _mouseDownMask = 0;
            _mousePressedMask = 0;
            _mouseReleasedMask = 0;
            _hasPointerPosition = false;
            Array.Clear(_actionDown);
            Array.Clear(_actionPressed);
            Array.Clear(_actionReleased);
            return;
        }

        if (input.Kind == InputEventKind.MouseButton && (uint)input.Code < MouseButtonCount)
        {
            var bit = (byte)(1 << input.Code);
            var wasDown = (_mouseDownMask & bit) != 0;
            if (input.IsDown)
            {
                _mouseDownMask |= bit;
                if (!wasDown)
                    _mousePressedMask |= bit;
            }
            else
            {
                _mouseDownMask &= (byte)~bit;
                if (wasDown)
                    _mouseReleasedMask |= bit;
            }
        }

        UpdateActiveDevice(in input, useProcessedGamepadAxes: false);
    }

    /// <summary>
    /// Recomputes all digital action states and single-frame edges against externally managed
    /// <paramref name="keyboard"/> and <paramref name="gamepad"/> snapshots without allocating.
    /// </summary>
    public void EvaluateFromSnapshots(KeyboardState keyboard, GamepadState gamepad)
    {
        ArgumentNullException.ThrowIfNull(keyboard);
        ArgumentNullException.ThrowIfNull(gamepad);

        UpdateActiveDeviceFromSnapshots(keyboard, gamepad);

        Array.Clear(_actionPressed);
        Array.Clear(_actionReleased);

        for (var slot = 0; slot < _actionCount; slot++)
            UpdateActionDigitalState(slot, keyboard, gamepad);

        _mousePressedMask = 0;
        _mouseReleasedMask = 0;
    }

    private void UpdateActiveDeviceFromSnapshots(KeyboardState keyboard, GamepadState gamepad)
    {
        if (keyboard.WasAnyPressed)
        {
            ActiveDevice = InputDeviceKind.KeyboardMouse;
            return;
        }

        if (!gamepad.IsConnected)
            return;

        for (var i = 0; i < GamepadState.ButtonCount; i++)
        {
            var btn = (GamepadButton)i;
            if (gamepad.IsDown(btn) || gamepad.WasPressed(btn))
            {
                ActiveDevice = InputDeviceKind.Gamepad;
                return;
            }
        }

        if (gamepad.LeftStick.LengthSquared() > 0.01f ||
            gamepad.RightStick.LengthSquared() > 0.01f ||
            gamepad.LeftTrigger > 0.05f ||
            gamepad.RightTrigger > 0.05f)
        {
            ActiveDevice = InputDeviceKind.Gamepad;
        }
    }

    public void Process(in InputEvent input)
    {
        if (input.Kind == InputEventKind.Focus && !input.IsDown)
        {
            Clear();
            return;
        }

        Keyboard.Process(in input);
        Gamepad.Process(in input);

        if (input.Kind == InputEventKind.MouseButton && (uint)input.Code < MouseButtonCount)
        {
            var bit = (byte)(1 << input.Code);
            var wasDown = (_mouseDownMask & bit) != 0;
            if (input.IsDown)
            {
                _mouseDownMask |= bit;
                if (!wasDown)
                    _mousePressedMask |= bit;
            }
            else
            {
                _mouseDownMask &= (byte)~bit;
                if (wasDown)
                    _mouseReleasedMask |= bit;
            }
        }

        UpdateActiveDevice(in input, useProcessedGamepadAxes: true);
        UpdateActionDigitalStates();
    }

    private void UpdateActiveDevice(in InputEvent input, bool useProcessedGamepadAxes)
    {
        switch (input.Kind)
        {
            case InputEventKind.Key:
                if (input.IsDown && !input.IsRepeat && (uint)input.Code < 256 && input.Key != KeyCode.None)
                    ActiveDevice = InputDeviceKind.KeyboardMouse;
                break;
            case InputEventKind.MouseButton:
                if (input.IsDown && (uint)input.Code < MouseButtonCount)
                    ActiveDevice = InputDeviceKind.KeyboardMouse;
                break;
            case InputEventKind.MouseWheel:
                if ((float.IsFinite(input.X) && input.X != 0f) || (float.IsFinite(input.Y) && input.Y != 0f))
                    ActiveDevice = InputDeviceKind.KeyboardMouse;
                break;
            case InputEventKind.MouseDelta:
                if (float.IsFinite(input.X) && float.IsFinite(input.Y) &&
                    (input.X * input.X + input.Y * input.Y) >= PointerMoveSwitchThresholdSq)
                    ActiveDevice = InputDeviceKind.KeyboardMouse;
                break;
            case InputEventKind.MousePosition:
                if (!float.IsFinite(input.X) || !float.IsFinite(input.Y) || input.X < -1e20f || input.Y < -1e20f)
                {
                    _hasPointerPosition = false;
                }
                else if (!_hasPointerPosition)
                {
                    _lastPointerX = input.X;
                    _lastPointerY = input.Y;
                    _hasPointerPosition = true;
                }
                else if (ActiveDevice == InputDeviceKind.KeyboardMouse)
                {
                    _lastPointerX = input.X;
                    _lastPointerY = input.Y;
                }
                else
                {
                    var dx = input.X - _lastPointerX;
                    var dy = input.Y - _lastPointerY;
                    if (dx * dx + dy * dy >= PointerMoveSwitchThresholdSq)
                    {
                        ActiveDevice = InputDeviceKind.KeyboardMouse;
                        _lastPointerX = input.X;
                        _lastPointerY = input.Y;
                    }
                }
                break;
            case InputEventKind.GamepadConnected:
                if (!input.IsDown)
                    ActiveDevice = InputDeviceKind.KeyboardMouse;
                break;
            case InputEventKind.GamepadButton:
                if (input.IsDown && !input.IsRepeat && (uint)input.Code < GamepadState.ButtonCount)
                    ActiveDevice = InputDeviceKind.Gamepad;
                break;
            case InputEventKind.GamepadAxis:
                if ((uint)input.Code < GamepadState.AxisCount && float.IsFinite(input.X))
                {
                    var axis = (GamepadAxis)input.Code;
                    bool active;
                    if (useProcessedGamepadAxes)
                    {
                        active = MathF.Abs(Gamepad.GetAxis(axis)) > 0f;
                    }
                    else
                    {
                        var deadzone = Gamepad.Deadzone;
                        active = axis switch
                        {
                            GamepadAxis.LeftX or GamepadAxis.LeftY => MathF.Abs(input.X) > deadzone.LeftStickDeadzone,
                            GamepadAxis.RightX or GamepadAxis.RightY => MathF.Abs(input.X) > deadzone.RightStickDeadzone,
                            GamepadAxis.LeftTrigger or GamepadAxis.RightTrigger => input.X > deadzone.TriggerThreshold,
                            _ => false
                        };
                    }
                    if (active)
                        ActiveDevice = InputDeviceKind.Gamepad;
                }
                break;
        }
    }

    /// <summary>Re-evaluates digital edge flags when underlying <see cref="Keyboard"/> or <see cref="Gamepad"/> states are updated directly.</summary>
    public void SyncState() => UpdateActionDigitalStates();

    /// <summary>
    /// Ends one fixed game step. Presses and releases are consumed, so a later step of the same frame does not act on them
    /// again. A game that runs several fixed steps per rendered frame calls this after each step and
    /// <see cref="EndFrame(int)"/> once per frame.
    /// </summary>
    public void EndStep() => EndFrame();

    /// <summary>
    /// Ends a rendered frame that ran <paramref name="stepsRun"/> fixed game steps, each already ended with
    /// <see cref="EndStep"/>. A frame that ran none, on a display faster than the step rate, keeps its presses and
    /// releases for the next step instead of losing them.
    /// </summary>
    public void EndFrame(int stepsRun)
    {
        if (stepsRun > 0)
            EndFrame();
    }

    public void EndFrame()
    {
        Array.Clear(_actionPressed);
        Array.Clear(_actionReleased);
        _mousePressedMask = 0;
        _mouseReleasedMask = 0;
        Keyboard.EndFrame();
        Gamepad.EndFrame();
    }

    public void Clear()
    {
        Keyboard.Clear();
        Gamepad.Clear();
        _mouseDownMask = 0;
        _mousePressedMask = 0;
        _mouseReleasedMask = 0;
        _hasPointerPosition = false;
        Array.Clear(_actionDown);
        Array.Clear(_actionPressed);
        Array.Clear(_actionReleased);
    }

    public bool IsDown(TAction action) => _actionDown[GetSlot(action)];
    public bool WasPressed(TAction action) => _actionPressed[GetSlot(action)];
    public bool WasReleased(TAction action) => _actionReleased[GetSlot(action)];

    public bool IsMouseButtonDown(MouseButton button) =>
        (uint)button < MouseButtonCount && (_mouseDownMask & (1 << (int)button)) != 0;

    public bool WasMouseButtonPressed(MouseButton button) =>
        (uint)button < MouseButtonCount && (_mousePressedMask & (1 << (int)button)) != 0;

    public bool WasMouseButtonReleased(MouseButton button) =>
        (uint)button < MouseButtonCount && (_mouseReleasedMask & (1 << (int)button)) != 0;

    /// <summary>Returns whether any mouse-button binding on <paramref name="action"/> is currently held.</summary>
    public bool IsMouseActionDown(TAction action)
    {
        var slot = GetSlot(action);
        var count = _bindingCounts[slot];
        var baseIndex = slot * _bindingStride;
        for (var i = 0; i < count; i++)
        {
            ref readonly var binding = ref _bindings[baseIndex + i];
            if (binding.Kind == InputBindingKind.MouseButton &&
                (uint)binding.Code < MouseButtonCount &&
                (_mouseDownMask & (1 << binding.Code)) != 0)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Reads a 1D axis in <c>[-1, 1]</c>, taking the maximum positive and negative contributions across all bindings.</summary>
    public float ReadAxis(TAction action) => ReadAxis(action, Keyboard, Gamepad);

    /// <summary>Reads a 1D axis in <c>[-1, 1]</c> against externally managed <paramref name="keyboard"/> and <paramref name="gamepad"/> snapshots.</summary>
    public float ReadAxis(TAction action, KeyboardState keyboard, GamepadState gamepad)
    {
        var slot = GetSlot(action);
        var count = _bindingCounts[slot];
        var baseIndex = slot * _bindingStride;
        var maxPositive = 0f;
        var maxNegative = 0f;

        for (var i = 0; i < count; i++)
        {
            var contribution = ReadBindingAxis(in _bindings[baseIndex + i], keyboard, gamepad);
            if (contribution > 0f)
                maxPositive = MathF.Max(maxPositive, contribution);
            else if (contribution < 0f)
                maxNegative = MathF.Max(maxNegative, -contribution);
        }

        return Math.Clamp(maxPositive - maxNegative, -1f, 1f);
    }

    /// <summary>Combines separate positive and negative actions into a clamped 1D axis in <c>[-1, 1]</c>.</summary>
    public float ReadAxis(TAction positiveAction, TAction negativeAction) =>
        ReadAxis(positiveAction, negativeAction, Keyboard, Gamepad);

    /// <summary>Combines separate positive and negative actions into a clamped 1D axis in <c>[-1, 1]</c> against external snapshots.</summary>
    public float ReadAxis(TAction positiveAction, TAction negativeAction, KeyboardState keyboard, GamepadState gamepad) =>
        Math.Clamp(Math.Clamp(ReadAxis(positiveAction, keyboard, gamepad), 0f, 1f) - Math.Clamp(ReadAxis(negativeAction, keyboard, gamepad), 0f, 1f), -1f, 1f);

    /// <summary>Reads two axis actions and clamps their combined vector onto the unit disk.</summary>
    public Vector2 ReadVector2(TAction xAxisAction, TAction yAxisAction) =>
        ReadVector2(xAxisAction, yAxisAction, Keyboard, Gamepad);

    /// <summary>Reads two axis actions against external snapshots and clamps their combined vector onto the unit disk.</summary>
    public Vector2 ReadVector2(TAction xAxisAction, TAction yAxisAction, KeyboardState keyboard, GamepadState gamepad) =>
        ClampToUnitDisk(new Vector2(ReadAxis(xAxisAction, keyboard, gamepad), ReadAxis(yAxisAction, keyboard, gamepad)));

    /// <summary>Reads four directional actions (e.g., WASD + analog stick) and clamps their combined vector onto the unit disk.</summary>
    public Vector2 ReadVector2(TAction positiveX, TAction negativeX, TAction positiveY, TAction negativeY) =>
        ReadVector2(positiveX, negativeX, positiveY, negativeY, Keyboard, Gamepad);

    /// <summary>Reads four directional actions against external snapshots and clamps their combined vector onto the unit disk.</summary>
    public Vector2 ReadVector2(TAction positiveX, TAction negativeX, TAction positiveY, TAction negativeY, KeyboardState keyboard, GamepadState gamepad) =>
        ClampToUnitDisk(new Vector2(ReadAxis(positiveX, negativeX, keyboard, gamepad), ReadAxis(positiveY, negativeY, keyboard, gamepad)));

    private static Vector2 ClampToUnitDisk(Vector2 vector)
    {
        var lenSq = vector.LengthSquared();
        return lenSq > 1f ? vector / MathF.Sqrt(lenSq) : vector;
    }

    private void UpdateActionDigitalStates()
    {
        for (var slot = 0; slot < _actionCount; slot++)
            UpdateActionDigitalState(slot, Keyboard, Gamepad);
    }

    private void UpdateActionDigitalState(int slot) => UpdateActionDigitalState(slot, Keyboard, Gamepad);

    private void UpdateActionDigitalState(int slot, KeyboardState keyboard, GamepadState gamepad)
    {
        var count = _bindingCounts[slot];
        var baseIndex = slot * _bindingStride;
        var isDown = false;
        var bindingPressed = false;
        for (var i = 0; i < count; i++)
        {
            ref readonly var binding = ref _bindings[baseIndex + i];
            if (IsBindingDown(in binding, keyboard, gamepad))
                isDown = true;
            if (WasBindingPressed(in binding, keyboard, gamepad))
                bindingPressed = true;
            if (isDown && bindingPressed)
                break;
        }

        var wasDown = _actionDown[slot];
        _actionDown[slot] = isDown;
        if (!wasDown && (isDown || bindingPressed))
            _actionPressed[slot] = true;
        if (!isDown && wasDown)
            _actionReleased[slot] = true;
    }

    private bool IsBindingDown(in InputBinding binding, KeyboardState keyboard, GamepadState gamepad)
    {
        switch (binding.Kind)
        {
            case InputBindingKind.Key:
                return keyboard.IsDown((KeyCode)binding.Code);
            case InputBindingKind.MouseButton:
                return (uint)binding.Code < MouseButtonCount && (_mouseDownMask & (1 << binding.Code)) != 0;
            case InputBindingKind.GamepadButton:
                return gamepad.IsDown((GamepadButton)binding.Code);
            case InputBindingKind.GamepadAxis:
                var value = gamepad.GetAxis((GamepadAxis)binding.Code);
                if (binding.Inverted)
                    value = -value;
                return binding.AxisDirection switch
                {
                    > 0 => value >= binding.Threshold,
                    < 0 => value <= -binding.Threshold,
                    _ => MathF.Abs(value) >= binding.Threshold
                };
            default:
                return false;
        }
    }

    private bool WasBindingPressed(in InputBinding binding, KeyboardState keyboard, GamepadState gamepad)
    {
        switch (binding.Kind)
        {
            case InputBindingKind.Key:
                return keyboard.WasPressed((KeyCode)binding.Code);
            case InputBindingKind.MouseButton:
                return (uint)binding.Code < MouseButtonCount && (_mousePressedMask & (1 << binding.Code)) != 0;
            case InputBindingKind.GamepadButton:
                return gamepad.WasPressed((GamepadButton)binding.Code);
            default:
                return false;
        }
    }

    private float ReadBindingAxis(in InputBinding binding, KeyboardState keyboard, GamepadState gamepad)
    {
        switch (binding.Kind)
        {
            case InputBindingKind.Key:
                return keyboard.IsDown((KeyCode)binding.Code) ? 1f : 0f;
            case InputBindingKind.MouseButton:
                return (uint)binding.Code < MouseButtonCount && (_mouseDownMask & (1 << binding.Code)) != 0 ? 1f : 0f;
            case InputBindingKind.GamepadButton:
                return gamepad.IsDown((GamepadButton)binding.Code) ? 1f : 0f;
            case InputBindingKind.GamepadAxis:
                var value = gamepad.GetAxis((GamepadAxis)binding.Code);
                if (binding.Inverted)
                    value = -value;
                return binding.AxisDirection switch
                {
                    > 0 => Math.Clamp(value, 0f, 1f),
                    < 0 => Math.Clamp(-value, 0f, 1f),
                    _ => Math.Clamp(value, -1f, 1f)
                };
            default:
                return 0f;
        }
    }

    private void CopyDefaultsToActive(int slot)
    {
        var defaultCount = _defaultBindingCounts[slot];
        EnsureCapacity(ref _bindings, _bindingCounts, ref _bindingStride, slot, defaultCount);
        var activeBase = slot * _bindingStride;
        var defaultBase = slot * _defaultStride;
        Array.Clear(_bindings, activeBase, _bindingCounts[slot]);
        Array.Copy(_defaultBindings, defaultBase, _bindings, activeBase, defaultCount);
        _bindingCounts[slot] = defaultCount;
    }

    private void AppendBinding(ref InputBinding[] storage, int[] counts, ref int stride, int slot, InputBinding binding)
    {
        var count = counts[slot];
        var baseIndex = slot * stride;
        for (var i = 0; i < count; i++)
        {
            if (storage[baseIndex + i] == binding)
                return;
        }

        EnsureCapacity(ref storage, counts, ref stride, slot, count + 1);
        storage[slot * stride + count] = binding;
        counts[slot] = count + 1;
    }

    private void EnsureCapacity(ref InputBinding[] storage, int[] counts, ref int stride, int slot, int requiredCount)
    {
        if (requiredCount <= stride)
            return;

        var newStride = stride;
        while (newStride < requiredCount)
            newStride *= 2;

        var grown = new InputBinding[_actionCount * newStride];
        for (var i = 0; i < _actionCount; i++)
        {
            var count = counts[i];
            if (count > 0)
                Array.Copy(storage, i * stride, grown, i * newStride, count);
        }
        storage = grown;
        stride = newStride;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetSlot(TAction action)
    {
        if (_valueToSlot is not null && TryGetNonNegativeInt64(action, _actionTypeCode, out var index) &&
            (ulong)index < (ulong)_valueToSlot.Length)
        {
            var slot = _valueToSlot[(int)index];
            if (slot >= 0)
                return slot;
        }

        if (_sparseSlots is not null && _sparseSlots.TryGetValue(action, out var sparseSlot))
            return sparseSlot;

        throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown action enum value.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetNonNegativeInt64(TAction value, TypeCode typeCode, out long result)
    {
        switch (typeCode)
        {
            case TypeCode.Byte:
                result = Unsafe.As<TAction, byte>(ref Unsafe.AsRef(in value));
                return true;
            case TypeCode.SByte:
                var sb = Unsafe.As<TAction, sbyte>(ref Unsafe.AsRef(in value));
                result = sb;
                return sb >= 0;
            case TypeCode.UInt16:
                result = Unsafe.As<TAction, ushort>(ref Unsafe.AsRef(in value));
                return true;
            case TypeCode.Int16:
                var s = Unsafe.As<TAction, short>(ref Unsafe.AsRef(in value));
                result = s;
                return s >= 0;
            case TypeCode.UInt32:
                result = Unsafe.As<TAction, uint>(ref Unsafe.AsRef(in value));
                return true;
            case TypeCode.Int32:
                var i = Unsafe.As<TAction, int>(ref Unsafe.AsRef(in value));
                result = i;
                return i >= 0;
            case TypeCode.UInt64:
                var u = Unsafe.As<TAction, ulong>(ref Unsafe.AsRef(in value));
                result = unchecked((long)u);
                return u <= long.MaxValue;
            case TypeCode.Int64:
                var l = Unsafe.As<TAction, long>(ref Unsafe.AsRef(in value));
                result = l;
                return l >= 0;
            default:
                result = 0;
                return false;
        }
    }
}
