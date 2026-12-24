using System.Numerics;

namespace Smoke.Platform;

/// <summary>Portable mouse button indices aligned with <see cref="InputEventKind.MouseButton"/>.</summary>
public enum MouseButton : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
    Extra1 = 3,
    Extra2 = 4
}

/// <summary>Portable gamepad buttons in standard Xbox-layout naming.</summary>
public enum GamepadButton : byte
{
    A = 0,
    B = 1,
    X = 2,
    Y = 3,
    DPadUp = 4,
    DPadDown = 5,
    DPadLeft = 6,
    DPadRight = 7,
    LeftShoulder = 8,
    RightShoulder = 9,
    LeftThumb = 10,
    RightThumb = 11,
    Start = 12,
    Back = 13
}

/// <summary>
/// Portable gamepad analog axes.
/// Sticks use Cartesian Y-up convention (<c>LeftX</c>/<c>RightX</c> in <c>[-1, 1]</c> with <c>+1</c> right,
/// <c>LeftY</c>/<c>RightY</c> in <c>[-1, 1]</c> with <c>+1</c> up and <c>-1</c> down); triggers use <c>[0, 1]</c>.
/// </summary>
public enum GamepadAxis : byte
{
    LeftX = 0,
    LeftY = 1,
    RightX = 2,
    RightY = 3,
    LeftTrigger = 4,
    RightTrigger = 5
}

/// <summary>Radial stick deadzone, trigger threshold, and outer saturation settings for <see cref="GamepadState"/>.</summary>
public readonly record struct GamepadDeadzone(
    float LeftStickDeadzone = GamepadDeadzone.DefaultStickDeadzone,
    float RightStickDeadzone = GamepadDeadzone.DefaultStickDeadzone,
    float TriggerThreshold = GamepadDeadzone.DefaultTriggerThreshold,
    float OuterSaturation = GamepadDeadzone.DefaultOuterSaturation)
{
    public const float DefaultStickDeadzone = 0.15f;
    public const float DefaultTriggerThreshold = 0.12f;
    public const float DefaultOuterSaturation = 1.0f;

    public static GamepadDeadzone Default { get; } = new(
        DefaultStickDeadzone,
        DefaultStickDeadzone,
        DefaultTriggerThreshold,
        DefaultOuterSaturation);

    public void Validate()
    {
        ValidateInner(LeftStickDeadzone, nameof(LeftStickDeadzone));
        ValidateInner(RightStickDeadzone, nameof(RightStickDeadzone));
        ValidateInner(TriggerThreshold, nameof(TriggerThreshold));
        var maxInner = MathF.Max(LeftStickDeadzone, MathF.Max(RightStickDeadzone, TriggerThreshold));
        if (!float.IsFinite(OuterSaturation) || OuterSaturation > 1f || OuterSaturation <= maxInner)
            throw new ArgumentOutOfRangeException(nameof(OuterSaturation),
                $"OuterSaturation must be finite, > {maxInner}, and <= 1.0.");
    }

    /// <summary>
    /// Applies a circular radial deadzone and outer saturation ring, rescaling magnitude linearly to <c>[0, 1]</c>
    /// while preserving stick angle.
    /// </summary>
    public static Vector2 ApplyRadial(Vector2 raw, float innerDeadzone, float outerSaturation = 1f)
    {
        var x = float.IsFinite(raw.X) ? raw.X : 0f;
        var y = float.IsFinite(raw.Y) ? raw.Y : 0f;
        var sanitized = new Vector2(x, y);
        var radius = sanitized.Length();
        if (radius <= innerDeadzone || radius <= 0f)
            return Vector2.Zero;
        if (outerSaturation <= innerDeadzone)
            return sanitized / radius;
        var normalized = Math.Clamp((radius - innerDeadzone) / (outerSaturation - innerDeadzone), 0f, 1f);
        return (sanitized / radius) * normalized;
    }

    /// <summary>Applies a lower threshold and outer saturation to a trigger in <c>[0, 1]</c>.</summary>
    public static float ApplyTrigger(float raw, float threshold, float outerSaturation = 1f)
    {
        if (!float.IsFinite(raw))
            return 0f;
        var clamped = Math.Clamp(raw, 0f, 1f);
        if (clamped <= threshold)
            return 0f;
        if (outerSaturation <= threshold)
            return 1f;
        return Math.Clamp((clamped - threshold) / (outerSaturation - threshold), 0f, 1f);
    }

    private static void ValidateInner(float value, string paramName)
    {
        if (!float.IsFinite(value) || value < 0f || value > 0.95f)
            throw new ArgumentOutOfRangeException(paramName, $"{paramName} must be finite and within [0, 0.95].");
    }
}

