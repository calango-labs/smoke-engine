using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Platform.Windows;

/// <summary>Owns a top-level HWND and pumps messages on its creating thread.</summary>
public sealed unsafe partial class WindowsApplicationWindow : IApplicationWindow, IDisposable
{
    private const string ClassName = "Smoke.ApplicationWindow";
    private const uint OverlappedWindow = 0x00CF0000;
    private const uint ThickFrame = 0x00040000;
    private const uint MaximizeBox = 0x00010000;
    private const uint PopupWindow = 0x80000000;
    private const int SystemMetricScreenWidth = 0;
    private const int SystemMetricScreenHeight = 1;
    private const int UseDefaultPosition = unchecked((int)0x80000000);
    private const uint CloseMessage = 0x0010;
    private const uint QuitMessage = 0x0012;
    private const uint RemoveMessage = 1;
    private const int ShowNormal = 1;
    private static readonly Lock ClassRegistrationLock = new();
    private static int _registeredWindowCount;
    private static bool _dpiAwarenessRequested;
    private CursorMode _cursorMode = CursorMode.Normal;
    private readonly uint _windowStyle;
    private volatile bool _closeRequested;
    private int _clientWidth;
    private int _clientHeight;

    public WindowsApplicationWindow(string title, int width, int height, bool resizable = true)
    {
        EnsurePerMonitorDpiAwareness();
        ModuleHandle = WindowsNativeWindow.GetCurrentModule();
        AcquireWindowClass(ModuleHandle);
        try
        {
            var screenWidth = GetSystemMetrics(SystemMetricScreenWidth);
            var screenHeight = GetSystemMetrics(SystemMetricScreenHeight);
            var borderless = screenWidth > 0 && screenHeight > 0 && width >= screenWidth && height >= screenHeight;
            _windowStyle = borderless
                ? PopupWindow
                : resizable
                    ? OverlappedWindow
                    : OverlappedWindow & ~(ThickFrame | MaximizeBox);
            _clientWidth = width;
            _clientHeight = height;
            var (outerWidth, outerHeight) = borderless ? (width, height) : ComputeOuterSize(width, height, _windowStyle);
            var posX = borderless ? 0 : UseDefaultPosition;
            var posY = borderless ? 0 : UseDefaultPosition;
            Handle = WindowsNativeWindow.CreateWindowEx(0, ClassName, title, _windowStyle,
                posX, posY, outerWidth, outerHeight, 0, 0, ModuleHandle, 0);
            if (Handle == 0)
                throw new InvalidOperationException($"CreateWindowExW failed with Win32 error {Marshal.GetLastPInvokeError()}.");
        }
        catch
        {
            ReleaseWindowClass(ModuleHandle);
            throw;
        }
    }

    public nint Handle { get; private set; }
    public nint ModuleHandle { get; }
    public bool IsCloseRequested => _closeRequested;

    public void Show() => ShowWindow(Handle, ShowNormal);

    public void Close()
    {
        if (Handle != 0)
            _closeRequested = true;
    }

    public void SetTitle(string title)
    {
        ObjectDisposedException.ThrowIf(Handle == 0, this);
        if (SetWindowText(Handle, title) == 0)
            throw new InvalidOperationException($"SetWindowTextW failed with Win32 error {Marshal.GetLastPInvokeError()}.");
    }

