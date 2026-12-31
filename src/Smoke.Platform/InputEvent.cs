namespace Smoke.Platform;

public enum InputEventKind
{
    MousePosition,
    MouseButton,
    MouseWheel,
    Key,
    Text,
    Focus,
    MouseDelta,
    GamepadConnected,
    GamepadButton,
    GamepadAxis
}

[Flags]
public enum ModifierKeys { None = 0, Shift = 1, Control = 2, Alt = 4, Super = 8 }

/// <summary>A window input event in window pixel coordinates, or a normalized gamepad event.</summary>
/// <remarks>
/// <see cref="Code"/> holds a portable virtual-key code (<see cref="KeyCode"/>) for keys on every platform (letters
/// and digits use their uppercase ASCII values, Escape is 0x1B), a button index for mouse buttons (0 left, 1 right,
/// 2 middle, 3 and 4 extra), a UTF-16 code unit for text, or a <see cref="GamepadButton"/> / <see cref="GamepadAxis"/>
/// value for gamepad events. A focus event is down when focus is gained. A position of <see cref="float.MinValue"/>
/// marks the pointer leaving the window. Window adapters include the pointer position in <see cref="X"/> and
/// <see cref="Y"/> on button events. For <see cref="InputEventKind.GamepadAxis"/>, <see cref="X"/> holds the normalized
/// axis value (<c>[-1, 1]</c> for sticks, <c>[0, 1]</c> for triggers).
/// </remarks>
public readonly record struct InputEvent(
    InputEventKind Kind,
    int Code = 0,
    float X = 0,
    float Y = 0,
    bool IsDown = false,
    ModifierKeys Modifiers = ModifierKeys.None,
    bool IsRepeat = false)
{
    /// <summary>The key. Meaningful only when <see cref="Kind"/> is <see cref="InputEventKind.Key"/>.</summary>
    public KeyCode Key => (KeyCode)Code;
    /// <summary>The button. Meaningful only for <see cref="InputEventKind.GamepadButton"/> events.</summary>
    public GamepadButton GamepadButton => (GamepadButton)Code;
    /// <summary>The axis. Meaningful only for <see cref="InputEventKind.GamepadAxis"/> events.</summary>
    public GamepadAxis GamepadAxis => (GamepadAxis)Code;
    /// <summary>The normalized axis value. Meaningful only for <see cref="InputEventKind.GamepadAxis"/> events.</summary>
    public float AxisValue => X;
    /// <summary>Whether this is an Escape key press, including repeats.</summary>
    public bool IsEscapePressed => Kind == InputEventKind.Key && Code == (int)KeyCode.Escape && IsDown;

    /// <summary>Creates a gamepad connection event. <see cref="IsDown"/> tells whether it connected.</summary>
    public static InputEvent FromGamepadConnected(bool connected, int controllerIndex = 0) =>
        new(InputEventKind.GamepadConnected, Code: controllerIndex, IsDown: connected);

    /// <summary>Creates a gamepad button event.</summary>
    public static InputEvent FromGamepadButton(GamepadButton button, bool isDown) =>
        new(InputEventKind.GamepadButton, Code: (int)button, IsDown: isDown);

    /// <summary>Creates a gamepad axis event from a value in [-1, 1] for sticks or [0, 1] for triggers.</summary>
    public static InputEvent FromGamepadAxis(GamepadAxis axis, float value) =>
        new(InputEventKind.GamepadAxis, Code: (int)axis, X: value);

    /// <summary>Converts pointer movement, the right button, the wheel and loss of focus. Returns null for other events, including the left button.</summary>
    public PointerInput? ToPointerInput() => Kind switch
    {
        InputEventKind.MousePosition => new PointerInput(PointerInputKind.Position, X, Y),
        InputEventKind.MouseButton when Code == 1 => new PointerInput(PointerInputKind.SecondaryButton, IsDown: IsDown),
        InputEventKind.MouseWheel => new PointerInput(PointerInputKind.Wheel, X, Y),
        InputEventKind.Focus when !IsDown => new PointerInput(PointerInputKind.FocusLost),
        _ => null
    };
}

/// <summary>The application-facing operations of a runtime window.</summary>
public interface IApplicationWindow
{
    void SetTitle(string title);
    void SetCursorMode(CursorMode mode) { }
    void SetGamepadVibration(float leftMotor, float rightMotor) { }
    void Resize(int width, int height);
    void Close();
    (int Width, int Height) GetWindowSize();
    (uint Width, uint Height) GetDrawableSize();
}
