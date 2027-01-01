using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Platform.Windows;

/// <summary>Win32 window and input helpers shared by the runtime and editor.</summary>
public static unsafe partial class WindowsNativeWindow
{
    public const uint ChildVisibleStyle = 0x50000000 | 0x04000000 | 0x02000000 | 0x00000100;
    private const uint MouseMove = 0x0200;
    private const uint LeftButtonDown = 0x0201;
    private const uint LeftButtonUp = 0x0202;
    private const uint RightButtonDown = 0x0204;
    private const uint RightButtonUp = 0x0205;
    private const uint MiddleButtonDown = 0x0207;
    private const uint MiddleButtonUp = 0x0208;
    private const uint MouseWheel = 0x020A;
    private const uint XButtonDown = 0x020B;
    private const uint XButtonUp = 0x020C;
    private const uint HorizontalMouseWheel = 0x020E;
    private const uint MouseLeave = 0x02A3;
    private const uint KeyDown = 0x0100;
    private const uint KeyUp = 0x0101;
    private const uint Character = 0x0102;
    private const uint SystemKeyDown = 0x0104;
    private const uint SystemKeyUp = 0x0105;
    private const uint SystemCharacter = 0x0106;
    private const uint SetFocusMessage = 0x0007;
    private const uint KillFocusMessage = 0x0008;
    private const uint PaintMessage = 0x000F;
    private const uint EraseBackgroundMessage = 0x0014;
    private const uint TrackMouseLeave = 0x00000002;
    private const nuint SubclassId = 0x534D4F4B;
    private static readonly ConcurrentDictionary<nint, Action<InputEvent>> InputHandlers = new();
    private static readonly ConcurrentDictionary<nint, byte> MouseLeaveTracking = new();
    private static readonly ConcurrentDictionary<nint, byte> RelativeMouseWindows = new();
    private static readonly nint SubclassCallback = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint>)&WindowSubclassProc;
    private static readonly nuint SubclassReference = 0;
    private static readonly int[] MouseButtonVKeys = [0x01, 0x02, 0x04, 0x05, 0x06];
    [ThreadStatic]
    private static System.Runtime.ExceptionServices.ExceptionDispatchInfo? _pendingCallbackException;

    public static void ThrowIfPendingCallbackException()
    {
        if (_pendingCallbackException is { } pending)
        {
            _pendingCallbackException = null;
            pending.Throw();
        }
    }

    public static nint GetCurrentModule() => GetModuleHandle(null);

    public static void SetInputHandler(nint handle, Action<InputEvent> inputHandler)
    {
        ArgumentNullException.ThrowIfNull(inputHandler);
        if (!InputHandlers.TryAdd(handle, inputHandler))
            throw new InvalidOperationException("An input handler is already registered for this window.");
        if (!SetWindowSubclass(handle, SubclassCallback, SubclassId, SubclassReference))
        {
            InputHandlers.TryRemove(handle, out _);
            throw new InvalidOperationException($"SetWindowSubclass failed with Win32 error {Marshal.GetLastPInvokeError()}.");
        }
    }

    public static void RemoveInputHandler(nint handle)
    {
        InputHandlers.TryRemove(handle, out _);
        RelativeMouseWindows.TryRemove(handle, out _);
        MouseLeaveTracking.TryRemove(handle, out _);
        RemoveWindowSubclass(handle, SubclassCallback, SubclassId);
    }

    public static nint CreateChild(nint parent, int width = 1, int height = 1)
    {
        var handle = CreateWindowEx(0, "STATIC", string.Empty, ChildVisibleStyle,
            0, 0, width, height, parent, 0, GetModuleHandle(null), 0);
        if (handle == 0)
            throw new InvalidOperationException($"CreateWindowExW failed with Win32 error {Marshal.GetLastPInvokeError()}.");
        return handle;
    }

    public static void Destroy(nint handle)
    {
        if (handle != 0 && !DestroyWindow(handle))
            throw new InvalidOperationException($"DestroyWindow failed with Win32 error {Marshal.GetLastPInvokeError()}.");
    }

    public static (uint Width, uint Height) GetClientSize(nint handle)
    {
        if (!GetClientRect(handle, out var rectangle))
            throw new InvalidOperationException($"GetClientRect failed with Win32 error {Marshal.GetLastPInvokeError()}.");
        return ((uint)Math.Max(0, rectangle.Right - rectangle.Left), (uint)Math.Max(0, rectangle.Bottom - rectangle.Top));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WindowSubclassProc(nint handle, uint message, nuint wParam, nint lParam, nuint subclassId, nuint referenceData)
    {
        try
        {
            if (message == EraseBackgroundMessage)
                return 1;
            if (message == PaintMessage)
            {
                BeginPaint(handle, out var paint);
                EndPaint(handle, ref paint);
                return 0;
            }
            if (InputHandlers.TryGetValue(handle, out var handler))
                ProcessInputMessage(handle, message, wParam, lParam, handler);
        }
        catch (Exception exception)
        {
            // Never allow managed exceptions to cross the Win32 callback boundary; surface on the pump loop.
            _pendingCallbackException ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
        }
        return DefSubclassProc(handle, message, wParam, lParam);
    }

    private static void ProcessInputMessage(nint handle, uint message, nuint wParam, nint lParam, Action<InputEvent> handler)
    {
        switch (message)
        {
            case MouseMove:
                var (x, y) = GetCoordinates(lParam);
                // Only the focused window recentres the pointer: hovering a background game must not grab the mouse.
                if (RelativeMouseWindows.ContainsKey(handle) && GetForegroundWindow() == handle && GetClientRect(handle, out var client))
                {
                    // Relative look: the pointer is recentred after every move, and the offset from the centre is the delta.
                    var centreX = (client.Right - client.Left) / 2;
                    var centreY = (client.Bottom - client.Top) / 2;
                    var deltaX = x - centreX;
                    var deltaY = y - centreY;
                    if (MathF.Abs(deltaX) >= 1f || MathF.Abs(deltaY) >= 1f)
                    {
                        handler(CreateInput(InputEventKind.MouseDelta, x: deltaX, y: deltaY));
                        WarpPointerToClientCentre(handle);
                    }
                    break;
                }
                handler(CreateInput(InputEventKind.MousePosition, x: x, y: y));
                BeginTrackMouseLeave(handle);
                break;
            case MouseLeave:
                handler(CreateInput(InputEventKind.MousePosition, x: float.MinValue, y: float.MinValue));
                MouseLeaveTracking.TryRemove(handle, out _);
                break;
            case LeftButtonDown:
            case RightButtonDown:
            case MiddleButtonDown:
            case XButtonDown:
                SetFocus(handle);
                SetCapture(handle);
                SendMouseButton(message, wParam, lParam, true, handler);
                break;
            case LeftButtonUp:
            case RightButtonUp:
            case MiddleButtonUp:
            case XButtonUp:
                SendMouseButton(message, wParam, lParam, false, handler);
                if (AllMouseButtonsReleased()) ReleaseCapture();
                break;
            case MouseWheel:
                handler(CreateInput(InputEventKind.MouseWheel, y: SignedHighWord(wParam) / 120f));
                break;
            case HorizontalMouseWheel:
                handler(CreateInput(InputEventKind.MouseWheel, x: SignedHighWord(wParam) / 120f));
                break;
            case KeyDown:
            case SystemKeyDown:
                handler(CreateInput(InputEventKind.Key, code: MapKeyEvent(unchecked((int)(uint)wParam), lParam),
                    isDown: true, isRepeat: (unchecked((long)lParam) & (1L << 30)) != 0));
                break;
            case KeyUp:
            case SystemKeyUp:
                handler(CreateInput(InputEventKind.Key, code: MapKeyEvent(unchecked((int)(uint)wParam), lParam), isDown: false));
                break;
            case Character:
            case SystemCharacter:
                handler(CreateInput(InputEventKind.Text, code: unchecked((int)(uint)wParam)));
                break;
            case SetFocusMessage:
                handler(CreateInput(InputEventKind.Focus, isDown: true));
                break;
            case KillFocusMessage:
                handler(CreateInput(InputEventKind.Focus, isDown: false));
                break;
        }
    }

    private static bool AllMouseButtonsReleased()
    {
        foreach (var key in MouseButtonVKeys)
        {
            if ((GetKeyState(key) & 0x8000) != 0)
                return false;
        }
        return true;
    }

    private static void SendMouseButton(uint message, nuint wParam, nint lParam, bool isDown, Action<InputEvent> handler)
    {
        var button = message switch
        {
            LeftButtonDown or LeftButtonUp => 0,
            RightButtonDown or RightButtonUp => 1,
            MiddleButtonDown or MiddleButtonUp => 2,
            XButtonDown or XButtonUp => (unchecked((uint)wParam) >> 16) == 1 ? 3 : 4,
            _ => -1
        };
        if (button >= 0)
        {
            var (x, y) = GetCoordinates(lParam);
            handler(CreateInput(InputEventKind.MouseButton, code: button, x: x, y: y, isDown: isDown));
        }
    }

    private static InputEvent CreateInput(InputEventKind kind, int code = 0, float x = 0, float y = 0, bool isDown = false, bool isRepeat = false)
    {
        var modifiers = ModifierKeys.None;
        if ((GetKeyState(0x10) & 0x8000) != 0) modifiers |= ModifierKeys.Shift;
        if ((GetKeyState(0x11) & 0x8000) != 0) modifiers |= ModifierKeys.Control;
        if ((GetKeyState(0x12) & 0x8000) != 0) modifiers |= ModifierKeys.Alt;
        if ((GetKeyState(0x5B) & 0x8000) != 0 || (GetKeyState(0x5C) & 0x8000) != 0) modifiers |= ModifierKeys.Super;
        return new InputEvent(kind, code, x, y, isDown, modifiers, isRepeat);
    }

    /// <summary>
    /// Maps Win32 Set-1 physical scan codes to portable US-QWERTY virtual-key codes so movement bindings
    /// follow key position across keyboard layouts, matching <c>SdlKeys</c>. Falls back to <paramref name="virtualKey"/>
    /// for synthetic messages without a scan code or unmapped keys.
    /// </summary>
    internal static int MapKeyEvent(int virtualKey, nint lParam)
    {
        var packed = unchecked((long)lParam);
        var scanCode = (int)((packed >> 16) & 0xFF);
        if (scanCode == 0)
            return NormalizeVirtualKey(virtualKey, lParam);

        var extended = (packed & (1L << 24)) != 0;
        var mapped = extended
            ? scanCode switch
            {
                0x1C => 0x0D, // NumPad Enter
                0x1D => 0xA3, // RightControl
                0x35 => 0x6F, // NumPadDivide
                0x38 => 0xA5, // RightAlt
                0x47 => 0x24, // Home
                0x48 => 0x26, // Up
                0x49 => 0x21, // PageUp
                0x4B => 0x25, // Left
                0x4D => 0x27, // Right
                0x4F => 0x23, // End
                0x50 => 0x28, // Down
                0x51 => 0x22, // PageDown
                0x52 => 0x2D, // Insert
                0x53 => 0x2E, // Delete
                0x5B => 0x5B, // LeftSuper
                0x5C => 0x5C, // RightSuper
                _ => 0
            }
            : scanCode switch
            {
                0x01 => 0x1B, // Escape
                >= 0x02 and <= 0x0A => '1' + scanCode - 0x02,
                0x0B => '0',
                0x0C => 0xBD, // Minus
                0x0D => 0xBB, // Equal
                0x0E => 0x08, // Backspace
                0x0F => 0x09, // Tab
                0x10 => 'Q',
                0x11 => 'W',
                0x12 => 'E',
                0x13 => 'R',
                0x14 => 'T',
                0x15 => 'Y',
                0x16 => 'U',
                0x17 => 'I',
                0x18 => 'O',
                0x19 => 'P',
                0x1A => 0xDB, // LeftBracket
                0x1B => 0xDD, // RightBracket
                0x1C => 0x0D, // Enter
                0x1D => 0xA2, // LeftControl
                0x1E => 'A',
                0x1F => 'S',
                0x20 => 'D',
                0x21 => 'F',
                0x22 => 'G',
                0x23 => 'H',
                0x24 => 'J',
                0x25 => 'K',
                0x26 => 'L',
                0x27 => 0xBA, // Semicolon
                0x28 => 0xDE, // Apostrophe
                0x29 => 0xC0, // GraveAccent
                0x2A => 0xA0, // LeftShift
                0x2B => 0xDC, // Backslash
                0x2C => 'Z',
                0x2D => 'X',
                0x2E => 'C',
                0x2F => 'V',
                0x30 => 'B',
                0x31 => 'N',
                0x32 => 'M',
                0x33 => 0xBC, // Comma
                0x34 => 0xBE, // Period
                0x35 => 0xBF, // Slash
                0x36 => 0xA1, // RightShift
                0x37 => 0x6A, // NumPadMultiply
                0x38 => 0xA4, // LeftAlt
                0x39 => 0x20, // Space
                >= 0x3B and <= 0x44 => 0x70 + scanCode - 0x3B, // F1..F10
                0x47 => 0x67, // NumPad7
                0x48 => 0x68, // NumPad8
                0x49 => 0x69, // NumPad9
                0x4A => 0x6D, // NumPadSubtract
                0x4B => 0x64, // NumPad4
                0x4C => 0x65, // NumPad5
                0x4D => 0x66, // NumPad6
                0x4E => 0x6B, // NumPadAdd
                0x4F => 0x61, // NumPad1
                0x50 => 0x62, // NumPad2
                0x51 => 0x63, // NumPad3
                0x52 => 0x60, // NumPad0
                0x53 => 0x6E, // NumPadDecimal
                0x57 => 0x7A, // F11
                0x58 => 0x7B, // F12
                _ => 0
            };

        return mapped != 0 ? mapped : NormalizeVirtualKey(virtualKey, lParam);
    }

    private static int NormalizeVirtualKey(int key, nint lParam)
    {
        var packed = unchecked((long)lParam);
        var extended = (packed & (1L << 24)) != 0;
        return key switch
        {
            0x10 => ((packed >> 16) & 0xff) == 0x36 ? 0xA1 : 0xA0,
            0x11 => extended ? 0xA3 : 0xA2,
            0x12 => extended ? 0xA5 : 0xA4,
            _ => key
        };
    }

    private static (float X, float Y) GetCoordinates(nint lParam)
    {
        var packed = unchecked((long)lParam);
        return ((short)(packed & 0xffff), (short)((packed >> 16) & 0xffff));
    }

    private static int SignedHighWord(nuint value) => (short)((unchecked((ulong)value) >> 16) & 0xffff);

    private static bool BeginTrackMouseLeave(nint handle)
    {
        if (!MouseLeaveTracking.TryAdd(handle, 0)) return true;
        var track = new TrackMouseEventInfo { Size = (uint)Marshal.SizeOf<TrackMouseEventInfo>(), Flags = TrackMouseLeave, Window = handle };
        if (TrackMouseEvent(ref track)) return true;
        MouseLeaveTracking.TryRemove(handle, out _);
        return false;
    }

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint CreateWindowEx(uint extendedStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    /// <summary>
    /// Turns relative mouse look on or off for a window: while on, <see cref="InputEventKind.MousePosition"/> becomes
    /// <see cref="InputEventKind.MouseDelta"/> events and the pointer is held at the centre of the client area.
    /// </summary>
    public static void SetRelativeMouse(nint handle, bool enabled)
    {
        if (enabled)
        {
            RelativeMouseWindows[handle] = 0;
            WarpPointerToClientCentre(handle);
        }
        else
        {
            RelativeMouseWindows.TryRemove(handle, out _);
        }
    }

    private static void WarpPointerToClientCentre(nint handle)
    {
        if (GetForegroundWindow() != handle || !GetClientRect(handle, out var client))
            return;
        var centre = new NativePoint { X = (client.Right - client.Left) / 2, Y = (client.Bottom - client.Top) / 2 };
        if (ClientToScreen(handle, ref centre))
            SetCursorPos(centre.X, centre.Y);
    }

    [LibraryImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll", EntryPoint = "ClientToScreen")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClientToScreen(nint handle, ref NativePoint point);

    [LibraryImport("user32.dll", EntryPoint = "SetCursorPos")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll", EntryPoint = "DestroyWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint handle);

    [LibraryImport("user32.dll", EntryPoint = "GetClientRect", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(nint handle, out NativeRect rectangle);

    [LibraryImport("user32.dll", EntryPoint = "BeginPaint", SetLastError = true)]
    private static partial nint BeginPaint(nint handle, out PaintStruct paint);

    [LibraryImport("user32.dll", EntryPoint = "EndPaint", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EndPaint(nint handle, ref PaintStruct paint);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandle(string? moduleName);

    [LibraryImport("comctl32.dll", EntryPoint = "SetWindowSubclass", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint handle, nint callback, nuint subclassId, nuint referenceData);

    [LibraryImport("comctl32.dll", EntryPoint = "RemoveWindowSubclass", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(nint handle, nint callback, nuint subclassId);

    [LibraryImport("comctl32.dll", EntryPoint = "DefSubclassProc")]
    private static partial nint DefSubclassProc(nint handle, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "SetFocus")]
    private static partial nint SetFocus(nint handle);

    [LibraryImport("user32.dll", EntryPoint = "SetCapture")]
    private static partial nint SetCapture(nint handle);

    [LibraryImport("user32.dll", EntryPoint = "ReleaseCapture")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReleaseCapture();

    [LibraryImport("user32.dll", EntryPoint = "GetKeyState")]
    private static partial short GetKeyState(int virtualKey);

    [LibraryImport("user32.dll", EntryPoint = "TrackMouseEvent")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TrackMouseEvent(ref TrackMouseEventInfo trackInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventInfo
    {
        public uint Size;
        public uint Flags;
        public nint Window;
        public uint HoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct PaintStruct
    {
        public nint DeviceContext;
        public int Erase;
        public NativeRect PaintRectangle;
        public int Restore;
        public int IncrementalUpdate;
        public fixed byte Reserved[32];
    }
}
