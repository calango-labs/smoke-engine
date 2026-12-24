using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Platform;
using Smoke.Platform.Sdl;
using Smoke.Platform.Windows;
using System.Diagnostics;

namespace Smoke.Runtime;

/// <summary>Graphics-API-agnostic application callbacks. Preparation runs off the window and renderer thread.</summary>
public interface IRuntimeApplication<in TViewport>
    where TViewport : IViewportRenderer
{
    /// <summary>
    /// Optional hook called on the window thread immediately after the platform window is created.
    /// </summary>
    void OnWindowCreated(IApplicationWindow window) { }

    /// <summary>
    /// Optional CPU-only preparation executed on a background thread while the window is already visible and rendering
    /// the loading screen. Implementations must not call renderer methods here; use <see cref="Initialize(TViewport)"/> for GPU registration.
    /// </summary>
    void Prepare(Action<float> reportProgress) { }

    /// <summary>
    /// Optional asynchronous preparation invoked by <see cref="SmokeRuntime.RunAsync"/> on a worker thread
    /// while the window remains responsive and renders loading frames. Implementations must not call renderer
    /// methods off the window thread.
    /// </summary>
    ValueTask PrepareAsync(Action<float> reportProgress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Prepare(reportProgress);
        return ValueTask.CompletedTask;
    }

    void Initialize(TViewport renderer);

    /// <summary>Sample managed allocations on the window thread during update and render.</summary>
    bool MeasureFrameAllocations => false;

    /// <summary>Returns false to request an orderly shutdown.</summary>
    bool ProcessInput(TViewport renderer, in InputEvent input);

    /// <summary>Receives the synchronized per-frame keyboard and gamepad snapshots prior to <see cref="Update(TViewport, bool)"/>.</summary>
    void UpdateInput(KeyboardState keyboard, GamepadState gamepad) { }

    /// <summary>Updates application state. The drawable is unavailable while the window is minimized.</summary>
    void Update(TViewport renderer, bool drawable);

    /// <summary>Updates application state with the drawable size in pixels for screen-space layout.</summary>
    void Update(TViewport renderer, uint drawableWidth, uint drawableHeight) =>
        Update(renderer, drawableWidth != 0 && drawableHeight != 0);

    /// <summary>Commits resource changes staged by Update, on the renderer thread before rendering.</summary>
    void SynchronizeRenderResources(TViewport renderer) { }

    /// <summary>Runs after a successful present. Returns false to end the loop.</summary>
    bool OnPresented(IApplicationWindow window, TViewport renderer, RuntimeFrameTiming timing);

    /// <summary>Optional hook called before the renderer and window are disposed.</summary>
    void OnShutdown(TViewport renderer) { }

    /// <summary>Optional hook called on the window thread immediately before the platform window is disposed.</summary>
    void OnWindowDisposing() { }
}

/// <summary>Application callbacks bound to the default <see cref="VulkanViewportRenderer"/>.</summary>
public interface IRuntimeApplication : IRuntimeApplication<VulkanViewportRenderer>;

/// <summary>CPU wall time for the update and render calls in Stopwatch ticks.</summary>
public readonly record struct RuntimeFrameTiming(long UpdateTicks, long RenderTicks)
{
    public long UpdateAllocatedBytes { get; init; }
    public long RenderAllocatedBytes { get; init; }
}

/// <summary>Owns the platform event loop and viewport renderer for a running application.</summary>
/// <remarks>Windows uses a Win32 window and surface. macOS uses an SDL3 window and a Metal surface through MoltenVK.</remarks>
public static class SmokeRuntime
{
    private static void ValidateWindowArguments(string title, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
    }

    private static VulkanViewportRenderer CreateDefaultRenderer(
        VulkanSurfaceTarget surface,
        Action<string>? validationMessageHandler,
        RuntimeOptions? options) =>
        // The first scene uploads in steps behind the loading screen (VulkanViewportRenderer.SceneLoading).
        new(
            surface,
            validationMessageHandler: validationMessageHandler,
            validation: options?.VulkanValidation,
            pipelineCacheDirectory: options?.PipelineCacheDirectory)
        {
            DeferSceneUploads = true
        };