/// <summary>Allocation-free raw snapshot produced by native gamepad backends.</summary>
public readonly record struct GamepadRawSnapshot(
    bool IsConnected,
    uint ButtonMask,
    float LeftX,
    float LeftY,
    float RightX,
    float RightY,
    float LeftTrigger,
    float RightTrigger)
{
    public static GamepadRawSnapshot Disconnected => default;

    public bool IsButtonDown(GamepadButton button) =>
        (uint)button < GamepadState.ButtonCount && (ButtonMask & (1u << (int)button)) != 0;

    public float GetAxis(GamepadAxis axis) => axis switch
    {
        GamepadAxis.LeftX => LeftX,
        GamepadAxis.LeftY => LeftY,
        GamepadAxis.RightX => RightX,
        GamepadAxis.RightY => RightY,
        GamepadAxis.LeftTrigger => LeftTrigger,
        GamepadAxis.RightTrigger => RightTrigger,
        _ => 0f
    };
}

/// <summary>Platform gamepad polling and vibration backend.</summary>
public interface IGamepadBackend : IDisposable
{
    GamepadRawSnapshot Poll();
    void SetVibration(float leftMotor, float rightMotor) { }
}

/// <summary>
/// Allocation-free gamepad state tracker with button edges, deadzoned radial sticks, trigger thresholds,
/// connection tracking, and focus-loss reset.
/// </summary>
public sealed class GamepadState
{
    public const int ButtonCount = 14;
    public const int AxisCount = 6;
    private const uint ValidButtonMask = (1u << ButtonCount) - 1u;

    private uint _downMask;
    private uint _pressedMask;
    private uint _releasedMask;
    private float _rawLeftX;
    private float _rawLeftY;
    private float _rawRightX;
    private float _rawRightY;
    private float _rawLeftTrigger;
    private float _rawRightTrigger;
    private Vector2 _leftStick;
    private Vector2 _rightStick;
    private float _leftTrigger;
    private float _rightTrigger;
    private GamepadDeadzone _deadzone = GamepadDeadzone.Default;

    public bool IsConnected { get; private set; }

    public GamepadDeadzone Deadzone
    {
        get => _deadzone;
        set
        {
            value.Validate();
            _deadzone = value;
            RecomputeProcessedAxes();
        }
    }

    public Vector2 LeftStick => _leftStick;
    public Vector2 RightStick => _rightStick;
    public float LeftTrigger => _leftTrigger;
    public float RightTrigger => _rightTrigger;

    public bool IsDown(GamepadButton button) =>
        (uint)button < ButtonCount && (_downMask & (1u << (int)button)) != 0;

    public bool WasPressed(GamepadButton button) =>
        (uint)button < ButtonCount && (_pressedMask & (1u << (int)button)) != 0;

    public bool WasReleased(GamepadButton button) =>
        (uint)button < ButtonCount && (_releasedMask & (1u << (int)button)) != 0;

    public float GetAxis(GamepadAxis axis) => axis switch
    {
        GamepadAxis.LeftX => _leftStick.X,
        GamepadAxis.LeftY => _leftStick.Y,
        GamepadAxis.RightX => _rightStick.X,
        GamepadAxis.RightY => _rightStick.Y,
        GamepadAxis.LeftTrigger => _leftTrigger,
        GamepadAxis.RightTrigger => _rightTrigger,
        _ => 0f
    };

    public float GetRawAxis(GamepadAxis axis) => axis switch
    {
        GamepadAxis.LeftX => _rawLeftX,
        GamepadAxis.LeftY => _rawLeftY,
        GamepadAxis.RightX => _rawRightX,
        GamepadAxis.RightY => _rawRightY,
        GamepadAxis.LeftTrigger => _rawLeftTrigger,
        GamepadAxis.RightTrigger => _rawRightTrigger,
        _ => 0f
    };

    public void Process(in InputEvent input)
    {
        switch (input.Kind)
        {
            case InputEventKind.Focus when !input.IsDown:
                Clear();
                break;
            case InputEventKind.GamepadConnected:
                IsConnected = input.IsDown;
                if (!input.IsDown)
                    Clear();
                break;
            case InputEventKind.GamepadButton:
                if ((uint)input.Code >= ButtonCount)
                    return;
                IsConnected = true;
                var bit = 1u << input.Code;
                var wasDown = (_downMask & bit) != 0;
                if (input.IsDown && input.IsRepeat && !wasDown)
                    return;
                if (input.IsDown)
                {
                    _downMask |= bit;
                    if (!wasDown && !input.IsRepeat)
                        _pressedMask |= bit;
                }
                else
                {
                    _downMask &= ~bit;
                    if (wasDown)
                        _releasedMask |= bit;
                }
                break;
            case InputEventKind.GamepadAxis:
                if ((uint)input.Code >= AxisCount)
                    return;
                IsConnected = true;
                var raw = float.IsFinite(input.X) ? input.X : 0f;
                switch ((GamepadAxis)input.Code)
                {
                    case GamepadAxis.LeftX: _rawLeftX = Math.Clamp(raw, -1f, 1f); break;
                    case GamepadAxis.LeftY: _rawLeftY = Math.Clamp(raw, -1f, 1f); break;
                    case GamepadAxis.RightX: _rawRightX = Math.Clamp(raw, -1f, 1f); break;
                    case GamepadAxis.RightY: _rawRightY = Math.Clamp(raw, -1f, 1f); break;
                    case GamepadAxis.LeftTrigger: _rawLeftTrigger = Math.Clamp(raw, 0f, 1f); break;
                    case GamepadAxis.RightTrigger: _rawRightTrigger = Math.Clamp(raw, 0f, 1f); break;
                }
                RecomputeProcessedAxes();
                break;
        }
    }

