using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Runtime;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ApplicationWindowTests
{
    private sealed class FakeApplicationWindow : IApplicationWindow
    {
        public List<string> Titles { get; } = [];
        public List<(int Width, int Height)> Resizes { get; } = [];
        public int CloseCalls { get; private set; }
        public (int Width, int Height) WindowSize { get; set; }
        public (uint Width, uint Height) DrawableSize { get; set; }

        public void SetTitle(string title) => Titles.Add(title);
        public void Resize(int width, int height) => Resizes.Add((width, height));
        public void Close() => CloseCalls++;
        public List<CursorMode> CursorModes { get; } = [];
        public List<(float Left, float Right)> Vibrations { get; } = [];
        public void SetCursorMode(CursorMode mode) => CursorModes.Add(mode);
        public void SetGamepadVibration(float leftMotor, float rightMotor) => Vibrations.Add((leftMotor, rightMotor));
        public (int Width, int Height) GetWindowSize() => WindowSize;
        public (uint Width, uint Height) GetDrawableSize() => DrawableSize;
    }

    private sealed class FakeGame : Game
    {
        public ApplicationWindow HostWindow => Window;
        public string? InitialTitle;
        public CursorMode LoadCursorMode;

        protected override void Load()
        {
            if (InitialTitle is not null)
                Window.Title = InitialTitle;
            Window.CursorMode = LoadCursorMode;
        }

        protected override void Update(float deltaTime) { }
    }

    [Fact]
    public void TitleUpdatesForwardWithoutRedundantNativeCalls()
    {
        var game = new FakeGame { InitialTitle = "Changed In Load" };
        using var gameWindow = new GameWindow(game, new GameOptions { Window = { Title = "Initial" } });
        var native = new FakeApplicationWindow();

        gameWindow.OnWindowCreated(native);
        Assert.Equal(["Changed In Load"], native.Titles);

        game.HostWindow.Title = "Changed In Load";
        Assert.Single(native.Titles);

        game.HostWindow.Title = "Level 1";
        game.HostWindow.Title = "Level 1";
        Assert.Equal(["Changed In Load", "Level 1"], native.Titles);

        Assert.ThrowsAny<ArgumentException>(() => game.HostWindow.Title = "");
    }

    [Fact]
    public async Task CursorModeSetWhileLoadingAppliesWhenLoadingEnds()
    {
        var game = new FakeGame { LoadCursorMode = CursorMode.Locked };
        await using var gameWindow = GameWindow.CreateUnloaded(game, GameOptions.CreateDefault());
        var native = new FakeApplicationWindow();
        var renderer = new NullViewportRenderer();
        gameWindow.OnWindowCreated(native);

        // The runtime loads on a worker, which must not touch the native window.
        await gameWindow.PrepareAsync(static _ => { }, TestContext.Current.CancellationToken);
        Assert.Empty(native.CursorModes);
        gameWindow.Initialize(renderer);
        Assert.Equal([CursorMode.Locked], native.CursorModes);

        game.HostWindow.CursorMode = CursorMode.Locked;
        game.HostWindow.CursorMode = CursorMode.Normal;
        Assert.Equal([CursorMode.Locked, CursorMode.Normal], native.CursorModes);
        Assert.Throws<ArgumentOutOfRangeException>(() => game.HostWindow.CursorMode = (CursorMode)9);
    }

    [Fact]
    public void VibrationReachesTheWindowAndRejectsValuesOutOfRange()
    {
        var game = new FakeGame();
        using var gameWindow = new GameWindow(game);
        var native = new FakeApplicationWindow();
        game.HostWindow.SetGamepadVibration(1f, 1f);
        gameWindow.OnWindowCreated(native);

        game.HostWindow.SetGamepadVibration(0.25f, 1f);
        Assert.Equal([(0.25f, 1f)], native.Vibrations);
        Assert.Throws<ArgumentOutOfRangeException>(() => game.HostWindow.SetGamepadVibration(1.5f, 0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => game.HostWindow.SetGamepadVibration(0f, float.NaN));
    }

    [Fact]
    public void DimensionsDistinguishRequestedLogicalAndFramebufferSizes()
    {
        var game = new FakeGame();
        using var gameWindow = new GameWindow(game, new GameOptions { Window = { Width = 1280, Height = 720 } });
        var native = new FakeApplicationWindow
        {
            WindowSize = (1280, 720),
            DrawableSize = (2560, 1440)
        };
        var renderer = new NullViewportRenderer();

        gameWindow.OnWindowCreated(native);
        Assert.Equal(1280, game.HostWindow.RequestedWidth);
        Assert.Equal(720, game.HostWindow.RequestedHeight);
        Assert.Equal(1280, game.HostWindow.Width);
        Assert.Equal(720, game.HostWindow.Height);
        Assert.Equal(2560, game.HostWindow.FramebufferWidth);
        Assert.Equal(1440, game.HostWindow.FramebufferHeight);

        game.HostWindow.Resize(1920, 1080);
        game.HostWindow.Resize(1920, 1080);
        Assert.Single(native.Resizes);
        Assert.Equal((1920, 1080), native.Resizes[0]);
        Assert.Equal(1920, game.HostWindow.RequestedWidth);
        Assert.Equal(1080, game.HostWindow.RequestedHeight);
        Assert.Equal(1280, game.HostWindow.Width);
        Assert.Equal(720, game.HostWindow.Height);

        native.WindowSize = (1920, 1080);
        gameWindow.Initialize(renderer);
        gameWindow.Update(renderer, 3840, 2160);
        Assert.Equal(1920, game.HostWindow.Width);
        Assert.Equal(1080, game.HostWindow.Height);
        Assert.Equal(3840, game.HostWindow.FramebufferWidth);
        Assert.Equal(2160, game.HostWindow.FramebufferHeight);

        Assert.Throws<ArgumentOutOfRangeException>(() => game.HostWindow.Resize(0, 720));
        Assert.Throws<ArgumentOutOfRangeException>(() => game.HostWindow.Resize(1280, 20_000));
    }

    [Fact]
    public void CloseForwardsOnceAndStopsPresentationLoop()
    {
        var game = new FakeGame();
        using var gameWindow = new GameWindow(game);
        var native = new FakeApplicationWindow();
        var renderer = new NullViewportRenderer();

        gameWindow.OnWindowCreated(native);
        Assert.True(gameWindow.OnPresented(native, renderer, new RuntimeFrameTiming(0, 0)));

        game.HostWindow.Close();
        game.HostWindow.Close();
        Assert.Equal(1, native.CloseCalls);
        Assert.True(game.HostWindow.IsCloseRequested);
        Assert.False(gameWindow.OnPresented(native, renderer, new RuntimeFrameTiming(0, 0)));
    }

    [Fact]
    public void ThreadAffinityRejectsMutationsFromOtherThreads()
    {
        static Exception? RunOnOtherThread(Action action)
        {
            Exception? captured = null;
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { captured = ex; }
            });
            thread.Start();
            thread.Join();
            return captured;
        }

        var game = new FakeGame();
        using var gameWindow = new GameWindow(game);
        var native = new FakeApplicationWindow();
        gameWindow.OnWindowCreated(native);

        Assert.IsType<InvalidOperationException>(RunOnOtherThread(() => game.HostWindow.Title = "Wrong Thread"));
        Assert.IsType<InvalidOperationException>(RunOnOtherThread(() => game.HostWindow.Resize(800, 600)));
        Assert.IsType<InvalidOperationException>(RunOnOtherThread(() => game.HostWindow.CursorMode = CursorMode.Locked));
        Assert.IsType<InvalidOperationException>(RunOnOtherThread(() => game.HostWindow.SetGamepadVibration(1f, 1f)));
        Assert.IsType<InvalidOperationException>(RunOnOtherThread(() => game.HostWindow.Close()));

        Assert.Empty(native.Titles);
        Assert.Empty(native.Resizes);
        Assert.Empty(native.CursorModes);
        Assert.Empty(native.Vibrations);
        Assert.Equal(0, native.CloseCalls);

        game.HostWindow.Close();
        Assert.IsType<InvalidOperationException>(RunOnOtherThread(() => game.HostWindow.Close()));
        Assert.Equal(1, native.CloseCalls);
    }

    [Fact]
    public void DisposedWindowRejectsTitleAndResizeAndIgnoresClose()
    {
        var game = new FakeGame();
        var gameWindow = new GameWindow(game);
        var native = new FakeApplicationWindow();
        gameWindow.OnWindowCreated(native);
        gameWindow.Dispose();

        Assert.Throws<ObjectDisposedException>(() => game.HostWindow.Title = "After Dispose");
        Assert.Throws<ObjectDisposedException>(() => game.HostWindow.Resize(800, 600));
        game.HostWindow.Close();
        Assert.Equal(0, native.CloseCalls);
    }

    [Fact]
    public void OnPresentedFlushesPendingTitleWhenNotAttached()
    {
        var game = new FakeGame { InitialTitle = "Headless Title" };
        using var gameWindow = new GameWindow(game, new GameOptions { Window = { Title = "Initial" } });
        var native = new FakeApplicationWindow();
        var renderer = new NullViewportRenderer();

        Assert.True(gameWindow.OnPresented(native, renderer, default));
        Assert.True(gameWindow.OnPresented(native, renderer, default));
        Assert.Equal(["Headless Title"], native.Titles);
    }

    [Fact]
    public void ResizeBackToInitialSizeAfterManualUserResizeForwardsToNativeWindow()
    {
        var game = new FakeGame();
        using var gameWindow = new GameWindow(game, new GameOptions { Window = { Width = 1280, Height = 720 } });
        var native = new FakeApplicationWindow
        {
            WindowSize = (1280, 720),
            DrawableSize = (1280, 720)
        };
        var renderer = new NullViewportRenderer();

        gameWindow.OnWindowCreated(native);
        gameWindow.Initialize(renderer);

        // Simulate the user manually resizing the native window.
        native.WindowSize = (800, 600);
        gameWindow.Update(renderer, 800, 600);
        Assert.Equal(800, game.HostWindow.Width);
        Assert.Equal(600, game.HostWindow.Height);
        Assert.Equal(800, game.HostWindow.RequestedWidth);
        Assert.Equal(600, game.HostWindow.RequestedHeight);

        game.HostWindow.Resize(1280, 720);
        Assert.Equal([(1280, 720)], native.Resizes);
        Assert.Equal(1280, game.HostWindow.RequestedWidth);
        Assert.Equal(720, game.HostWindow.RequestedHeight);
    }

    private sealed class LoadMutatingGame : Game
    {
        public Action<ApplicationWindow>? OnLoad;
        public Func<ApplicationWindow, CancellationToken, ValueTask>? OnLoadAsync;

        protected override void Load() => OnLoad?.Invoke(Window);

        protected override ValueTask LoadAsync(CancellationToken cancellationToken) =>
            OnLoadAsync is not null ? OnLoadAsync(Window, cancellationToken) : base.LoadAsync(cancellationToken);

        protected override void Update(float deltaTime) { }
    }

    [Fact]
    public void ResizeAndCloseInSyncLoadFlushOnWindowCreated()
    {
        var game = new LoadMutatingGame
        {
            OnLoad = w =>
            {
                w.Resize(1024, 576);
                w.Close();
            }
        };
        using var gameWindow = new GameWindow(game, new GameOptions { Window = { Width = 1280, Height = 720 } });
        var native = new FakeApplicationWindow
        {
            WindowSize = (1024, 576),
            DrawableSize = (1024, 576)
        };

        gameWindow.OnWindowCreated(native);

        Assert.Equal([(1024, 576)], native.Resizes);
        Assert.Equal(1, native.CloseCalls);
        Assert.True(gameWindow.Window.IsCloseRequested);
        Assert.Equal(1024, gameWindow.Window.Width);
        Assert.Equal(576, gameWindow.Window.Height);
    }

    [Fact]
    public async Task MutationsAfterAwaitInLoadAsyncDeferAndFlushOnInitialize()
    {
        // Simulate SmokeRuntime ordering: attach on window thread, PrepareAsync on worker thread, Initialize on window thread.
        var freshGame = new LoadMutatingGame
        {
            OnLoadAsync = async (w, ct) =>
            {
                await Task.Run(() =>
                {
                    w.Title = "Loaded Async";
                    w.Resize(1600, 900);
                    w.Close();
                }, ct);
            }
        };
        await using var runtimeWindow = GameWindow.CreateUnloaded(freshGame, GameOptions.CreateDefault());
        {
            var native = new FakeApplicationWindow
            {
                WindowSize = (1280, 720),
                DrawableSize = (1280, 720)
            };
            var renderer = new NullViewportRenderer();

            runtimeWindow.OnWindowCreated(native);
            await runtimeWindow.PrepareAsync(_ => { }, TestContext.Current.CancellationToken);
            Assert.Empty(native.Titles);
            Assert.Empty(native.Resizes);
            Assert.Equal(1, native.CloseCalls);

            runtimeWindow.Initialize(renderer);
            Assert.Equal(["Loaded Async"], native.Titles);
            Assert.Equal([(1600, 900)], native.Resizes);
            Assert.Equal(1, native.CloseCalls);
            Assert.True(runtimeWindow.Window.IsCloseRequested);
        }
    }

    internal sealed class NullViewportRenderer : IViewportRenderer
    {
        public string DeviceName => "Null";
        public uint Width => 1280;
        public uint Height => 720;
        public ulong PresentedFrameCount { get; set; }
        public string MeshName => "Null";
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
        public bool VSyncEnabled { get; set; } = true;
        public ViewportAtmosphere? Atmosphere { get; set; }
        public DirectionalLight Light { get; set; }
        public void SetLocalLights(ReadOnlySpan<LocalLight> lights) { }
        public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) { }
        public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) { }
        public void SetMeshInstance(int index, ViewportMeshInstance instance) { }
        public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
        public Camera3D SubmittedCamera { get; private set; }
        public void SetCamera(in Camera3D camera) => SubmittedCamera = camera;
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
        public MsdfFontAtlasSet? UIFonts { get; private set; }
        public void SetUIFontAtlases(MsdfFontAtlasSet atlases) => UIFonts = atlases;
        public UIDrawList? SubmittedUI { get; private set; }
        public int UISubmissions { get; private set; }
        public void SetUIDrawList(UIDrawList? drawList) => (SubmittedUI, UISubmissions) = (drawList, UISubmissions + 1);
        public void RenderFrame(uint width, uint height) => PresentedFrameCount++;
        public void Dispose() { }
    }
}
