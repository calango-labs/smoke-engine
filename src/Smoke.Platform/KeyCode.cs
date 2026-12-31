namespace Smoke.Platform;

/// <summary>Portable virtual-key codes shared across Windows, macOS (SDL3), and scripted input.</summary>
public enum KeyCode
{
    None = 0,
    Backspace = 0x08,
    Tab = 0x09,
    Enter = 0x0D,
    Shift = 0x10,
    Control = 0x11,
    Alt = 0x12,
    Escape = 0x1B,
    Space = 0x20,
    PageUp = 0x21,
    PageDown = 0x22,
    End = 0x23,
    Home = 0x24,
    Left = 0x25,
    Up = 0x26,
    Right = 0x27,
    Down = 0x28,
    Insert = 0x2D,
    Delete = 0x2E,
    D0 = '0', D1 = '1', D2 = '2', D3 = '3', D4 = '4', D5 = '5', D6 = '6', D7 = '7', D8 = '8', D9 = '9',
    A = 'A', B = 'B', C = 'C', D = 'D', E = 'E', F = 'F', G = 'G', H = 'H', I = 'I', J = 'J',
    K = 'K', L = 'L', M = 'M', N = 'N', O = 'O', P = 'P', Q = 'Q', R = 'R', S = 'S', T = 'T',
    U = 'U', V = 'V', W = 'W', X = 'X', Y = 'Y', Z = 'Z',
    LeftSuper = 0x5B,
    RightSuper = 0x5C,
    NumPad0 = 0x60, NumPad1 = 0x61, NumPad2 = 0x62, NumPad3 = 0x63, NumPad4 = 0x64,
    NumPad5 = 0x65, NumPad6 = 0x66, NumPad7 = 0x67, NumPad8 = 0x68, NumPad9 = 0x69,
    NumPadMultiply = 0x6A, NumPadAdd = 0x6B, NumPadSubtract = 0x6D, NumPadDecimal = 0x6E, NumPadDivide = 0x6F,
    F1 = 0x70, F2 = 0x71, F3 = 0x72, F4 = 0x73, F5 = 0x74, F6 = 0x75,
    F7 = 0x76, F8 = 0x77, F9 = 0x78, F10 = 0x79, F11 = 0x7A, F12 = 0x7B,
    LeftShift = 0xA0,
    RightShift = 0xA1,
    LeftControl = 0xA2,
    RightControl = 0xA3,
    LeftAlt = 0xA4,
    RightAlt = 0xA5,
    Semicolon = 0xBA,
    Equal = 0xBB,
    Comma = 0xBC,
    Minus = 0xBD,
    Period = 0xBE,
    Slash = 0xBF,
    GraveAccent = 0xC0,
    LeftBracket = 0xDB,
    Backslash = 0xDC,
    RightBracket = 0xDD,
    Apostrophe = 0xDE
}

/// <summary>Cursor presentation and pointer capture mode for gameplay cameras and UI.</summary>
public enum CursorMode
{
    /// <summary>Standard visible OS pointer.</summary>
    Normal,
    /// <summary>Hidden pointer locked to the window, emitting relative <see cref="InputEventKind.MouseDelta"/> events.</summary>
    Locked
}

/// <summary>Allocation-free keyboard state tracker with held, edge-triggered pressed/released, axis queries, and focus-loss reset.</summary>
public sealed class KeyboardState
{
    private readonly bool[] _down = new bool[256];
    private readonly bool[] _pressed = new bool[256];
    private readonly bool[] _released = new bool[256];

    /// <summary>Whether any key was newly pressed since the last <see cref="EndFrame"/>.</summary>
    public bool WasAnyPressed { get; private set; }

    /// <summary>Applies a window event. Losing focus releases every key. Other events that are not key events are ignored.</summary>
    public void Process(in InputEvent input)
    {
        if (input.Kind == InputEventKind.Focus && !input.IsDown)
        {
            Clear();
            return;
        }
        if (input.Kind != InputEventKind.Key || (uint)input.Code >= (uint)_down.Length)
            return;

        var wasDown = _down[input.Code];
        if (input.IsDown && input.IsRepeat && !wasDown)
            return;
        _down[input.Code] = input.IsDown;
        if (input.IsDown && !wasDown && !input.IsRepeat)
        {
            _pressed[input.Code] = true;
            WasAnyPressed = true;
        }
        else if (!input.IsDown && wasDown)
        {
            _released[input.Code] = true;
        }
    }

    /// <summary>Whether <paramref name="key"/> is held.</summary>
    public bool IsDown(KeyCode key) => (uint)key < (uint)_down.Length && _down[(int)key];
    /// <summary>Whether either Shift key is held.</summary>
    public bool IsShiftDown => IsDown(KeyCode.Shift) || IsDown(KeyCode.LeftShift) || IsDown(KeyCode.RightShift);
    /// <summary>Whether <paramref name="key"/> was newly pressed since the last <see cref="EndFrame"/>. Key repeat does not count.</summary>
    public bool WasPressed(KeyCode key) => (uint)key < (uint)_pressed.Length && _pressed[(int)key];
    /// <summary>Whether <paramref name="key"/> was released since the last <see cref="EndFrame"/>.</summary>
    public bool WasReleased(KeyCode key) => (uint)key < (uint)_released.Length && _released[(int)key];

    /// <summary>Returns 1 while only <paramref name="positive"/> is held, -1 while only <paramref name="negative"/> is held, and 0 otherwise.</summary>
    public float Axis(KeyCode positive, KeyCode negative) =>
        (IsDown(positive) ? 1f : 0f) - (IsDown(negative) ? 1f : 0f);

    /// <summary>Clears per-frame edge flags after the application consumes them.</summary>
    public void EndFrame()
    {
        WasAnyPressed = false;
        Array.Clear(_pressed);
        Array.Clear(_released);
    }

    /// <summary>Releases every key and clears the per-frame flags without reporting releases.</summary>
    public void Clear()
    {
        WasAnyPressed = false;
        Array.Clear(_down);
        Array.Clear(_pressed);
        Array.Clear(_released);
    }
}
