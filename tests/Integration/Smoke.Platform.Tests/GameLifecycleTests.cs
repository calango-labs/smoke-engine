using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.Persistence;
using Smoke.Runtime;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GameLifecycleTests
{
    private sealed class ShortcutGame : Game
    {
        public int Restarts;
        public bool Consume = true;

        protected override void Update(float deltaTime) { }
        protected override void Restart() => Restarts++;
        protected internal override bool HandleInput(in InputEvent input) => Consume;
    }

    [Fact]
    public void ConsumedEventsSkipWindowShortcuts()
    {
        var game = new ShortcutGame();
        using var window = new GameWindow(game);
        var renderer = new ApplicationWindowTests.NullViewportRenderer();
        var restart = new InputEvent(InputEventKind.Key, (int)KeyCode.R, IsDown: true);
        var escape = new InputEvent(InputEventKind.Key, (int)KeyCode.Escape, IsDown: true);

        Assert.True(window.ProcessInput(renderer, restart));
        Assert.True(window.ProcessInput(renderer, escape));
        Assert.False(window.Window.IsCloseRequested);
        Assert.Equal(0, game.Restarts);

        game.Consume = false;
        Assert.True(window.ProcessInput(renderer, restart));
        Assert.Equal(1, game.Restarts);
        Assert.False(window.ProcessInput(renderer, escape));
        Assert.True(window.Window.IsCloseRequested);
    }

    private sealed class OrderingGame : Game
    {
        public List<string> Log { get; } = [];
        public Func<CancellationToken, ValueTask>? OnLoadAsync;
        public Action? OnLoad;
        public Action? OnUnload;

        protected override void Load()
        {
            Log.Add("Load");
            OnLoad?.Invoke();
        }

        protected override ValueTask LoadAsync(CancellationToken cancellationToken)
        {
            Log.Add("LoadAsync");
            return OnLoadAsync is not null ? OnLoadAsync(cancellationToken) : base.LoadAsync(cancellationToken);
        }

        protected override void Update(float deltaTime) => Log.Add("Update");

        protected override void Unload()
        {
            Log.Add("Unload");
            OnUnload?.Invoke();
        }

        protected override ValueTask UnloadAsync(CancellationToken cancellationToken)
        {
            Log.Add("UnloadAsync");
            return base.UnloadAsync(cancellationToken);
        }
    }

    private sealed class AsyncOnlyGame : Game
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int LoadCalls;
        public int UnloadCalls;

        public void Complete() => _gate.TrySetResult();

        protected override void Load() => LoadCalls++;

        protected override async ValueTask LoadAsync(CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => _gate.TrySetCanceled(cancellationToken));
            await _gate.Task;
        }

        protected override void Update(float deltaTime) { }

        protected override async ValueTask UnloadAsync(CancellationToken cancellationToken)
        {
            await Task.Yield();
            UnloadCalls++;
        }
    }

    private sealed class SyncCompletedLoadAsyncGame : Game
    {
        public int SyncLoadCalls;
        public int AsyncLoadCalls;
        public int SyncUnloadCalls;
        public int AsyncUnloadCalls;

        protected override void Load() => SyncLoadCalls++;

        protected override ValueTask LoadAsync(CancellationToken cancellationToken)
        {
            AsyncLoadCalls++;
            return ValueTask.CompletedTask;
        }

        protected override void Update(float deltaTime) { }

        protected override void Unload() => SyncUnloadCalls++;

        protected override ValueTask UnloadAsync(CancellationToken cancellationToken)
        {
            AsyncUnloadCalls++;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void SyncGameRunsLoadUpdateUnloadInOrderAndDoesNotDuplicateDispose()
    {
        var game = new OrderingGame();
        var window = new GameWindow(game);
        window.Step(1d / 60, Vector3.Zero);
        window.Dispose();
        window.Dispose();

        Assert.Equal(["Load", "Update", "Unload"], game.Log);
    }

    [Fact]
    public async Task AsyncCreationAndDisposalUseCompletedAsyncOverrides()
    {
        var game = new SyncCompletedLoadAsyncGame();
        await using (await GameWindow.CreateAsync(game, cancellationToken: TestContext.Current.CancellationToken))
        {
            Assert.Equal(1, game.AsyncLoadCalls);
            Assert.Equal(0, game.SyncLoadCalls);
        }

        Assert.Equal(1, game.AsyncUnloadCalls);
        Assert.Equal(0, game.SyncUnloadCalls);
    }

    [Fact]
    public async Task TrulyAsyncLoadAndUnloadCompleteDeterministically()
    {
        var game = new AsyncOnlyGame();
        var createTask = GameWindow.CreateAsync(game, cancellationToken: TestContext.Current.CancellationToken).AsTask();
        Assert.False(createTask.IsCompleted);

        game.Complete();
        var window = await createTask;
        Assert.Equal(0, game.LoadCalls);

        await window.DisposeAsync();
        await window.DisposeAsync();
        Assert.Equal(1, game.UnloadCalls);
    }

    [Fact]
    public void SyncLifecycleNeverStartsAsyncOverrides()
    {
        var game = new SyncCompletedLoadAsyncGame();
        using (new GameWindow(game))
            Assert.Equal(1, game.SyncLoadCalls);

        Assert.Equal(1, game.SyncUnloadCalls);
        Assert.Equal(0, game.AsyncLoadCalls);
        Assert.Equal(0, game.AsyncUnloadCalls);
    }

    [Fact]
    public async Task ExceptionsPropagateAndResourcesAreDisposed()
    {
        var syncGame = new OrderingGame { OnLoad = () => throw new InvalidOperationException("sync boom") };
        var syncError = Assert.Throws<InvalidOperationException>(() => new GameWindow(syncGame));
        Assert.Equal("sync boom", syncError.Message);
        Assert.Equal(["Load", "Unload"], syncGame.Log);

        var asyncGame = new OrderingGame
        {
            OnLoadAsync = async _ =>
            {
                await Task.Yield();
                throw new InvalidOperationException("async boom");
            }
        };
        var asyncError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GameWindow.CreateAsync(asyncGame, cancellationToken: TestContext.Current.CancellationToken).AsTask());
        Assert.Equal("async boom", asyncError.Message);
        Assert.Equal(["LoadAsync", "UnloadAsync", "Unload"], asyncGame.Log);
    }

    [Fact]
    public async Task CancellationDuringLoadAsyncPropagatesAndDisposes()
    {
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = false;

        var game = new OrderingGame
        {
            OnLoadAsync = async token =>
            {
                started.SetResult();
                await new TaskCompletionSource().Task.WaitAsync(token);
            },
            OnUnload = () => disposed = true
        };

        var createTask = GameWindow.CreateAsync(game, cancellationToken: cts.Token).AsTask();
        await started.Task;
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => createTask);
        Assert.True(disposed);
    }

    [Fact]
    public async Task PrepareAsyncCancellationAndWindowCloseDisposeNativeResourcesOnOwningThread()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var owningThread = Environment.CurrentManagedThreadId;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        int windowDisposingThread = 0;

        var app = new BlockingPrepareApplication(
            onStart: () => started.TrySetResult(),
            onWait: async ct =>
            {
                using var _ = ct.Register(() => release.TrySetCanceled(ct));
                await release.Task;
            },
            onWindowDisposing: () =>
            {
                windowDisposingThread = Environment.CurrentManagedThreadId;
                events.Add("WindowDisposing");
            },
            onShutdown: () => events.Add("Shutdown"));

        using var cts = new CancellationTokenSource();
        var loadingFrames = 0;
        var runTask = SmokeRuntime.RunAsync<IViewportRenderer>(
            "CancelTest", 320, 240, app,
            _ => new ClosingViewportRenderer(() =>
            {
                loadingFrames++;
                if (started.Task.IsCompleted)
                    cts.Cancel();
            }),
            new RuntimeOptions { ShowWindow = false },
            cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
        Assert.True(loadingFrames >= 1);
        Assert.Equal(owningThread, windowDisposingThread);
        Assert.Equal(["WindowDisposing"], events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowCloseDuringPrepareAsyncExitsCleanlyWithoutDeadlock(bool blocking)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitTask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owningThread = Environment.CurrentManagedThreadId;
        var windowDisposed = false;
        int disposedThread = 0;
        var cancelledDuringLoad = false;
        int prepareThread = 0;
        IApplicationWindow? createdWindow = null;

        var app = new BlockingPrepareApplication(
            onStart: () =>
            {
                prepareThread = Environment.CurrentManagedThreadId;
                started.TrySetResult();
            },
            onWait: async ct =>
            {
                using var _ = ct.Register(() =>
                {
                    cancelledDuringLoad = true;
                    waitTask.TrySetCanceled(ct);
                });
                await waitTask.Task;
            },
            onWindowCreated: w => createdWindow = w,
            onWindowDisposing: () =>
            {
                disposedThread = Environment.CurrentManagedThreadId;
                windowDisposed = true;
            });

        IViewportRenderer CreateRenderer(VulkanSurfaceTarget _) => new ClosingViewportRenderer(() =>
        {
            if (started.Task.IsCompleted && createdWindow is not null)
                createdWindow.Close();
        });
        var options = new RuntimeOptions { ShowWindow = false };
        var frames = blocking
            ? SmokeRuntime.Run("CloseTest", 320, 240, app, CreateRenderer, options)
            : await SmokeRuntime.RunAsync("CloseTest", 320, 240, app, CreateRenderer, options, TestContext.Current.CancellationToken);
        Assert.Equal(0UL, frames);
        Assert.True(cancelledDuringLoad);
        Assert.NotEqual(owningThread, prepareThread);
        Assert.True(windowDisposed);
        Assert.Equal(owningThread, disposedThread);
    }

    [Fact]
    public async Task LoadingFrameFailureCancelsAndDrainsPreparationBeforeReturning()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool finished = false;
        var app = new BlockingPrepareApplication(() => started.SetResult(), async token =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                await Task.Yield();
                finished = true;
            }
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SmokeRuntime.RunAsync<IViewportRenderer>("Loading", 320, 240, app,
                _ => new ClosingViewportRenderer(() =>
                {
                    if (started.Task.IsCompleted) throw new InvalidOperationException("render");
                }),
                new RuntimeOptions { ShowWindow = false }, TestContext.Current.CancellationToken));

        Assert.Equal("render", error.Message);
        Assert.True(finished);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShutdownFailureStillReleasesNativeResources(bool failShutdown)
    {
        if (!OperatingSystem.IsWindows())
            return;

        IApplicationWindow? native = null;
        bool windowDisposing = false;
        bool rendererDisposed = false;
        var app = new BlockingPrepareApplication(
            () => { }, _ => Task.CompletedTask,
            onWindowCreated: w => native = w,
            onWindowDisposing: () =>
            {
                windowDisposing = true;
                if (!failShutdown) throw new InvalidOperationException("window");
            },
            onShutdown: () =>
            {
                if (failShutdown) throw new InvalidOperationException("shutdown");
            });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SmokeRuntime.RunAsync<IViewportRenderer>("Cleanup", 320, 240, app,
                _ => new ClosingViewportRenderer(() => { }, () => rendererDisposed = true),
                new RuntimeOptions { ShowWindow = false }, TestContext.Current.CancellationToken));

        Assert.Equal(failShutdown ? "shutdown" : "window", error.Message);
        Assert.True(rendererDisposed);
        Assert.True(windowDisposing);
        Assert.Throws<ObjectDisposedException>(() => native!.SetTitle("Disposed"));
    }

    [Fact]
    public async Task GameHostInitializeAsyncPreventsDuplicateInitializationAndDisposesAsyncServices()
    {
        var asyncDisposable = new TrackingAsyncDisposable();
        var subsystem = new TrackingSubsystem();
        using var builder = new GameHostBuilder();
        builder.UseOwned(asyncDisposable).AddSubsystem(subsystem);
        await using var host = builder.Build();

        var ct = TestContext.Current.CancellationToken;
        await host.InitializeAsync(ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InitializeAsync(ct).AsTask());
        Assert.Equal(1, subsystem.InitCount);

        await host.DisposeAsync();
        await host.DisposeAsync();
        Assert.Equal(1, subsystem.ShutdownCount);
        Assert.Equal(1, asyncDisposable.DisposeAsyncCount);
    }

    [Fact]
    public async Task SaveSessionTryLoadAsyncDrainsPendingSaveWithoutBlocking()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"smoke-save-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "world.sav");
        var writeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var session = new SaveSession<string>(
                path,
                async (dest, data, ct) =>
                {
                    await writeGate.Task.WaitAsync(ct);
                    await File.WriteAllTextAsync(dest, data, ct);
                },
                File.ReadAllText);

            var ct = TestContext.Current.CancellationToken;
            var saveTask = session.EnqueueSaveAsync("state-1", 1, ct);
            var loadTask = session.TryLoadAsync(ct).AsTask();
            Assert.False(loadTask.IsCompleted);

            writeGate.SetResult();
            await saveTask;
            Assert.Equal("state-1", await loadTask);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SteadyStateFrameLoopAllocatesZeroBytes()
    {
        var game = new AllocationProbeGame();
        using var gameWindow = new GameWindow(game);
        var native = new AllocationProbeWindow();
        var renderer = new ApplicationWindowTests.NullViewportRenderer();
        var keyboard = new KeyboardState();
        var gamepad = new GamepadState();
        var input = new InputEvent(InputEventKind.Key, (int)KeyCode.W, IsDown: true);

        gameWindow.OnWindowCreated(native);
        gameWindow.Initialize(renderer);

        // Warm up JIT and buffers.
        for (int i = 0; i < 8; i++)
        {
            gameWindow.ProcessInput(renderer, in input);
            gameWindow.UpdateInput(keyboard, gamepad);
            gameWindow.Update(renderer, 1280, 720);
            renderer.RenderFrame(1280, 720);
            gameWindow.OnPresented(native, renderer, default);
            keyboard.EndFrame();
            gamepad.EndFrame();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 120; i++)
        {
            gameWindow.ProcessInput(renderer, in input);
            gameWindow.UpdateInput(keyboard, gamepad);
            gameWindow.Update(renderer, 1280, 720);
            renderer.RenderFrame(1280, 720);
            gameWindow.OnPresented(native, renderer, default);
            keyboard.EndFrame();
            gamepad.EndFrame();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    private sealed class UnloadWindowAccessGame : Game
    {
        public string? TitleDuringUnload { get; private set; }
        public ApplicationWindow HostWindow => Window;

        protected override void Update(float deltaTime) { }

        protected override void Unload()
        {
            Window.Title = "Closing";
            TitleDuringUnload = Window.Title;
        }
    }

    [Fact]
    public async Task WindowRemainsUsableDuringUnloadAndUnloadAsyncThenIsDisposed()
    {
        var syncGame = new UnloadWindowAccessGame();
        var syncWindow = new GameWindow(syncGame);
        syncWindow.Dispose();
        Assert.Equal("Closing", syncGame.TitleDuringUnload);
        Assert.Throws<ObjectDisposedException>(() => syncGame.HostWindow.Title = "After Dispose");

        var asyncGame = new UnloadWindowAccessGame();
        var asyncWindow = await GameWindow.CreateAsync(asyncGame, cancellationToken: TestContext.Current.CancellationToken);
        await asyncWindow.DisposeAsync();
        Assert.Equal("Closing", asyncGame.TitleDuringUnload);
        Assert.Throws<ObjectDisposedException>(() => asyncGame.HostWindow.Title = "After DisposeAsync");
    }

    private sealed class AllocationProbeGame : Game
    {
        private Entity _entity;

        protected override void Load()
        {
            _entity = Scene.Add(Primitives.Cube());
            Camera.Follow(_entity);
        }

        protected override void Update(float deltaTime)
        {
            _entity.Position += Movement * (5 * deltaTime);
        }
    }

    private sealed class AllocationProbeWindow : IApplicationWindow
    {
        public void SetTitle(string title) { }
        public void Resize(int width, int height) { }
        public void Close() { }
        public (int Width, int Height) GetWindowSize() => default;
        public (uint Width, uint Height) GetDrawableSize() => default;
    }

    private sealed class TrackingAsyncDisposable : IDisposable, IAsyncDisposable
    {
        public int DisposeAsyncCount;
        public void Dispose() { }
        public ValueTask DisposeAsync()
        {
            DisposeAsyncCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TrackingSubsystem : GameSubsystem
    {
        public int InitCount;
        public int ShutdownCount;
        protected override ValueTask OnInitializeAsync(CancellationToken cancellationToken)
        {
            InitCount++;
            return ValueTask.CompletedTask;
        }
        protected override ValueTask OnShutdownAsync(CancellationToken cancellationToken)
        {
            ShutdownCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ClosingViewportRenderer(Action onFrame, Action? onDispose = null) : IViewportRenderer
    {
        public string DeviceName => "Closing";
        public uint Width => 320;
        public uint Height => 240;
        public ulong PresentedFrameCount { get; private set; }
        public string MeshName => "Closing";
        public bool FrustumCullingEnabled { get; set; }
        public bool GpuInstancingEnabled { get; set; }
        public bool ShadowsEnabled { get; set; }
        public int ShadowCascadeCount { get; set; }
        public float ShadowDistance { get; set; }
        public int MsaaSampleCount { get; set; }
        public int ActiveMsaaSampleCount => 1;
        public bool PostProcessingEnabled { get; set; }
        public bool AmbientOcclusionEnabled { get; set; }
        public bool BloomEnabled { get; set; }
        public ViewportAtmosphere? Atmosphere { get; set; }
        public DirectionalLight Light { get; set; }
        public void SetLocalLights(ReadOnlySpan<LocalLight> lights) { }
        public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) { }
        public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) { }
        public void SetMeshInstance(int index, ViewportMeshInstance instance) { }
        public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
        public void SetCamera(in Smoke.Mathematics.Camera3D camera) { }
        public void ClearCustomCamera() { }
        public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
        public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance) { }
        public bool RemoveMeshBatch(MeshBatchHandle batch) => false;
        public SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
        public void SetSkinnedMeshPalettes(SkinnedBatchHandle batch, ReadOnlySpan<Matrix4x4> palettes) { }
        public void SetSkinnedMeshInstance(SkinnedBatchHandle batch, int index, ViewportMeshInstance instance) { }
        public bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batch) => false;
        public void SetUIFontAtlases(MsdfFontAtlasSet atlases) { }
        public void SetUIDrawList(UIDrawList? drawList) { }
        private bool _loading;
        public void SetExternalSceneLoading(bool active, float progress = 0f) => _loading = active;
        public void RenderFrame(uint width, uint height)
        {
            onFrame();
            if (!_loading) PresentedFrameCount++;
        }
        public void Dispose() => onDispose?.Invoke();
    }

    private sealed class BlockingPrepareApplication(
        Action onStart,
        Func<CancellationToken, Task> onWait,
        Action<IApplicationWindow>? onWindowCreated = null,
        Action? onWindowDisposing = null,
        Action? onShutdown = null) : IRuntimeApplication<IViewportRenderer>
    {
        public void OnWindowCreated(IApplicationWindow window) => onWindowCreated?.Invoke(window);
        public async ValueTask PrepareAsync(Action<float> reportProgress, CancellationToken cancellationToken)
        {
            onStart();
            await onWait(cancellationToken);
        }
        public void Initialize(IViewportRenderer renderer) { }
        public bool ProcessInput(IViewportRenderer renderer, in InputEvent input) => true;
        public void Update(IViewportRenderer renderer, bool drawable) { }
        public bool OnPresented(IApplicationWindow window, IViewportRenderer renderer, RuntimeFrameTiming timing) => false;
        public void OnShutdown(IViewportRenderer renderer) => onShutdown?.Invoke();
        public void OnWindowDisposing() => onWindowDisposing?.Invoke();
    }
}
