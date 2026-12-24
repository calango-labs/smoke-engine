using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Platform;
using Smoke.Platform.Sdl;
using Smoke.Platform.Windows;
using System.Diagnostics;

namespace Smoke.Runtime;

/// <summary>Graphics-API-agnostic application callbacks. Only <see cref="Prepare"/> runs off the window and renderer thread.</summary>
public interface IRuntimeApplication<in TViewport>
    where TViewport : IViewportRenderer
{
    /// <summary>
    /// Optional CPU-only preparation executed on a background thread while the window is already visible and rendering
    /// the loading screen. Implementations must not call renderer methods here; use <see cref="Initialize(TViewport)"/> for GPU registration.
    /// </summary>
    void Prepare(Action<float> reportProgress) { }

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
    public static ulong Run(string title, int width, int height, IRuntimeApplication<IViewportRenderer> application,
        Action<string>? validationMessageHandler = null, RuntimeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        return Run<VulkanViewportRenderer>(
            title,
            width,
            height,
            application,
            // The first scene uploads in steps behind the loading screen (VulkanViewportRenderer.SceneLoading).
            surface => new VulkanViewportRenderer(
                surface,
                validationMessageHandler: validationMessageHandler,
                validation: options?.VulkanValidation,
                pipelineCacheDirectory: options?.PipelineCacheDirectory)
            {
                DeferSceneUploads = true
            },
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
            // The first scene uploads in steps behind the loading screen (VulkanViewportRenderer.SceneLoading).
            surface => new VulkanViewportRenderer(
                surface,
                validationMessageHandler: validationMessageHandler,
                validation: options?.VulkanValidation,
                pipelineCacheDirectory: options?.PipelineCacheDirectory)
            {
                DeferSceneUploads = true
            },
            options);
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
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(viewportFactory);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("The Smoke runtime supports Windows and macOS.");

        var logStartup = string.Equals(Environment.GetEnvironmentVariable("SMOKE_STARTUP_TIMING"), "1", StringComparison.Ordinal);
        var startupStart = Stopwatch.GetTimestamp();

        using IRuntimeWindow window = OperatingSystem.IsWindows()
            ? new Win32RuntimeWindow(title, width, height)
            : new SdlRuntimeWindow(title, width, height);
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
                if (!window.PumpMessages())
                {
                    closeRequested = true;
                    break;
                }
                renderer.SetExternalSceneLoading(true, Volatile.Read(ref prepareProgress));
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
        }
        finally
        {
            // The application can be disposed as soon as Run exits. Its CPU work must finish first.
            prepareTask.GetAwaiter().GetResult();
        }
        var prepareEnd = Stopwatch.GetTimestamp();

        var initStart = Stopwatch.GetTimestamp();
        closeRequested = closeRequested || !window.PumpMessages();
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
        var scripted = options?.ScriptedInput is { } reader ? new ScriptedInput(reader) : null;
        var loggedFirstPresent = false;

        try
        {
            var measureBytes = application.MeasureFrameAllocations;
            while (!closeRequested)
            {
                // Scripted commands take the same path as native input, before the native events of the frame.
                while (scripted is not null && scripted.TryDequeue(out var command))
                {
                    switch (command)
                    {
                        case ScriptedCommand.Input input:
                            Dispatch(input.Event);
                            break;
                        case ScriptedCommand.Resize resize:
                            window.Resize(resize.Width, resize.Height);
                            break;
                        case ScriptedCommand.Close:
                            closeRequested = true;
                            break;
                    }
                }

                if (closeRequested || !window.PumpMessages())
                    break;

                if (scripted is null)
                {
                    var hardwareGamepad = window.PollGamepad();
                    GamepadState.EmitDiff(in lastHardwareGamepad, in hardwareGamepad, dispatchDelegate);
                    lastHardwareGamepad = hardwareGamepad;
                    if (closeRequested)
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
                    if (renderer is VulkanViewportRenderer vulkanRenderer)
                    {
                        var cache = vulkanRenderer.PipelineCacheStats;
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
        }
        finally
        {
            if (applicationInitialized)
                application.OnShutdown(renderer);
        }

        return renderer.PresentedFrameCount;
    }

    /// <summary>The host's view of a platform window. The renderer is disposed before the window.</summary>
    private interface IRuntimeWindow : IApplicationWindow, IDisposable
    {
        VulkanSurfaceTarget SurfaceTarget { get; }
        void SetInputHandler(Action<InputEvent> handler);
        void Show();
        bool PumpMessages();
        GamepadRawSnapshot PollGamepad();
        (uint Width, uint Height) GetDrawableSize();
        void Resize(int width, int height);
    }

    private sealed class Win32RuntimeWindow(string title, int width, int height) : IRuntimeWindow
    {
        private readonly WindowsApplicationWindow _window = new(title, width, height);
        private readonly WindowsXInputGamepad _gamepad = new();

        public VulkanSurfaceTarget SurfaceTarget => VulkanSurfaceTarget.Win32(_window.Handle, _window.ModuleHandle);
        public void SetInputHandler(Action<InputEvent> handler) => WindowsNativeWindow.SetInputHandler(_window.Handle, handler);
        public void Show() => _window.Show();
        public bool PumpMessages() => _window.PumpMessages();
        public GamepadRawSnapshot PollGamepad() => _gamepad.Poll();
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

    private sealed class SdlRuntimeWindow(string title, int width, int height) : IRuntimeWindow
    {
        private readonly SdlApplicationWindow _window = new(title, width, height);
        private readonly SdlGamepad _gamepad = new();
        private Action<InputEvent>? _handler;

        public VulkanSurfaceTarget SurfaceTarget => VulkanSurfaceTarget.Metal(_window.MetalLayer);
        public void SetInputHandler(Action<InputEvent> handler) => _handler = handler;
        public void Show() => _window.Show();
        public bool PumpMessages() => _window.PumpEvents(_handler);
        public GamepadRawSnapshot PollGamepad() => _gamepad.Poll();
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
