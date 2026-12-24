using System.Runtime.InteropServices;

namespace Smoke.Platform.Sdl;

/// <summary>An SDL3 top-level window with a Metal view, pumped on its creating thread.</summary>
/// <remarks>
/// The window serves macOS, where SDL owns the Cocoa application, run loop and HiDPI handling. It reports
/// pointer positions and drawable sizes in pixels and translates keys to the portable virtual-key codes.
/// </remarks>
public sealed unsafe class SdlApplicationWindow : IApplicationWindow, IDisposable
{
    private static readonly Lock InitLock = new();
    private static int _activeWindows;

    private nint _window;
    private uint _windowId;
    private nint _metalView;
    private CursorMode _cursorMode = CursorMode.Normal;
    private volatile bool _closeRequested;
    private int _width;
    private int _height;

    public SdlApplicationWindow(string title, int width, int height, bool resizable = true)
    {
        ArgumentNullException.ThrowIfNull(title);
        _width = width;
        _height = height;
        AcquireSdl();

        var flags = SdlNative.WindowHidden | SdlNative.WindowHighPixelDensity | SdlNative.WindowMetal;
        if (resizable)
            flags |= SdlNative.WindowResizable;

        var titleBytes = Marshal.StringToCoTaskMemUTF8(title);
        try
        {
            _window = SdlNative.CreateWindow((byte*)titleBytes, width, height, flags);
        }
        finally
        {
            Marshal.FreeCoTaskMem(titleBytes);
        }

        if (_window == 0)
        {
            var error = SdlNative.LastError();
            ReleaseSdl();
            throw new InvalidOperationException($"SDL_CreateWindow failed: {error}");
        }

        _windowId = SdlNative.GetWindowID(_window);
        _metalView = SdlNative.MetalCreateView(_window);
        MetalLayer = _metalView == 0 ? 0 : SdlNative.MetalGetLayer(_metalView);
        if (MetalLayer == 0)
        {
            var error = SdlNative.LastError();
            Dispose();
            throw new InvalidOperationException($"SDL could not create a Metal layer: {error}");
        }
        SdlNative.StartTextInput(_window);
    }

    /// <summary>The <c>CAMetalLayer</c> that backs the window's drawable area.</summary>
    public nint MetalLayer { get; private set; }
    public bool IsCloseRequested => _closeRequested;

    public void Show()
    {
        ObjectDisposedException.ThrowIf(_window == 0, this);
        SdlNative.ShowWindow(_window);
    }

    public void Close()
    {
        if (_window != 0)
            _closeRequested = true;
    }

    public void SetTitle(string title)
    {
        ObjectDisposedException.ThrowIf(_window == 0, this);
        var titleBytes = Marshal.StringToCoTaskMemUTF8(title);
        try
        {
            if (SdlNative.SetWindowTitle(_window, (byte*)titleBytes) == 0)
                throw new InvalidOperationException($"SDL_SetWindowTitle failed: {SdlNative.LastError()}");
        }
        finally
        {
            Marshal.FreeCoTaskMem(titleBytes);
        }
    }

    public void SetCursorMode(CursorMode mode)
    {
        ObjectDisposedException.ThrowIf(_window == 0, this);
        if (_cursorMode == mode)
            return;
        _cursorMode = mode;
        SdlNative.SetWindowRelativeMouseMode(_window, mode == CursorMode.Locked ? (byte)1 : (byte)0);
    }

