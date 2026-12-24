using System.Globalization;

namespace Smoke.Platform;

public enum InputDeviceKind : byte
{
    KeyboardMouse = 0,
    Gamepad = 1
}

public enum InputBindingKind : byte
{
    None = 0,
    Key = 1,
    MouseButton = 2,
    GamepadButton = 3,
    GamepadAxis = 4
}

/// <summary>A single keyboard, mouse, or gamepad binding for an <see cref="InputActionMap{TAction}"/> action.</summary>
public readonly record struct InputBinding
{
    public const float DefaultAxisThreshold = 0.5f;

    private InputBinding(InputBindingKind kind, int code, sbyte axisDirection, bool inverted, float threshold)
    {
        Kind = kind;
        Code = code;
        AxisDirection = axisDirection;
        Inverted = inverted;
        Threshold = threshold;
    }

    public InputBindingKind Kind { get; }
    public int Code { get; }
    public sbyte AxisDirection { get; }
    public bool Inverted { get; }
    public float Threshold { get; }

    public static InputBinding None => default;
    public InputDeviceKind DeviceKind => Kind switch
    {
        InputBindingKind.GamepadButton or InputBindingKind.GamepadAxis => InputDeviceKind.Gamepad,
        _ => InputDeviceKind.KeyboardMouse
    };
    public KeyCode Key => Kind == InputBindingKind.Key ? (KeyCode)Code : KeyCode.None;
    public MouseButton MouseButton => Kind == InputBindingKind.MouseButton ? (MouseButton)Code : MouseButton.Left;
    public GamepadButton GamepadButton => Kind == InputBindingKind.GamepadButton ? (GamepadButton)Code : GamepadButton.A;
    public GamepadAxis GamepadAxis => Kind == InputBindingKind.GamepadAxis ? (GamepadAxis)Code : GamepadAxis.LeftX;

    public static InputBinding FromKey(KeyCode key) =>
        key == KeyCode.None ? None : new(InputBindingKind.Key, (int)key, 0, false, DefaultAxisThreshold);

    public static InputBinding FromMouseButton(MouseButton button) =>
        new(InputBindingKind.MouseButton, (int)button, 0, false, DefaultAxisThreshold);

    public static InputBinding FromGamepadButton(GamepadButton button) =>
        new(InputBindingKind.GamepadButton, (int)button, 0, false, DefaultAxisThreshold);

    public static InputBinding FromGamepadAxisPositive(GamepadAxis axis, float threshold = DefaultAxisThreshold, bool inverted = false) =>
        new(InputBindingKind.GamepadAxis, (int)axis, 1, inverted, ClampThreshold(threshold));

    public static InputBinding FromGamepadAxisNegative(GamepadAxis axis, float threshold = DefaultAxisThreshold, bool inverted = false) =>
        new(InputBindingKind.GamepadAxis, (int)axis, -1, inverted, ClampThreshold(threshold));

    public static InputBinding FromGamepadAxis(GamepadAxis axis, bool inverted = false, float threshold = DefaultAxisThreshold) =>
        new(InputBindingKind.GamepadAxis, (int)axis, 0, inverted, ClampThreshold(threshold));

    private static float ClampThreshold(float threshold) =>
        float.IsFinite(threshold) ? Math.Clamp(threshold, 0.01f, 1f) : DefaultAxisThreshold;

    /// <summary>Formats this binding as a concise uppercase display label for runtime HUD and menu fonts without reflection.</summary>
    public string FormatDisplayLabel() => Kind switch
    {
        InputBindingKind.None => "NONE",
        InputBindingKind.Key => FormatKeyLabel((KeyCode)Code, Code),
        InputBindingKind.MouseButton => FormatMouseButtonLabel((MouseButton)Code),
        InputBindingKind.GamepadButton => FormatGamepadButtonLabel((GamepadButton)Code),
        InputBindingKind.GamepadAxis => FormatGamepadAxisLabel((GamepadAxis)Code, AxisDirection),
        _ => "NONE"
    };

    /// <summary>Captures a new binding from a press or axis deflection event, ignoring Escape, repeats, releases, focus, and pointer motion.</summary>
    public static bool TryCaptureFromEvent(in InputEvent input, out InputBinding binding, float axisCaptureThreshold = 0.65f)
    {
        var threshold = float.IsFinite(axisCaptureThreshold) ? Math.Clamp(axisCaptureThreshold, 0.1f, 1f) : 0.65f;
        switch (input.Kind)
        {
            case InputEventKind.Key when input.IsDown && !input.IsRepeat && (uint)input.Code is > 0 and < 256 &&
                input.Key != KeyCode.None && input.Key != KeyCode.Escape:
                binding = FromKey(input.Key);
                return true;
            case InputEventKind.MouseButton when input.IsDown && !input.IsRepeat && (uint)input.Code < 5:
                binding = FromMouseButton((MouseButton)input.Code);
                return true;
            case InputEventKind.GamepadButton when input.IsDown && !input.IsRepeat && (uint)input.Code < GamepadState.ButtonCount:
                binding = FromGamepadButton(input.GamepadButton);
                return true;
            case InputEventKind.GamepadAxis when (uint)input.Code < GamepadState.AxisCount && float.IsFinite(input.X):
                var axis = input.GamepadAxis;
                if (axis is GamepadAxis.LeftTrigger or GamepadAxis.RightTrigger)
                {
                    if (input.X >= threshold)
                    {
                        binding = FromGamepadAxisPositive(axis);
                        return true;
                    }
                    break;
                }
                if (input.X >= threshold)
                {
                    binding = FromGamepadAxisPositive(axis);
                    return true;
                }
                if (input.X <= -threshold)
                {
                    binding = FromGamepadAxisNegative(axis);
                    return true;
                }
                break;
        }

        binding = default;
        return false;
    }

    /// <summary>Formats this binding into a reflection-free, AOT-safe token string.</summary>
    public string ToToken()
    {
        switch (Kind)
        {
            case InputBindingKind.None:
                return "none";
            case InputBindingKind.Key:
                return KeyCodeToName((KeyCode)Code) is { } keyName
                    ? $"key:{keyName}"
                    : string.Create(CultureInfo.InvariantCulture, $"key:0x{Code:X2}");
            case InputBindingKind.MouseButton:
                return $"mouse:{MouseButtonToName((MouseButton)Code)}";
            case InputBindingKind.GamepadButton:
                return $"gamepad_button:{GamepadButtonToName((GamepadButton)Code)}";
            case InputBindingKind.GamepadAxis:
                var axisName = GamepadAxisToName((GamepadAxis)Code);
                var direction = AxisDirection switch
                {
                    > 0 when Inverted => ":+inv",
                    < 0 when Inverted => ":-inv",
                    > 0 => ":+",
                    < 0 => ":-",
                    _ when Inverted => ":inv",
                    _ => ""
                };
                return MathF.Abs(Threshold - DefaultAxisThreshold) > 1e-4f
                    ? string.Create(CultureInfo.InvariantCulture, $"gamepad_axis:{axisName}{direction}@{Threshold:0.###}")
                    : $"gamepad_axis:{axisName}{direction}";
            default:
                return "none";
        }
    }

    /// <summary>Parses a binding token without runtime reflection or enum metadata.</summary>
    public static bool TryParseToken(ReadOnlySpan<char> token, out InputBinding binding)
    {
        binding = default;
        token = token.Trim();
        if (token.IsEmpty)
            return false;
        if (token.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            binding = None;
            return true;
        }

        var colon = token.IndexOf(':');
        if (colon <= 0)
            return false;

        var prefix = token[..colon];
        var payload = token[(colon + 1)..];
        if (prefix.Equals("key", StringComparison.OrdinalIgnoreCase))
        {
            if (TryParseKeyCode(payload, out var key) && key != KeyCode.None)
            {
                binding = FromKey(key);
                return true;
            }
            return false;
        }
        if (prefix.Equals("mouse", StringComparison.OrdinalIgnoreCase))
        {
            if (TryParseMouseButton(payload, out var button))
            {
                binding = FromMouseButton(button);
                return true;
            }
            return false;
        }
        if (prefix.Equals("gamepad_button", StringComparison.OrdinalIgnoreCase))
        {
            if (TryParseGamepadButton(payload, out var button))
            {
                binding = FromGamepadButton(button);
                return true;
            }
            return false;
        }
        if (prefix.Equals("gamepad_axis", StringComparison.OrdinalIgnoreCase))
        {
            var threshold = DefaultAxisThreshold;
            var atIndex = payload.IndexOf('@');
            if (atIndex >= 0)
            {
                if (!float.TryParse(payload[(atIndex + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out threshold) ||
                    !float.IsFinite(threshold) || threshold < 0.01f || threshold > 1f)
                    return false;
                payload = payload[..atIndex];
            }

            sbyte direction = 0;
            var inverted = false;
            var modColon = payload.IndexOf(':');
            if (modColon >= 0)
            {
                var modifier = payload[(modColon + 1)..];
                payload = payload[..modColon];
                if (modifier.Equals("+", StringComparison.Ordinal))
                    direction = 1;
                else if (modifier.Equals("-", StringComparison.Ordinal))
                    direction = -1;
                else if (modifier.Equals("inv", StringComparison.OrdinalIgnoreCase))
                    inverted = true;
                else if (modifier.Equals("+inv", StringComparison.OrdinalIgnoreCase))
                {
                    direction = 1;
                    inverted = true;
                }
                else if (modifier.Equals("-inv", StringComparison.OrdinalIgnoreCase))
                {
                    direction = -1;
                    inverted = true;
                }
                else
                    return false;
            }

            if (!TryParseGamepadAxis(payload, out var axis))
                return false;

            binding = direction switch
            {
                > 0 => FromGamepadAxisPositive(axis, threshold, inverted),
                < 0 => FromGamepadAxisNegative(axis, threshold, inverted),
                _ => FromGamepadAxis(axis, inverted, threshold)
            };
            return true;
        }

        return false;
    }

    public static bool TryParseGamepadButton(ReadOnlySpan<char> name, out GamepadButton button)
    {
        name = name.Trim();
        if (name.Equals("a", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.A; return true; }
        if (name.Equals("b", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.B; return true; }
        if (name.Equals("x", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.X; return true; }
        if (name.Equals("y", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.Y; return true; }
        if (name.Equals("dpadup", StringComparison.OrdinalIgnoreCase) || name.Equals("dpad_up", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.DPadUp; return true; }
        if (name.Equals("dpaddown", StringComparison.OrdinalIgnoreCase) || name.Equals("dpad_down", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.DPadDown; return true; }
        if (name.Equals("dpadleft", StringComparison.OrdinalIgnoreCase) || name.Equals("dpad_left", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.DPadLeft; return true; }
        if (name.Equals("dpadright", StringComparison.OrdinalIgnoreCase) || name.Equals("dpad_right", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.DPadRight; return true; }
        if (name.Equals("leftshoulder", StringComparison.OrdinalIgnoreCase) || name.Equals("left_shoulder", StringComparison.OrdinalIgnoreCase) || name.Equals("lb", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.LeftShoulder; return true; }
        if (name.Equals("rightshoulder", StringComparison.OrdinalIgnoreCase) || name.Equals("right_shoulder", StringComparison.OrdinalIgnoreCase) || name.Equals("rb", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.RightShoulder; return true; }
        if (name.Equals("leftthumb", StringComparison.OrdinalIgnoreCase) || name.Equals("left_thumb", StringComparison.OrdinalIgnoreCase) || name.Equals("ls", StringComparison.OrdinalIgnoreCase) || name.Equals("l3", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.LeftThumb; return true; }
        if (name.Equals("rightthumb", StringComparison.OrdinalIgnoreCase) || name.Equals("right_thumb", StringComparison.OrdinalIgnoreCase) || name.Equals("rs", StringComparison.OrdinalIgnoreCase) || name.Equals("r3", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.RightThumb; return true; }
        if (name.Equals("start", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.Start; return true; }
        if (name.Equals("back", StringComparison.OrdinalIgnoreCase)) { button = GamepadButton.Back; return true; }
        button = default;
        return false;
    }

    public static bool TryParseGamepadAxis(ReadOnlySpan<char> name, out GamepadAxis axis)
    {
        name = name.Trim();
        if (name.Equals("leftx", StringComparison.OrdinalIgnoreCase) || name.Equals("left_x", StringComparison.OrdinalIgnoreCase)) { axis = GamepadAxis.LeftX; return true; }
        if (name.Equals("lefty", StringComparison.OrdinalIgnoreCase) || name.Equals("left_y", StringComparison.OrdinalIgnoreCase)) { axis = GamepadAxis.LeftY; return true; }
        if (name.Equals("rightx", StringComparison.OrdinalIgnoreCase) || name.Equals("right_x", StringComparison.OrdinalIgnoreCase)) { axis = GamepadAxis.RightX; return true; }
        if (name.Equals("righty", StringComparison.OrdinalIgnoreCase) || name.Equals("right_y", StringComparison.OrdinalIgnoreCase)) { axis = GamepadAxis.RightY; return true; }
        if (name.Equals("lefttrigger", StringComparison.OrdinalIgnoreCase) || name.Equals("left_trigger", StringComparison.OrdinalIgnoreCase) || name.Equals("lt", StringComparison.OrdinalIgnoreCase)) { axis = GamepadAxis.LeftTrigger; return true; }
        if (name.Equals("righttrigger", StringComparison.OrdinalIgnoreCase) || name.Equals("right_trigger", StringComparison.OrdinalIgnoreCase) || name.Equals("rt", StringComparison.OrdinalIgnoreCase)) { axis = GamepadAxis.RightTrigger; return true; }
        axis = default;
        return false;
    }

    private static string FormatMouseButtonLabel(MouseButton button) => button switch
    {
        MouseButton.Left => "LMB",
        MouseButton.Right => "RMB",
        MouseButton.Middle => "MMB",
        MouseButton.Extra1 => "MB4",
        MouseButton.Extra2 => "MB5",
        _ => "MOUSE"
    };

    private static string FormatGamepadButtonLabel(GamepadButton button) => button switch
    {
        GamepadButton.A => "A",
        GamepadButton.B => "B",
        GamepadButton.X => "X",
        GamepadButton.Y => "Y",
        GamepadButton.DPadUp => "DPAD UP",
        GamepadButton.DPadDown => "DPAD DOWN",
        GamepadButton.DPadLeft => "DPAD LEFT",
        GamepadButton.DPadRight => "DPAD RIGHT",
        GamepadButton.LeftShoulder => "LB",
        GamepadButton.RightShoulder => "RB",
        GamepadButton.LeftThumb => "LS",
        GamepadButton.RightThumb => "RS",
        GamepadButton.Start => "START",
        GamepadButton.Back => "BACK",
        _ => "BTN"
    };

    private static string FormatGamepadAxisLabel(GamepadAxis axis, sbyte direction) => axis switch
    {
        GamepadAxis.LeftTrigger => "LT",
        GamepadAxis.RightTrigger => "RT",
        GamepadAxis.LeftX => direction > 0 ? "L-STICK RIGHT" : direction < 0 ? "L-STICK LEFT" : "L-STICK",
        GamepadAxis.LeftY => direction > 0 ? "L-STICK UP" : direction < 0 ? "L-STICK DOWN" : "L-STICK",
        GamepadAxis.RightX => direction > 0 ? "R-STICK RIGHT" : direction < 0 ? "R-STICK LEFT" : "R-STICK",
        GamepadAxis.RightY => direction > 0 ? "R-STICK UP" : direction < 0 ? "R-STICK DOWN" : "R-STICK",
        _ => "AXIS"
    };

    private static string FormatKeyLabel(KeyCode key, int rawCode) => key switch
    {
        KeyCode.Backspace => "BKSP",
        KeyCode.Tab => "TAB",
        KeyCode.Enter => "ENTER",
        KeyCode.Shift or KeyCode.LeftShift => "SHIFT",
        KeyCode.RightShift => "R-SHIFT",
        KeyCode.Control or KeyCode.LeftControl => "CTRL",
        KeyCode.RightControl => "R-CTRL",
        KeyCode.Alt or KeyCode.LeftAlt => "ALT",
        KeyCode.RightAlt => "R-ALT",
        KeyCode.Escape => "ESC",
        KeyCode.Space => "SPACE",
        KeyCode.PageUp => "PGUP",
        KeyCode.PageDown => "PGDN",
        KeyCode.End => "END",
        KeyCode.Home => "HOME",
        KeyCode.Left => "LEFT",
        KeyCode.Up => "UP",
        KeyCode.Right => "RIGHT",
        KeyCode.Down => "DOWN",
        KeyCode.Insert => "INS",
        KeyCode.Delete => "DEL",
        KeyCode.D0 => "0",
        KeyCode.D1 => "1",
        KeyCode.D2 => "2",
        KeyCode.D3 => "3",
        KeyCode.D4 => "4",
        KeyCode.D5 => "5",
        KeyCode.D6 => "6",
        KeyCode.D7 => "7",
        KeyCode.D8 => "8",
        KeyCode.D9 => "9",
        KeyCode.A => "A",
        KeyCode.B => "B",
        KeyCode.C => "C",
        KeyCode.D => "D",
        KeyCode.E => "E",
        KeyCode.F => "F",
        KeyCode.G => "G",
        KeyCode.H => "H",
        KeyCode.I => "I",
        KeyCode.J => "J",
        KeyCode.K => "K",
        KeyCode.L => "L",
        KeyCode.M => "M",
        KeyCode.N => "N",
        KeyCode.O => "O",
        KeyCode.P => "P",
        KeyCode.Q => "Q",
        KeyCode.R => "R",
        KeyCode.S => "S",
        KeyCode.T => "T",
        KeyCode.U => "U",
        KeyCode.V => "V",
        KeyCode.W => "W",
        KeyCode.X => "X",
        KeyCode.Y => "Y",
        KeyCode.Z => "Z",
        KeyCode.LeftSuper or KeyCode.RightSuper => "SUPER",
        KeyCode.NumPad0 => "NUM 0",
        KeyCode.NumPad1 => "NUM 1",
        KeyCode.NumPad2 => "NUM 2",
        KeyCode.NumPad3 => "NUM 3",
        KeyCode.NumPad4 => "NUM 4",
        KeyCode.NumPad5 => "NUM 5",
        KeyCode.NumPad6 => "NUM 6",
        KeyCode.NumPad7 => "NUM 7",
        KeyCode.NumPad8 => "NUM 8",
        KeyCode.NumPad9 => "NUM 9",
        KeyCode.NumPadMultiply => "NUM MUL",
        KeyCode.NumPadAdd => "NUM +",
        KeyCode.NumPadSubtract => "NUM -",
        KeyCode.NumPadDecimal => "NUM .",
        KeyCode.NumPadDivide => "NUM /",
        KeyCode.F1 => "F1",
        KeyCode.F2 => "F2",
        KeyCode.F3 => "F3",
        KeyCode.F4 => "F4",
        KeyCode.F5 => "F5",
        KeyCode.F6 => "F6",
        KeyCode.F7 => "F7",
        KeyCode.F8 => "F8",
        KeyCode.F9 => "F9",
        KeyCode.F10 => "F10",
        KeyCode.F11 => "F11",
        KeyCode.F12 => "F12",
        KeyCode.Semicolon => "SEMI",
        KeyCode.Equal => "EQ",
        KeyCode.Comma => "COMMA",
        KeyCode.Minus => "-",
        KeyCode.Period => ".",
        KeyCode.Slash => "/",
        KeyCode.GraveAccent => "TILDE",
        KeyCode.LeftBracket => "[",
        KeyCode.Backslash => "BSLASH",
        KeyCode.RightBracket => "]",
        KeyCode.Apostrophe => "QUOTE",
        _ => string.Create(CultureInfo.InvariantCulture, $"KEY 0X{rawCode:X2}")
    };

    private static string MouseButtonToName(MouseButton button) => button switch
    {
        MouseButton.Left => "Left",
        MouseButton.Right => "Right",
        MouseButton.Middle => "Middle",
        MouseButton.Extra1 => "Extra1",
        MouseButton.Extra2 => "Extra2",
        _ => "Left"
    };

    private static bool TryParseMouseButton(ReadOnlySpan<char> name, out MouseButton button)
    {
        if (name.Equals("Left", StringComparison.OrdinalIgnoreCase)) { button = MouseButton.Left; return true; }
        if (name.Equals("Right", StringComparison.OrdinalIgnoreCase)) { button = MouseButton.Right; return true; }
        if (name.Equals("Middle", StringComparison.OrdinalIgnoreCase)) { button = MouseButton.Middle; return true; }
        if (name.Equals("Extra1", StringComparison.OrdinalIgnoreCase)) { button = MouseButton.Extra1; return true; }
        if (name.Equals("Extra2", StringComparison.OrdinalIgnoreCase)) { button = MouseButton.Extra2; return true; }
        button = default;
        return false;
    }

    private static string GamepadButtonToName(GamepadButton button) => button switch
    {
        GamepadButton.A => "A",
        GamepadButton.B => "B",
        GamepadButton.X => "X",
        GamepadButton.Y => "Y",
        GamepadButton.DPadUp => "DPadUp",
        GamepadButton.DPadDown => "DPadDown",
        GamepadButton.DPadLeft => "DPadLeft",
        GamepadButton.DPadRight => "DPadRight",
        GamepadButton.LeftShoulder => "LeftShoulder",
        GamepadButton.RightShoulder => "RightShoulder",
        GamepadButton.LeftThumb => "LeftThumb",
        GamepadButton.RightThumb => "RightThumb",
        GamepadButton.Start => "Start",
        GamepadButton.Back => "Back",
        _ => "A"
    };

    private static string GamepadAxisToName(GamepadAxis axis) => axis switch
    {
        GamepadAxis.LeftX => "LeftX",
        GamepadAxis.LeftY => "LeftY",
        GamepadAxis.RightX => "RightX",
        GamepadAxis.RightY => "RightY",
        GamepadAxis.LeftTrigger => "LeftTrigger",
        GamepadAxis.RightTrigger => "RightTrigger",
        _ => "LeftX"
    };

    private static string? KeyCodeToName(KeyCode key) => key switch
    {
        KeyCode.Backspace => "Backspace",
        KeyCode.Tab => "Tab",
        KeyCode.Enter => "Enter",
        KeyCode.Shift => "Shift",
        KeyCode.Control => "Control",
        KeyCode.Alt => "Alt",
        KeyCode.Escape => "Escape",
        KeyCode.Space => "Space",
        KeyCode.PageUp => "PageUp",
        KeyCode.PageDown => "PageDown",
        KeyCode.End => "End",
        KeyCode.Home => "Home",
        KeyCode.Left => "Left",
        KeyCode.Up => "Up",
        KeyCode.Right => "Right",
        KeyCode.Down => "Down",
        KeyCode.Insert => "Insert",
        KeyCode.Delete => "Delete",
        KeyCode.D0 => "D0",
        KeyCode.D1 => "D1",
        KeyCode.D2 => "D2",
        KeyCode.D3 => "D3",
        KeyCode.D4 => "D4",
        KeyCode.D5 => "D5",
        KeyCode.D6 => "D6",
        KeyCode.D7 => "D7",
        KeyCode.D8 => "D8",
        KeyCode.D9 => "D9",
        KeyCode.A => "A",
        KeyCode.B => "B",
        KeyCode.C => "C",
        KeyCode.D => "D",
        KeyCode.E => "E",
        KeyCode.F => "F",
        KeyCode.G => "G",
        KeyCode.H => "H",
        KeyCode.I => "I",
        KeyCode.J => "J",
        KeyCode.K => "K",
        KeyCode.L => "L",
        KeyCode.M => "M",
        KeyCode.N => "N",
        KeyCode.O => "O",
        KeyCode.P => "P",
        KeyCode.Q => "Q",
        KeyCode.R => "R",
        KeyCode.S => "S",
        KeyCode.T => "T",
        KeyCode.U => "U",
        KeyCode.V => "V",
        KeyCode.W => "W",
        KeyCode.X => "X",
        KeyCode.Y => "Y",
        KeyCode.Z => "Z",
        KeyCode.LeftSuper => "LeftSuper",
        KeyCode.RightSuper => "RightSuper",
        KeyCode.NumPad0 => "NumPad0",
        KeyCode.NumPad1 => "NumPad1",
        KeyCode.NumPad2 => "NumPad2",
        KeyCode.NumPad3 => "NumPad3",
        KeyCode.NumPad4 => "NumPad4",
        KeyCode.NumPad5 => "NumPad5",
        KeyCode.NumPad6 => "NumPad6",
        KeyCode.NumPad7 => "NumPad7",
        KeyCode.NumPad8 => "NumPad8",
        KeyCode.NumPad9 => "NumPad9",
        KeyCode.NumPadMultiply => "NumPadMultiply",
        KeyCode.NumPadAdd => "NumPadAdd",
        KeyCode.NumPadSubtract => "NumPadSubtract",
        KeyCode.NumPadDecimal => "NumPadDecimal",
        KeyCode.NumPadDivide => "NumPadDivide",
        KeyCode.F1 => "F1",
        KeyCode.F2 => "F2",
        KeyCode.F3 => "F3",
        KeyCode.F4 => "F4",
        KeyCode.F5 => "F5",
        KeyCode.F6 => "F6",
        KeyCode.F7 => "F7",
        KeyCode.F8 => "F8",
        KeyCode.F9 => "F9",
        KeyCode.F10 => "F10",
        KeyCode.F11 => "F11",
        KeyCode.F12 => "F12",
        KeyCode.LeftShift => "LeftShift",
        KeyCode.RightShift => "RightShift",
        KeyCode.LeftControl => "LeftControl",
        KeyCode.RightControl => "RightControl",
        KeyCode.LeftAlt => "LeftAlt",
        KeyCode.RightAlt => "RightAlt",
        KeyCode.Semicolon => "Semicolon",
        KeyCode.Equal => "Equal",
        KeyCode.Comma => "Comma",
        KeyCode.Minus => "Minus",
        KeyCode.Period => "Period",
        KeyCode.Slash => "Slash",
        KeyCode.GraveAccent => "GraveAccent",
        KeyCode.LeftBracket => "LeftBracket",
        KeyCode.Backslash => "Backslash",
        KeyCode.RightBracket => "RightBracket",
        KeyCode.Apostrophe => "Apostrophe",
        _ => null
    };

    private static bool TryParseKeyCode(ReadOnlySpan<char> name, out KeyCode key)
    {
        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0]))
        {
            key = (KeyCode)char.ToUpperInvariant(name[0]);
            return true;
        }
        if (name.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(name[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) &&
            hex is > 0 and <= 0xFF)
        {
            key = (KeyCode)hex;
            return true;
        }
        if (name.Equals("Backspace", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Backspace; return true; }
        if (name.Equals("Tab", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Tab; return true; }
        if (name.Equals("Enter", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Enter; return true; }
        if (name.Equals("Shift", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Shift; return true; }
        if (name.Equals("Control", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Control; return true; }
        if (name.Equals("Alt", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Alt; return true; }
        if (name.Equals("Escape", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Escape; return true; }
        if (name.Equals("Space", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Space; return true; }
        if (name.Equals("PageUp", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.PageUp; return true; }
        if (name.Equals("PageDown", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.PageDown; return true; }
        if (name.Equals("End", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.End; return true; }
        if (name.Equals("Home", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Home; return true; }
        if (name.Equals("Left", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Left; return true; }
        if (name.Equals("Up", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Up; return true; }
        if (name.Equals("Right", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Right; return true; }
        if (name.Equals("Down", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Down; return true; }
        if (name.Equals("Insert", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Insert; return true; }
        if (name.Equals("Delete", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Delete; return true; }
        if (name.Equals("D0", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.D0; return true; }
        if (name.Equals("D1", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.D1; return true; }
        if (name.Equals("D2", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.D2; return true; }
        if (name.Equals("D3", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.D3; return true; }
        if (name.Equals("D4", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.D4; return true; }
        if (name.Equals("D5", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.D5; return true; }
        if (name.Equals("D6", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.D6; return true; }
        if (name.Equals("D7", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.D7; return true; }
        if (name.Equals("D8", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.D8; return true; }
        if (name.Equals("D9", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.D9; return true; }
        if (name.Equals("LeftSuper", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.LeftSuper; return true; }
        if (name.Equals("RightSuper", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.RightSuper; return true; }
        if (name.Equals("NumPad0", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPad0; return true; }
        if (name.Equals("NumPad1", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPad1; return true; }
        if (name.Equals("NumPad2", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPad2; return true; }
        if (name.Equals("NumPad3", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPad3; return true; }
        if (name.Equals("NumPad4", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPad4; return true; }
        if (name.Equals("NumPad5", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPad5; return true; }
        if (name.Equals("NumPad6", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPad6; return true; }
        if (name.Equals("NumPad7", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPad7; return true; }
        if (name.Equals("NumPad8", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPad8; return true; }
        if (name.Equals("NumPad9", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPad9; return true; }
        if (name.Equals("NumPadMultiply", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPadMultiply; return true; }
        if (name.Equals("NumPadAdd", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPadAdd; return true; }
        if (name.Equals("NumPadSubtract", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPadSubtract; return true; }
        if (name.Equals("NumPadDecimal", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPadDecimal; return true; }
        if (name.Equals("NumPadDivide", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.NumPadDivide; return true; }
        if (name.Equals("F1", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F1; return true; }
        if (name.Equals("F2", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F2; return true; }
        if (name.Equals("F3", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F3; return true; }
        if (name.Equals("F4", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F4; return true; }
        if (name.Equals("F5", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F5; return true; }
        if (name.Equals("F6", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F6; return true; }
        if (name.Equals("F7", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F7; return true; }
        if (name.Equals("F8", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F8; return true; }
        if (name.Equals("F9", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F9; return true; }
        if (name.Equals("F10", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F10; return true; }
        if (name.Equals("F11", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F11; return true; }
        if (name.Equals("F12", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.F12; return true; }
        if (name.Equals("LeftShift", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.LeftShift; return true; }
        if (name.Equals("RightShift", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.RightShift; return true; }
        if (name.Equals("LeftControl", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.LeftControl; return true; }
        if (name.Equals("RightControl", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.RightControl; return true; }
        if (name.Equals("LeftAlt", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.LeftAlt; return true; }
        if (name.Equals("RightAlt", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.RightAlt; return true; }
        if (name.Equals("Semicolon", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Semicolon; return true; }
        if (name.Equals("Equal", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Equal; return true; }
        if (name.Equals("Comma", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Comma; return true; }
        if (name.Equals("Minus", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Minus; return true; }
        if (name.Equals("Period", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Period; return true; }
        if (name.Equals("Slash", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Slash; return true; }
        if (name.Equals("GraveAccent", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.GraveAccent; return true; }
        if (name.Equals("LeftBracket", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.LeftBracket; return true; }
        if (name.Equals("Backslash", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Backslash; return true; }
        if (name.Equals("RightBracket", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.RightBracket; return true; }
        if (name.Equals("Apostrophe", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Apostrophe; return true; }
        key = KeyCode.None;
        return false;
    }
}
