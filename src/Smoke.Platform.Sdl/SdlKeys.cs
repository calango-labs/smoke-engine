namespace Smoke.Platform.Sdl;

/// <summary>Maps SDL physical scancodes to the portable Windows virtual-key codes.</summary>
/// <remarks>Scancodes follow key position, so WASD movement keeps its layout on non-QWERTY keyboards.</remarks>
internal static class SdlKeys
{
    public static int ToVirtualKey(int scancode) => scancode switch
    {
        >= 4 and <= 29 => 'A' + scancode - 4,
        >= 30 and <= 38 => '1' + scancode - 30,
        39 => '0',
        40 => 0x0D, // Enter
        41 => 0x1B, // Escape
        42 => 0x08, // Backspace
        43 => 0x09, // Tab
        44 => 0x20, // Space
        45 => 0xBD, // Minus
        46 => 0xBB, // Equal
        47 => 0xDB, // LeftBracket
        48 => 0xDD, // RightBracket
        49 => 0xDC, // Backslash
        51 => 0xBA, // Semicolon
        52 => 0xDE, // Apostrophe
        53 => 0xC0, // GraveAccent
        54 => 0xBC, // Comma
        55 => 0xBE, // Period
        56 => 0xBF, // Slash
        >= 58 and <= 69 => 0x70 + scancode - 58, // F1..F12
        73 => 0x2D, // Insert
        74 => 0x24, // Home
        75 => 0x21, // PageUp
        76 => 0x2E, // Delete
        77 => 0x23, // End
        78 => 0x22, // PageDown
        79 => 0x27, // Right
        80 => 0x25, // Left
        81 => 0x28, // Down
        82 => 0x26, // Up
        84 => 0x6F, // NumPadDivide
        85 => 0x6A, // NumPadMultiply
        86 => 0x6D, // NumPadSubtract
        87 => 0x6B, // NumPadAdd
        88 => 0x0D, // NumPadEnter
        >= 89 and <= 97 => 0x61 + scancode - 89, // NumPad1..NumPad9
        98 => 0x60, // NumPad0
        99 => 0x6E, // NumPadDecimal
        >= 104 and <= 115 => 0x7C + scancode - 104, // F13..F24
        224 => 0xA2, // LeftControl
        225 => 0xA0, // LeftShift
        226 => 0xA4, // LeftAlt
        227 => 0x5B, // LeftSuper
        228 => 0xA3, // RightControl
        229 => 0xA1, // RightShift
        230 => 0xA5, // RightAlt
        231 => 0x5C, // RightSuper
        _ => 0
    };

    public static ModifierKeys ToModifiers(ushort modifiers)
    {
        var result = ModifierKeys.None;
        if ((modifiers & 0x0003) != 0) result |= ModifierKeys.Shift;
        if ((modifiers & 0x00C0) != 0) result |= ModifierKeys.Control;
        if ((modifiers & 0x0300) != 0) result |= ModifierKeys.Alt;
        if ((modifiers & 0x0C00) != 0) result |= ModifierKeys.Super;
        return result;
    }
}