    /// <summary>Requests a new window size in points. The window manager applies it asynchronously.</summary>
    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_window == 0, this);
        if (SdlNative.SetWindowSize(_window, width, height) == 0)
            throw new InvalidOperationException($"SDL_SetWindowSize failed: {SdlNative.LastError()}");
        _width = width;
        _height = height;
    }

    public (int Width, int Height) GetWindowSize() => (_width, _height);

    /// <summary>Returns the drawable size in pixels, or zero while minimized.</summary>
    public (uint Width, uint Height) GetDrawableSize()
    {
        ObjectDisposedException.ThrowIf(_window == 0, this);
        if ((SdlNative.GetWindowFlags(_window) & SdlNative.WindowMinimized) != 0)
            return default;
        int width, height;
        return SdlNative.GetWindowSizeInPixels(_window, &width, &height) != 0 && width > 0 && height > 0
            ? ((uint)width, (uint)height)
            : default;
    }

    /// <summary>Dispatches pending events. Returns false once the user asks to close the window.</summary>
    public bool PumpEvents(Action<InputEvent>? handler)
    {
        ObjectDisposedException.ThrowIf(_window == 0, this);
        if (_closeRequested)
            return false;
        var open = true;
        SdlEvent sdlEvent;
        while (SdlNative.PollEvent(&sdlEvent) != 0)
        {
            if (sdlEvent.Type == SdlEvent.Quit ||
                (sdlEvent.Type == SdlEvent.WindowCloseRequested && sdlEvent.WindowId == _windowId))
            {
                _closeRequested = true;
                open = false;
                continue;
            }

            if (sdlEvent.Type == SdlEvent.WindowResized && sdlEvent.WindowId == _windowId)
            {
                if (sdlEvent.WindowData1 > 0 && sdlEvent.WindowData2 > 0)
                {
                    _width = sdlEvent.WindowData1;
                    _height = sdlEvent.WindowData2;
                }
                continue;
            }

            if (handler is null)
                continue;

            if (sdlEvent.Type == SdlEvent.TextInput && sdlEvent.WindowId == _windowId)
            {
                var text = Marshal.PtrToStringUTF8((nint)sdlEvent.TextPointer);
                if (!string.IsNullOrEmpty(text))
                {
                    foreach (var ch in text)
                        handler(Pointer(InputEventKind.Text, code: ch));
                }
                continue;
            }

            if (Translate(in sdlEvent) is { } input)
                handler(input);
        }
        return open;
    }

    public void Dispose()
    {
        if (_metalView != 0)
        {
            SdlNative.MetalDestroyView(_metalView);
            _metalView = 0;
            MetalLayer = 0;
        }

        if (_window != 0)
        {
            SetCursorMode(CursorMode.Normal);
            SdlNative.StopTextInput(_window);
            SdlNative.DestroyWindow(_window);
            _window = 0;
            _windowId = 0;
            ReleaseSdl();
        }
    }

    private static void AcquireSdl()
    {
        lock (InitLock)
        {
            if (_activeWindows == 0 && SdlNative.Init(SdlNative.InitVideo) == 0)
            {
                var message = $"SDL_Init failed: {SdlNative.LastError()}";
                if (OperatingSystem.IsMacOS())
                    message += ". On macOS the window must be created on the process main thread; an await before window creation is the usual cause.";
                throw new InvalidOperationException(message);
            }
            _activeWindows++;
        }
    }

    private static void ReleaseSdl()
    {
        lock (InitLock)
        {
            if (_activeWindows > 0 && --_activeWindows == 0)
                SdlNative.Quit();
        }
    }

    private InputEvent? Translate(in SdlEvent sdlEvent)
    {
        if (sdlEvent.WindowId != 0 && sdlEvent.WindowId != _windowId)
            return null;

        switch (sdlEvent.Type)
        {
            case SdlEvent.KeyDown or SdlEvent.KeyUp:
                var key = SdlKeys.ToVirtualKey(sdlEvent.KeyScancode);
                return key == 0 ? null : new InputEvent(InputEventKind.Key, key, IsDown: sdlEvent.Type == SdlEvent.KeyDown,
                    Modifiers: SdlKeys.ToModifiers(sdlEvent.KeyModifiers), IsRepeat: sdlEvent.KeyRepeat != 0);
            case SdlEvent.MouseMotion:
                var density = PixelDensity();
                return _cursorMode == CursorMode.Locked
                    ? Pointer(InputEventKind.MouseDelta, x: sdlEvent.MotionXRel * density, y: sdlEvent.MotionYRel * density)
                    : Pointer(InputEventKind.MousePosition, x: sdlEvent.MotionX * density, y: sdlEvent.MotionY * density);
            case SdlEvent.WindowMouseLeave:
                return Pointer(InputEventKind.MousePosition, x: float.MinValue, y: float.MinValue);
            case SdlEvent.MouseButtonDown or SdlEvent.MouseButtonUp:
                var button = sdlEvent.Button switch { 1 => 0, 3 => 1, 2 => 2, 4 => 3, 5 => 4, _ => -1 };
                var buttonDensity = PixelDensity();
                return button < 0 ? null : Pointer(InputEventKind.MouseButton, button,
                    sdlEvent.ButtonX * buttonDensity, sdlEvent.ButtonY * buttonDensity, sdlEvent.Type == SdlEvent.MouseButtonDown);
            case SdlEvent.MouseWheel:
                var sign = sdlEvent.WheelDirection == 1 ? -1f : 1f;
                return Pointer(InputEventKind.MouseWheel, x: sign * sdlEvent.WheelX, y: sign * sdlEvent.WheelY);
            case SdlEvent.WindowFocusGained:
                return Pointer(InputEventKind.Focus, isDown: true);
            case SdlEvent.WindowFocusLost or SdlEvent.WindowMinimized:
                return Pointer(InputEventKind.Focus, isDown: false);
            default:
                return null;
        }
    }

    private float PixelDensity()
    {
        var density = SdlNative.GetWindowPixelDensity(_window);
        return density > 0 ? density : 1f;
    }

    private static InputEvent Pointer(InputEventKind kind, int code = 0, float x = 0, float y = 0, bool isDown = false) =>
        new(kind, code, x, y, isDown, SdlKeys.ToModifiers(SdlNative.GetModState()));
}