    public void ApplySnapshot(in GamepadRawSnapshot snapshot)
    {
        if (!snapshot.IsConnected)
        {
            IsConnected = false;
            Clear();
            return;
        }

        IsConnected = true;
        var prev = _downMask;
        var next = snapshot.ButtonMask & ValidButtonMask;
        _downMask = next;
        _pressedMask |= next & ~prev;
        _releasedMask |= prev & ~next;

        _rawLeftX = ClampFinite(snapshot.LeftX, -1f, 1f);
        _rawLeftY = ClampFinite(snapshot.LeftY, -1f, 1f);
        _rawRightX = ClampFinite(snapshot.RightX, -1f, 1f);
        _rawRightY = ClampFinite(snapshot.RightY, -1f, 1f);
        _rawLeftTrigger = ClampFinite(snapshot.LeftTrigger, 0f, 1f);
        _rawRightTrigger = ClampFinite(snapshot.RightTrigger, 0f, 1f);
        RecomputeProcessedAxes();
    }

    /// <summary>Emits portable <see cref="InputEvent"/> transitions between two raw snapshots without allocating.</summary>
    public static void EmitDiff(in GamepadRawSnapshot previous, in GamepadRawSnapshot current, Action<InputEvent> dispatch)
    {
        ArgumentNullException.ThrowIfNull(dispatch);

        if (current.IsConnected != previous.IsConnected)
            dispatch(InputEvent.FromGamepadConnected(current.IsConnected));
        if (!current.IsConnected)
            return;

        var prevMask = previous.IsConnected ? previous.ButtonMask & ValidButtonMask : 0u;
        var nextMask = current.ButtonMask & ValidButtonMask;
        var changedButtons = prevMask ^ nextMask;
        if (changedButtons != 0)
        {
            for (var index = 0; index < ButtonCount; index++)
            {
                var bit = 1u << index;
                if ((changedButtons & bit) != 0)
                    dispatch(InputEvent.FromGamepadButton((GamepadButton)index, (nextMask & bit) != 0));
            }
        }

        for (var axisIndex = 0; axisIndex < AxisCount; axisIndex++)
        {
            var axis = (GamepadAxis)axisIndex;
            var prevValue = previous.IsConnected ? previous.GetAxis(axis) : 0f;
            var currValue = current.GetAxis(axis);
            if (MathF.Abs(currValue - prevValue) > 1e-5f || (currValue == 0f && prevValue != 0f))
                dispatch(InputEvent.FromGamepadAxis(axis, currValue));
        }
    }

    /// <summary>Clears per-frame edge flags after the application consumes them.</summary>
    public void EndFrame()
    {
        _pressedMask = 0;
        _releasedMask = 0;
    }

    /// <summary>Clears held buttons, edges, and axes (e.g., on focus loss) while preserving connection state.</summary>
    public void Clear()
    {
        _downMask = 0;
        _pressedMask = 0;
        _releasedMask = 0;
        _rawLeftX = 0f;
        _rawLeftY = 0f;
        _rawRightX = 0f;
        _rawRightY = 0f;
        _rawLeftTrigger = 0f;
        _rawRightTrigger = 0f;
        _leftStick = Vector2.Zero;
        _rightStick = Vector2.Zero;
        _leftTrigger = 0f;
        _rightTrigger = 0f;
    }

    private void RecomputeProcessedAxes()
    {
        _leftStick = GamepadDeadzone.ApplyRadial(new Vector2(_rawLeftX, _rawLeftY),
            _deadzone.LeftStickDeadzone, _deadzone.OuterSaturation);
        _rightStick = GamepadDeadzone.ApplyRadial(new Vector2(_rawRightX, _rawRightY),
            _deadzone.RightStickDeadzone, _deadzone.OuterSaturation);
        _leftTrigger = GamepadDeadzone.ApplyTrigger(_rawLeftTrigger,
            _deadzone.TriggerThreshold, _deadzone.OuterSaturation);
        _rightTrigger = GamepadDeadzone.ApplyTrigger(_rawRightTrigger,
            _deadzone.TriggerThreshold, _deadzone.OuterSaturation);
    }

    private static float ClampFinite(float value, float min, float max) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : 0f;
}