    private static IRuntimeWindow CreateWindow(string title, int width, int height, bool resizable) =>
        OperatingSystem.IsWindows()
            ? new Win32RuntimeWindow(title, width, height, resizable)
            : new SdlRuntimeWindow(title, width, height, resizable);

    private static void PumpLoadingFrame(IRuntimeWindow window, IViewportRenderer renderer, float progress, ref int loadingFrames)
    {
        renderer.SetExternalSceneLoading(true, progress);
        var (prepWidth, prepHeight) = window.GetDrawableSize();
        if (prepWidth > 0 && prepHeight > 0)
        {
            renderer.RenderFrame(prepWidth, prepHeight);
            loadingFrames++;
        }
        else
        {
            Thread.Sleep(16);
        }
    }

    public static ulong Run(string title, int width, int height, IRuntimeApplication<IViewportRenderer> application,
        Action<string>? validationMessageHandler = null, RuntimeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        return Run<VulkanViewportRenderer>(
            title,
            width,
            height,
            application,
            surface => CreateDefaultRenderer(surface, validationMessageHandler, options),
            options);
    }

    public static ulong Run(string title, int width, int height, IRuntimeApplication application,
        Action<string>? validationMessageHandler = null, RuntimeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        return Run(
            title,
            width,
            height,
            (IRuntimeApplication<VulkanViewportRenderer>)application,
            surface => CreateDefaultRenderer(surface, validationMessageHandler, options),
            options);
    }

    public static Task<ulong> RunAsync(string title, int width, int height, IRuntimeApplication<IViewportRenderer> application,
        Action<string>? validationMessageHandler = null, RuntimeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(application);
        return RunAsync<VulkanViewportRenderer>(
            title,
            width,
            height,
            application,
            surface => CreateDefaultRenderer(surface, validationMessageHandler, options),
            options,
            cancellationToken);
    }

    public static Task<ulong> RunAsync(string title, int width, int height, IRuntimeApplication application,
        Action<string>? validationMessageHandler = null, RuntimeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(application);
        return RunAsync(
            title,
            width,
            height,
            (IRuntimeApplication<VulkanViewportRenderer>)application,
            surface => CreateDefaultRenderer(surface, validationMessageHandler, options),
            options,
            cancellationToken);
    }