    /// <summary>Sets the client area size without moving, reordering or activating the window.</summary>
    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(Handle == 0, this);
        var (outerWidth, outerHeight) = ComputeOuterSize(width, height, _windowStyle);
        const uint flags = 0x0002 | 0x0004 | 0x0010; // SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE
        if (SetWindowPos(Handle, 0, 0, 0, outerWidth, outerHeight, flags) == 0)
            throw new InvalidOperationException($"SetWindowPos failed with Win32 error {Marshal.GetLastPInvokeError()}.");
        _clientWidth = width;
        _clientHeight = height;
    }

    public void SetCursorMode(CursorMode mode)
    {
        ObjectDisposedException.ThrowIf(Handle == 0, this);
        if (_cursorMode == mode)
            return;
        _cursorMode = mode;
        WindowsNativeWindow.SetRelativeMouse(Handle, mode == CursorMode.Locked);
        if (mode == CursorMode.Locked)
        {
            if (GetClientRect(Handle, out var rect) != 0)
            {
                var topLeft = new NativePoint { X = rect.Left, Y = rect.Top };
                var bottomRight = new NativePoint { X = rect.Right, Y = rect.Bottom };
                ClientToScreen(Handle, ref topLeft);
                ClientToScreen(Handle, ref bottomRight);
                var screenRect = new NativeRect { Left = topLeft.X, Top = topLeft.Y, Right = bottomRight.X, Bottom = bottomRight.Y };
                ClipCursor(in screenRect);
            }
            ShowCursor(0);
        }
        else
        {
            ClipCursor(0);
            ShowCursor(1);
        }
    }

    public (int Width, int Height) GetWindowSize() => (_clientWidth, _clientHeight);

    public (uint Width, uint Height) GetDrawableSize()
    {
        if (IsIconic(Handle) != 0)
            return default;
        var size = WindowsNativeWindow.GetClientSize(Handle);
        if (size.Width > 0 && size.Height > 0)
        {
            _clientWidth = (int)size.Width;
            _clientHeight = (int)size.Height;
        }
        return size;
    }

    public bool PumpMessages()
    {
        if (_closeRequested)
            return false;
        while (PeekMessage(out var message, 0, 0, 0, RemoveMessage) != 0)
        {
            if (message.Id == QuitMessage)
            {
                _closeRequested = true;
                return false;
            }
            TranslateMessage(in message);
            DispatchMessage(in message);
            WindowsNativeWindow.ThrowIfPendingCallbackException();
            if (_closeRequested)
                return false;
        }
        return !_closeRequested;
    }

    public void Dispose()
    {
        if (Handle == 0)
            return;

        if (_cursorMode == CursorMode.Locked)
            SetCursorMode(CursorMode.Normal);
        WindowsNativeWindow.RemoveInputHandler(Handle);
        WindowsNativeWindow.Destroy(Handle);
        Handle = 0;
        ReleaseWindowClass(ModuleHandle);
    }

    private static void AcquireWindowClass(nint moduleHandle)
    {
        lock (ClassRegistrationLock)
        {
            if (_registeredWindowCount == 0)
            {
                fixed (char* className = ClassName)
                {
                    var windowClass = new NativeWindowClass
                    {
                        Procedure = &WindowProcedure,
                        Instance = moduleHandle,
                        Cursor = LoadCursor(0, 32512),
                        ClassName = className
                    };
                    if (RegisterClass(&windowClass) == 0)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        // ERROR_CLASS_ALREADY_EXISTS (1410) is benign if another registration survived.
                        if (error != 1410)
                            throw new InvalidOperationException($"RegisterClassW failed with Win32 error {error}.");
                    }
                }
            }
            _registeredWindowCount++;
        }
    }

    private static void ReleaseWindowClass(nint moduleHandle)
    {
        lock (ClassRegistrationLock)
        {
            if (_registeredWindowCount > 0 && --_registeredWindowCount == 0)
                UnregisterClass(ClassName, moduleHandle);
        }
    }

    private static void EnsurePerMonitorDpiAwareness()
    {
        if (_dpiAwarenessRequested)
            return;
        _dpiAwarenessRequested = true;
        // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 (-4) lets high-DPI displays render at native physical pixels.
        _ = SetProcessDpiAwarenessContext((nint)(-4));
    }

    private static (int Width, int Height) ComputeOuterSize(int clientWidth, int clientHeight, uint style)
    {
        var rect = new NativeRect { Left = 0, Top = 0, Right = clientWidth, Bottom = clientHeight };
        if (AdjustWindowRectEx(ref rect, style, 0, 0) != 0)
            return (rect.Right - rect.Left, rect.Bottom - rect.Top);
        return (clientWidth, clientHeight);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WindowProcedure(nint handle, uint message, nuint wParam, nint lParam)
    {
        if (message != CloseMessage)
            return DefWindowProc(handle, message, wParam, lParam);

        // The host releases the Vulkan surface before destroying the HWND.
        PostQuitMessage(0);
        return 0;
    }

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassW", SetLastError = true)]
    private static partial ushort RegisterClass(NativeWindowClass* windowClass);

    [LibraryImport("user32.dll", EntryPoint = "UnregisterClassW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int UnregisterClass(string className, nint instance);

    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static partial nint LoadCursor(nint instance, nint name);

    [LibraryImport("user32.dll")]
    private static partial int ShowWindow(nint handle, int command);

    [LibraryImport("user32.dll")]
    private static partial int IsIconic(nint handle);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int SetWindowPos(nint handle, nint insertAfter, int x, int y, int width, int height, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowTextW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int SetWindowText(nint handle, string title);

    [LibraryImport("user32.dll", EntryPoint = "PeekMessageW")]
    private static partial int PeekMessage(out NativeMessage message, nint handle, uint minimum, uint maximum, uint remove);

    [LibraryImport("user32.dll")]
    private static partial int TranslateMessage(in NativeMessage message);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static partial nint DispatchMessage(in NativeMessage message);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial nint DefWindowProc(nint handle, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int exitCode);

    [LibraryImport("user32.dll")]
    private static partial int AdjustWindowRectEx(ref NativeRect rect, uint style, int menu, uint extendedStyle);

    [LibraryImport("user32.dll")]
    private static partial int GetClientRect(nint handle, out NativeRect rect);

    [LibraryImport("user32.dll")]
    private static partial int ClientToScreen(nint handle, ref NativePoint point);

    [LibraryImport("user32.dll")]
    private static partial int ClipCursor(in NativeRect rect);

    [LibraryImport("user32.dll")]
    private static partial int ClipCursor(nint nullRect);

    [LibraryImport("user32.dll")]
    private static partial int ShowCursor(int show);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial int SetProcessDpiAwarenessContext(nint value);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeWindowClass
    {
        public uint Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> Procedure;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public char* MenuName;
        public char* ClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }
}
