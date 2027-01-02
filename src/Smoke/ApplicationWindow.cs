using Smoke.Extensions;
using Smoke.Platform;

namespace Smoke;

/// <summary>
/// High-level facade over the application window. Cached dimensions avoid native queries per frame
/// and mutating operations enforce creating-thread affinity while attached to a platform window.
/// </summary>
public sealed class ApplicationWindow
{
    private readonly Lock _sync = new();
    private IApplicationWindow? _nativeWindow;
    private int _ownerThreadId;
    private string _title;
    private string _appliedTitle;
    private volatile bool _deferNativeMutations;
    private bool _hasPendingResize;
    private bool _closeForwarded;
    private CursorMode _cursorMode;
    private CursorMode _appliedCursorMode;
    private bool _disposed;

    internal ApplicationWindow(WindowConfiguration configuration)
    {
        _title = configuration.Title;
        _appliedTitle = configuration.Title;
        RequestedWidth = configuration.Width;
        RequestedHeight = configuration.Height;
        Width = configuration.Width;
        Height = configuration.Height;
        FramebufferWidth = configuration.Width;
        FramebufferHeight = configuration.Height;
        IsResizable = configuration.Resizable;
    }

    /// <summary>The window title. Cannot be empty.
    /// Set it from the thread that created the window. A title set during loading is applied when loading ends.</summary>
    public string Title
    {
        get => _title;
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            ThrowIfDisposed();
            if (_deferNativeMutations)
            {
                lock (_sync)
                {
                    if (_deferNativeMutations)
                    {
                        _title = value;
                        return;
                    }
                }
            }
            ThrowIfWrongThread();
            if (string.Equals(_title, value, StringComparison.Ordinal))
                return;

            _title = value;
            if (_nativeWindow is not null)
            {
                _nativeWindow.SetTitle(value);
                _appliedTitle = value;
            }
        }
    }

    /// <summary>How the pointer behaves over the window. Lock it for mouse look.
    /// Set it from the thread that created the window. A mode set during loading is applied when loading ends.</summary>
    public CursorMode CursorMode
    {
        get => _cursorMode;
        set
        {
            ThrowIfDisposed();
            if (!Enum.IsDefined(value))
                throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown cursor mode.");
            if (_deferNativeMutations)
            {
                lock (_sync)
                {
                    if (_deferNativeMutations)
                    {
                        _cursorMode = value;
                        return;
                    }
                }
            }
            ThrowIfWrongThread();
            _cursorMode = value;
            ApplyCursorMode();
        }
    }

    /// <summary>Sets the strength of both gamepad motors, from 0 to 1, until the next call. Does nothing without a window or gamepad.
    /// Call it from the thread that created the window.</summary>
    public void SetGamepadVibration(float leftMotor, float rightMotor)
    {
        ArgumentOutOfRangeException.ThrowIfNotInRange(leftMotor, 0f, 1f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(rightMotor, 0f, 1f);
        ThrowIfDisposed();
        ThrowIfWrongThread();
        _nativeWindow?.SetGamepadVibration(leftMotor, rightMotor);
    }

    /// <summary>Width of the window content in the units of <see cref="Resize"/>. These are points on macOS and pixels on Windows. Use <see cref="FramebufferWidth"/> for UI.</summary>
    public int Width { get; private set; }

    /// <summary>Height of the window content in the units of <see cref="Resize"/>. These are points on macOS and pixels on Windows. Use <see cref="FramebufferHeight"/> for UI.</summary>
    public int Height { get; private set; }

    /// <summary>Most recently requested logical window width.</summary>
    public int RequestedWidth { get; private set; }

    /// <summary>Most recently requested logical window height.</summary>
    public int RequestedHeight { get; private set; }

    /// <summary>Width of the drawn image in pixels. Lay out and scale UI with the framebuffer size. Pointer positions in <see cref="InputEvent"/> use the same pixels.</summary>
    public int FramebufferWidth { get; private set; }

    /// <summary>Height of the drawn image in pixels. Lay out and scale UI with the framebuffer size. Pointer positions in <see cref="InputEvent"/> use the same pixels.</summary>
    public int FramebufferHeight { get; private set; }

    /// <summary>Whether the user can resize the window. Set through <see cref="WindowOptions.Resizable"/>.</summary>
    public bool IsResizable { get; }
    /// <summary>Whether <see cref="Close"/> has been called.</summary>
    public bool IsCloseRequested { get; private set; }
    internal bool IsAttached => _nativeWindow is not null;

    /// <summary>Requests a new logical window size. Enforces thread affinity while attached.</summary>
    public void Resize(int width, int height)
    {
        ThrowIfDisposed();
        if (width is < WindowOptions.MinDimension or > WindowOptions.MaxDimension)
            throw new ArgumentOutOfRangeException(nameof(width), width,
                $"Window width must be between {WindowOptions.MinDimension} and {WindowOptions.MaxDimension}.");
        if (height is < WindowOptions.MinDimension or > WindowOptions.MaxDimension)
            throw new ArgumentOutOfRangeException(nameof(height), height,
                $"Window height must be between {WindowOptions.MinDimension} and {WindowOptions.MaxDimension}.");

        if (_deferNativeMutations)
        {
            lock (_sync)
            {
                if (_deferNativeMutations)
                {
                    if (RequestedWidth == width && RequestedHeight == height)
                        return;
                    RequestedWidth = width;
                    RequestedHeight = height;
                    _hasPendingResize = true;
                    return;
                }
            }
        }

        ThrowIfWrongThread();
        if (RequestedWidth == width && RequestedHeight == height)
            return;

        RequestedWidth = width;
        RequestedHeight = height;
        if (_nativeWindow is not null)
        {
            _nativeWindow.Resize(width, height);
        }
        else
        {
            Width = width;
            Height = height;
            FramebufferWidth = width;
            FramebufferHeight = height;
            _hasPendingResize = true;
        }
    }

    /// <summary>Requests an orderly shutdown of the application window.</summary>
    public void Close()
    {
        if (_disposed)
            return;

        if (_deferNativeMutations)
        {
            IApplicationWindow? nativeToClose = null;
            var handled = false;
            lock (_sync)
            {
                if (_deferNativeMutations)
                {
                    handled = true;
                    if (!IsCloseRequested)
                    {
                        IsCloseRequested = true;
                        if (_nativeWindow is not null && !_closeForwarded)
                        {
                            _closeForwarded = true;
                            nativeToClose = _nativeWindow;
                        }
                    }
                }
            }

            if (handled)
            {
                nativeToClose?.Close();
                return;
            }
        }

        ThrowIfWrongThread();
        if (IsCloseRequested)
            return;

        IsCloseRequested = true;
        if (_nativeWindow is not null && !_closeForwarded)
        {
            _closeForwarded = true;
            _nativeWindow.Close();
        }
    }

    internal void BeginPrepare()
    {
        lock (_sync)
            _deferNativeMutations = true;
    }

    internal void EndPrepareAndFlush()
    {
        IApplicationWindow? nativeWindow;
        string? titleToApply = null;
        int resizeWidth = 0;
        int resizeHeight = 0;
        bool hasResize = false;
        bool closeToApply = false;

        lock (_sync)
        {
            _deferNativeMutations = false;
            nativeWindow = _nativeWindow;
            if (nativeWindow is not null)
            {
                if (!string.Equals(_title, _appliedTitle, StringComparison.Ordinal))
                    titleToApply = _title;
                if (_hasPendingResize)
                {
                    resizeWidth = RequestedWidth;
                    resizeHeight = RequestedHeight;
                    hasResize = true;
                    _hasPendingResize = false;
                }
                if (IsCloseRequested && !_closeForwarded)
                {
                    _closeForwarded = true;
                    closeToApply = true;
                }
            }
        }

        if (nativeWindow is null)
            return;

        if (titleToApply is not null)
        {
            nativeWindow.SetTitle(titleToApply);
            _appliedTitle = titleToApply;
        }
        if (hasResize)
            nativeWindow.Resize(resizeWidth, resizeHeight);
        ApplyCursorMode();
        if (closeToApply)
            nativeWindow.Close();
    }

    internal void Attach(IApplicationWindow nativeWindow)
    {
        ArgumentNullException.ThrowIfNull(nativeWindow);
        ThrowIfDisposed();
        _nativeWindow = nativeWindow;
        _ownerThreadId = Environment.CurrentManagedThreadId;

        if (!string.Equals(_title, _appliedTitle, StringComparison.Ordinal))
        {
            nativeWindow.SetTitle(_title);
            _appliedTitle = _title;
        }

        if (_hasPendingResize)
        {
            nativeWindow.Resize(RequestedWidth, RequestedHeight);
            _hasPendingResize = false;
        }
        ApplyCursorMode();

        var windowSize = nativeWindow.GetWindowSize();
        if (windowSize.Width > 0 && windowSize.Height > 0)
        {
            Width = windowSize.Width;
            Height = windowSize.Height;
        }

        var drawableSize = nativeWindow.GetDrawableSize();
        if (drawableSize.Width > 0 && drawableSize.Height > 0)
        {
            FramebufferWidth = (int)drawableSize.Width;
            FramebufferHeight = (int)drawableSize.Height;
        }

        if (IsCloseRequested && !_closeForwarded)
        {
            _closeForwarded = true;
            nativeWindow.Close();
        }
    }

    internal void SyncSize(uint drawableWidth, uint drawableHeight)
    {
        if (drawableWidth > 0 && drawableHeight > 0)
        {
            FramebufferWidth = (int)drawableWidth;
            FramebufferHeight = (int)drawableHeight;
        }

        if (_nativeWindow is not null)
        {
            var windowSize = _nativeWindow.GetWindowSize();
            if (windowSize.Width > 0 && windowSize.Height > 0)
            {
                if (Width != windowSize.Width || Height != windowSize.Height)
                {
                    Width = windowSize.Width;
                    Height = windowSize.Height;
                    RequestedWidth = windowSize.Width;
                    RequestedHeight = windowSize.Height;
                }
                return;
            }
        }

        if (drawableWidth > 0 && drawableHeight > 0)
        {
            Width = (int)drawableWidth;
            Height = (int)drawableHeight;
        }
    }

    internal void FlushTitle(IApplicationWindow nativeWindow)
    {
        if (!string.Equals(_title, _appliedTitle, StringComparison.Ordinal))
        {
            nativeWindow.SetTitle(_title);
            _appliedTitle = _title;
        }
    }

    private void ApplyCursorMode()
    {
        if (_nativeWindow is null || _cursorMode == _appliedCursorMode)
            return;
        _nativeWindow.SetCursorMode(_cursorMode);
        _appliedCursorMode = _cursorMode;
    }

    internal void Detach()
    {
        lock (_sync)
            _deferNativeMutations = false;
        _nativeWindow = null;
        _ownerThreadId = 0;
    }

    internal void MarkDisposed()
    {
        lock (_sync)
            _deferNativeMutations = false;
        _disposed = true;
        _nativeWindow = null;
        _ownerThreadId = 0;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void ThrowIfWrongThread()
    {
        if (_nativeWindow is not null && Environment.CurrentManagedThreadId != _ownerThreadId)
            throw new InvalidOperationException(
                "Window operations must be called on the thread that created the platform window.");
    }
}