    public static async Task<ulong> RunAsync<TViewport>(
        string title,
        int width,
        int height,
        IRuntimeApplication<TViewport> application,
        Func<VulkanSurfaceTarget, TViewport> viewportFactory,
        RuntimeOptions? options = null,
        CancellationToken cancellationToken = default)
        where TViewport : IViewportRenderer
    {
        ValidateWindowArguments(title, width, height);
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(viewportFactory);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("The Smoke runtime supports Windows and macOS.");
        cancellationToken.ThrowIfCancellationRequested();

        Task? pendingPrepare = null;
        var closeRequested = false;
        ulong presentedFrames = 0;

        // Keep window and renderer creation, message pumping, rendering, and disposal synchronously on the calling thread.
        // We only await pendingPrepare after both native resources have been released so continuations without a
        // SynchronizationContext can never touch Win32, SDL3, or Vulkan objects off the owning thread.
        var logStartup = string.Equals(Environment.GetEnvironmentVariable("SMOKE_STARTUP_TIMING"), "1", StringComparison.Ordinal);
        var startupStart = Stopwatch.GetTimestamp();
        var resizable = options?.Resizable ?? true;

        using var loadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            presentedFrames = RunOnWindowThread();
        }
        finally
        {
            if (pendingPrepare is not null)
            {
                try
                {
                    loadCts.Cancel();
                }
                finally
                {
                    try
                    {
                        await pendingPrepare.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (loadCts.IsCancellationRequested)
                    {
                        // A window close is normal. Caller cancellation is propagated below.
                    }
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return presentedFrames;

        ulong RunOnWindowThread()
        {
            using var window = CreateWindow(title, width, height, resizable);
            application.OnWindowCreated(window);
            var applicationInitialized = false;
            try
            {
                if (options?.ShowWindow != false)
                    window.Show();
                var windowShownTimestamp = Stopwatch.GetTimestamp();
                using var renderer = viewportFactory(window.SurfaceTarget);
                if (options?.GraphicsMemoryBudget == true && renderer is IViewportRendererDiagnostics diagnostics)
                    diagnostics.EnableMemoryBudgetDiagnostics();

                var keyboard = new KeyboardState();
                var gamepad = new GamepadState();
                var lastHardwareGamepad = GamepadRawSnapshot.Disconnected;
                void Dispatch(InputEvent input)
                {
                    if (closeRequested || !applicationInitialized)
                        return;
                    keyboard.Process(in input);
                    gamepad.Process(in input);
                    closeRequested = !application.ProcessInput(renderer, in input);
                }
                Action<InputEvent> dispatchDelegate = Dispatch;
                window.SetInputHandler(dispatchDelegate);

                var prepareProgress = 0f;
                renderer.SetExternalSceneLoading(true, 0f);
                var prepareStart = Stopwatch.GetTimestamp();
                var loadingFrames = 0;
                pendingPrepare = Task.Run(async () =>
                    await application.PrepareAsync(p => Volatile.Write(ref prepareProgress, p), loadCts.Token), loadCts.Token);
                while (!pendingPrepare.IsCompleted)
                {
                    if (cancellationToken.IsCancellationRequested || window.IsCloseRequested || !window.PumpMessages())
                    {
                        closeRequested = true;
                        break;
                    }
                    PumpLoadingFrame(window, renderer, Volatile.Read(ref prepareProgress), ref loadingFrames);
                }

                if (closeRequested)
                    return renderer.PresentedFrameCount;

                var completed = pendingPrepare;
                pendingPrepare = null;
                completed.GetAwaiter().GetResult();
                var prepareEnd = Stopwatch.GetTimestamp();

                var initStart = Stopwatch.GetTimestamp();
                closeRequested = cancellationToken.IsCancellationRequested || window.IsCloseRequested || !window.PumpMessages();
                if (!closeRequested)
                {
                    application.Initialize(renderer);
                    applicationInitialized = true;
                }
                renderer.SetExternalSceneLoading(false, 1f);
                var initEnd = Stopwatch.GetTimestamp();

                if (logStartup)
                {
                    Console.WriteLine($"[startup] window.Show @ {Stopwatch.GetElapsedTime(startupStart, windowShownTimestamp).TotalMilliseconds:F1} ms | app.Prepare={Stopwatch.GetElapsedTime(prepareStart, prepareEnd).TotalMilliseconds:F1} ms (prepFrames={loadingFrames}) | app.Initialize={Stopwatch.GetElapsedTime(initStart, initEnd).TotalMilliseconds:F1} ms");
                }

                if (closeRequested)
                    return renderer.PresentedFrameCount;

                try
                {
                    return RunMainLoop(window, renderer, application, options, keyboard, gamepad,
                        ref lastHardwareGamepad, ref closeRequested, dispatchDelegate, logStartup, startupStart, ref loadingFrames, cancellationToken);
                }
                finally
                {
                    application.OnShutdown(renderer);
                }
            }
            finally
            {
                application.OnWindowDisposing();
            }
        }
    }

    public static ulong Run<TViewport>(
        string title,
        int width,
        int height,
        IRuntimeApplication<TViewport> application,
        Func<VulkanSurfaceTarget, TViewport> viewportFactory,
        RuntimeOptions? options = null)
        where TViewport : IViewportRenderer
    {
        ValidateWindowArguments(title, width, height);
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(viewportFactory);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("The Smoke runtime supports Windows and macOS.");

        var logStartup = string.Equals(Environment.GetEnvironmentVariable("SMOKE_STARTUP_TIMING"), "1", StringComparison.Ordinal);
        var startupStart = Stopwatch.GetTimestamp();

        using IRuntimeWindow window = CreateWindow(title, width, height, options?.Resizable ?? true);
        application.OnWindowCreated(window);
        try
        {
            if (options?.ShowWindow != false)
                window.Show();
            var windowShownTimestamp = Stopwatch.GetTimestamp();
            using var renderer = viewportFactory(window.SurfaceTarget);
            if (options?.GraphicsMemoryBudget == true && renderer is IViewportRendererDiagnostics diagnostics)
                diagnostics.EnableMemoryBudgetDiagnostics();

            var keyboard = new KeyboardState();
            var gamepad = new GamepadState();
            var lastHardwareGamepad = GamepadRawSnapshot.Disconnected;
            var closeRequested = false;
            var applicationInitialized = false;
            void Dispatch(InputEvent input)
            {
                if (closeRequested || !applicationInitialized)
                    return;
                keyboard.Process(in input);
                gamepad.Process(in input);
                closeRequested = !application.ProcessInput(renderer, in input);
            }
            Action<InputEvent> dispatchDelegate = Dispatch;
            window.SetInputHandler(dispatchDelegate);

            var prepareProgress = 0f;
            renderer.SetExternalSceneLoading(true, 0f);
            var prepareStart = Stopwatch.GetTimestamp();
            var prepareTask = Task.Run(() => application.Prepare(p => Volatile.Write(ref prepareProgress, p)));
            var loadingFrames = 0;
            try
            {
                while (!prepareTask.IsCompleted)
                {
                    if (window.IsCloseRequested || !window.PumpMessages())
                    {
                        closeRequested = true;
                        break;
                    }
                    PumpLoadingFrame(window, renderer, Volatile.Read(ref prepareProgress), ref loadingFrames);
                }
            }
            finally
            {
                // The application can be disposed as soon as Run exits. Its CPU work must finish first.
                prepareTask.GetAwaiter().GetResult();
            }
            var prepareEnd = Stopwatch.GetTimestamp();

            if (!closeRequested)
            {
                var initStart = Stopwatch.GetTimestamp();
                closeRequested = window.IsCloseRequested || !window.PumpMessages();
                if (!closeRequested)
                {
                    application.Initialize(renderer);
                    applicationInitialized = true;
                }
                renderer.SetExternalSceneLoading(false, 1f);
                var initEnd = Stopwatch.GetTimestamp();

                if (logStartup)
                {
                    Console.WriteLine($"[startup] window.Show @ {Stopwatch.GetElapsedTime(startupStart, windowShownTimestamp).TotalMilliseconds:F1} ms | app.Prepare={Stopwatch.GetElapsedTime(prepareStart, prepareEnd).TotalMilliseconds:F1} ms (prepFrames={loadingFrames}) | app.Initialize={Stopwatch.GetElapsedTime(initStart, initEnd).TotalMilliseconds:F1} ms");
                }
            }

            if (closeRequested)
                return renderer.PresentedFrameCount;

            try
            {
                return RunMainLoop(window, renderer, application, options, keyboard, gamepad,
                    ref lastHardwareGamepad, ref closeRequested, dispatchDelegate, logStartup, startupStart, ref loadingFrames, CancellationToken.None);
            }
            finally
            {
                if (applicationInitialized)
                    application.OnShutdown(renderer);
            }
        }
        finally
        {
            application.OnWindowDisposing();
        }
    }

    private static ulong RunMainLoop<TViewport>(
        IRuntimeWindow window,
        TViewport renderer,
        IRuntimeApplication<TViewport> application,
        RuntimeOptions? options,
        KeyboardState keyboard,
        GamepadState gamepad,
        ref GamepadRawSnapshot lastHardwareGamepad,
        ref bool closeRequested,
        Action<InputEvent> dispatchDelegate,
        bool logStartup,
        long startupStart,
        ref int loadingFrames,
        CancellationToken cancellationToken)
        where TViewport : IViewportRenderer
    {
        var scripted = options?.ScriptedInput is { } reader ? new ScriptedInput(reader) : null;
        var loggedFirstPresent = false;
        var measureBytes = application.MeasureFrameAllocations;
        while (!closeRequested && !cancellationToken.IsCancellationRequested && !window.IsCloseRequested)
        {
            // Scripted commands take the same path as native input, before the native events of the frame.
            while (scripted is not null && scripted.TryDequeue(out var command))
            {
                switch (command)
                {
                    case ScriptedCommand.Input input:
                        dispatchDelegate(input.Event);
                        break;
                    case ScriptedCommand.Resize resize:
                        window.Resize(resize.Width, resize.Height);
                        break;
                    case ScriptedCommand.Close:
                        closeRequested = true;
                        break;
                }
            }

            if (closeRequested || cancellationToken.IsCancellationRequested || window.IsCloseRequested || !window.PumpMessages())
                break;

            if (scripted is null)
            {
                var hardwareGamepad = window.PollGamepad();
                GamepadState.EmitDiff(in lastHardwareGamepad, in hardwareGamepad, dispatchDelegate);
                lastHardwareGamepad = hardwareGamepad;
                if (closeRequested || window.IsCloseRequested)
                    break;
            }

            var (drawableWidth, drawableHeight) = window.GetDrawableSize();
            if (renderer.IsLoadingScene)
            {
                // The first scene is still uploading: draw the loading frame and leave the application alone until it is done.
                renderer.RenderFrame(drawableWidth, drawableHeight);
                loadingFrames++;
                if (drawableWidth == 0 || drawableHeight == 0)
                    Thread.Sleep(16);
                continue;
            }
            var previousPresents = renderer.PresentedFrameCount;
            var beforeUpdate = measureBytes ? GC.GetAllocatedBytesForCurrentThread() : 0;
            var updateStart = Stopwatch.GetTimestamp();
            application.UpdateInput(keyboard, gamepad);
            application.Update(renderer, drawableWidth, drawableHeight);
            keyboard.EndFrame();
            gamepad.EndFrame();
            application.SynchronizeRenderResources(renderer);
            var beforeRender = measureBytes ? GC.GetAllocatedBytesForCurrentThread() : 0;
            var renderStart = Stopwatch.GetTimestamp();
            renderer.RenderFrame(drawableWidth, drawableHeight);
            var renderEnd = Stopwatch.GetTimestamp();
            var afterRender = measureBytes ? GC.GetAllocatedBytesForCurrentThread() : 0;

            if (renderer.PresentedFrameCount == previousPresents)
            {
                Thread.Sleep(16);
                continue;
            }

            if (logStartup && !loggedFirstPresent)
            {
                loggedFirstPresent = true;
                Console.WriteLine($"[startup] firstPresent @ {Stopwatch.GetElapsedTime(startupStart).TotalMilliseconds:F1} ms (loadingFrames={loadingFrames}, firstUpdate={Stopwatch.GetElapsedTime(updateStart, renderStart).TotalMilliseconds:F1} ms, firstRender={Stopwatch.GetElapsedTime(renderStart, renderEnd).TotalMilliseconds:F1} ms)");
                if (renderer is IPipelineCacheDiagnostics cacheDiagnostics)
                {
                    var cache = cacheDiagnostics.PipelineCacheDiagnostics;
                    var cacheMode = cache.CachePath is null ? "disabled" : cache.LoadedFromDisk ? "warm" : "cold";
                    var pipelineMs = Stopwatch.GetElapsedTime(0, cache.PipelineCreationTicks).TotalMilliseconds;
                    Console.WriteLine($"[startup] pipelineCache={cacheMode} loadedBytes={cache.LoadedBytes} pipelines={pipelineMs:F1} ms");
                }
            }

            var timing = new RuntimeFrameTiming(renderStart - updateStart, renderEnd - renderStart)
            {
                UpdateAllocatedBytes = beforeRender - beforeUpdate,
                RenderAllocatedBytes = afterRender - beforeRender
            };
            if (!application.OnPresented(window, renderer, timing))
                break;
        }

        return renderer.PresentedFrameCount;
    }

    /// <summary>The host's view of a platform window. The renderer is disposed before the window.</summary>
    private interface IRuntimeWindow : IApplicationWindow, IDisposable
    {
        VulkanSurfaceTarget SurfaceTarget { get; }
        bool IsCloseRequested { get; }
        void SetInputHandler(Action<InputEvent> handler);
        void Show();
        bool PumpMessages();
        GamepadRawSnapshot PollGamepad();
    }

    private sealed class Win32RuntimeWindow(string title, int width, int height, bool resizable) : IRuntimeWindow
    {
        private readonly WindowsApplicationWindow _window = new(title, width, height, resizable);
        private readonly WindowsXInputGamepad _gamepad = new();

        public VulkanSurfaceTarget SurfaceTarget => VulkanSurfaceTarget.Win32(_window.Handle, _window.ModuleHandle);
        public bool IsCloseRequested => _window.IsCloseRequested;
        public void SetInputHandler(Action<InputEvent> handler) => WindowsNativeWindow.SetInputHandler(_window.Handle, handler);
        public void Show() => _window.Show();
        public void Close() => _window.Close();
        public bool PumpMessages() => _window.PumpMessages();
        public GamepadRawSnapshot PollGamepad() => _gamepad.Poll();
        public (int Width, int Height) GetWindowSize() => _window.GetWindowSize();
        public (uint Width, uint Height) GetDrawableSize() => _window.GetDrawableSize();
        public void Resize(int width, int height) => _window.Resize(width, height);
        public void SetTitle(string title) => _window.SetTitle(title);
        public void SetCursorMode(CursorMode mode) => _window.SetCursorMode(mode);
        public void SetGamepadVibration(float leftMotor, float rightMotor) => _gamepad.SetVibration(leftMotor, rightMotor);

        public void Dispose()
        {
            _gamepad.Dispose();
            _window.Dispose();
        }
    }

    private sealed class SdlRuntimeWindow(string title, int width, int height, bool resizable) : IRuntimeWindow
    {
        private readonly SdlApplicationWindow _window = new(title, width, height, resizable);
        private readonly SdlGamepad _gamepad = new();
        private Action<InputEvent>? _handler;

        public VulkanSurfaceTarget SurfaceTarget => VulkanSurfaceTarget.Metal(_window.MetalLayer);
        public bool IsCloseRequested => _window.IsCloseRequested;
        public void SetInputHandler(Action<InputEvent> handler) => _handler = handler;
        public void Show() => _window.Show();
        public void Close() => _window.Close();
        public bool PumpMessages() => _window.PumpEvents(_handler);
        public GamepadRawSnapshot PollGamepad() => _gamepad.Poll();
        public (int Width, int Height) GetWindowSize() => _window.GetWindowSize();
        public (uint Width, uint Height) GetDrawableSize() => _window.GetDrawableSize();
        public void Resize(int width, int height) => _window.Resize(width, height);
        public void SetTitle(string title) => _window.SetTitle(title);
        public void SetCursorMode(CursorMode mode) => _window.SetCursorMode(mode);
        public void SetGamepadVibration(float leftMotor, float rightMotor) => _gamepad.SetVibration(leftMotor, rightMotor);

        public void Dispose()
        {
            _gamepad.Dispose();
            _window.Dispose();
        }
    }
}
