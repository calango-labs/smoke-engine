using Smoke;
using Smoke.Diagnostics;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Platform;
using Smoke.Runtime;
using Smoke.World;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;

namespace Smoke.Perf;

internal static class RenderedScenarios
{
    public const string RenderShadowsScene = "render-shadows-scene";
    public const string RenderCharacters = "render-characters";
    public const string RenderCharactersLod = "render-characters-lod";
    public const string RenderStatic = "render-static";
    public const string RenderStaticLod = "render-static-lod";
    public const string RenderCloudsOff = "render-clouds-off";
    public const string RenderCloudsOn = "render-clouds-on";

    public static bool IsRenderedScenario(string id) =>
        string.Equals(id, RenderShadowsScene, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, RenderCharacters, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, RenderCharactersLod, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, RenderStatic, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, RenderStaticLod, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, RenderCloudsOff, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, RenderCloudsOn, StringComparison.OrdinalIgnoreCase);

    public static async Task<PerformanceReport> RunAsync(MeasureOptions options, CancellationToken cancellationToken)
    {
        var scenarioId = options.ScenarioId.ToLowerInvariant();
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException(
                $"Rendered scenario '{scenarioId}' requires a Vulkan/Metal desktop runtime (Windows or macOS). Headless Linux cannot initialize a GPU viewport.");
        }

        var preset = ParseQualityPreset(options.QualityPreset);
        var runs = new List<PerformanceRunMeasurement>(options.Runs);

        string deviceName = "unknown";
        string apiVersion = "unknown";
        string driverVersion = "unknown";
        uint actualWidth = (uint)options.Width;
        uint actualHeight = (uint)options.Height;

        for (var runIndex = 1; runIndex <= options.Runs; runIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = await RunSingleRenderedAsync(runIndex, scenarioId, options, preset, cancellationToken);
            runs.Add(outcome.Run);
            if (runIndex > 1 && (deviceName != outcome.DeviceName || driverVersion != outcome.DriverVersion ||
                apiVersion != outcome.ApiVersion || actualWidth != outcome.Width || actualHeight != outcome.Height))
                throw new InvalidOperationException("Device, driver or viewport changed between runs.");
            deviceName = outcome.DeviceName;
            driverVersion = outcome.DriverVersion;
            apiVersion = outcome.ApiVersion;
            actualWidth = outcome.Width;
            actualHeight = outcome.Height;
        }

        var budgets = new PerformanceBudgetPolicy(
            MaxAllocatedBytes: 4096,
            RequireGpuMetrics: true,
            RequireCpuP95: true,
            ZeroBaselineAbsoluteToleranceMs: 0.05);
        var aggregate = PerformanceReportSerializer.AggregateRuns(runs, budgets);

        var instrumentation = new List<string> { "monotonic-stopwatch", "vulkan-gpu-timestamps", "renderer-frame-stats" };
        if (options.EnableRegions) instrumentation.Add("opt-in-region-timer");
        if (options.EnableAllocations) instrumentation.Add("thread-alloc-counter");
        if (options.EnableVulkanValidation) instrumentation.Add("vulkan-validation-layers");

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["warmupFrames"] = options.WarmupFrames.ToString(CultureInfo.InvariantCulture),
            ["measuredFrames"] = options.MeasuredFrames.ToString(CultureInfo.InvariantCulture),
            ["fixedHz"] = "60",
            ["resolution"] = string.Create(CultureInfo.InvariantCulture, $"{actualWidth}x{actualHeight}"),
            ["graphicsApiVersion"] = apiVersion,
            ["qualityPreset"] = preset.ToString()
        };
        if (HasCrowd(scenarioId))
            parameters["entities"] = options.Entities.ToString(CultureInfo.InvariantCulture);
        if (scenarioId == RenderCloudsOff)
            parameters["volumetricClouds"] = "false";
        else if (scenarioId == RenderCloudsOn)
            parameters["volumetricClouds"] = "true";

        var env = EnvironmentProbe.Capture(
            graphicsBackend: "Vulkan",
            graphicsDevice: deviceName,
            graphicsDriverVersion: driverVersion,
            resolution: string.Create(CultureInfo.InvariantCulture, $"{actualWidth}x{actualHeight}"),
            qualityPreset: preset.ToString(),
            vSyncEnabled: false,
            renderScale: 1.0f,
            fixedFrequencyHz: 60.0,
            workerCount: 1,
            vulkanValidationEnabled: options.EnableVulkanValidation,
            activeInstrumentation: instrumentation.ToArray());

        return new PerformanceReport(
            SchemaVersion: PerformanceReport.CurrentSchemaVersion,
            ScenarioId: scenarioId,
            Seed: options.Seed,
            Methodology: "vulkan-rendered",
            TimestampUtc: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ScenarioParameters: parameters,
            Environment: env,
            Config: new PerformanceMeasurementConfig(
                WarmupFrames: options.WarmupFrames,
                MeasuredFrames: options.MeasuredFrames,
                Runs: options.Runs,
                FixedDeltaSeconds: 1.0 / 60.0,
                GpuRequired: true,
                GpuTimingEnabled: true,
                FrameAllocationsMeasured: options.EnableAllocations,
                RegionTimingEnabled: options.EnableRegions),
            Runs: runs,
            Aggregate: aggregate,
            Budgets: budgets);
    }

    /// <summary>Whether the scenario draws --entities objects on a shadowed ground, instead of a single box.</summary>
    private static bool HasCrowd(string scenarioId) =>
        scenarioId is RenderShadowsScene or RenderStatic or RenderStaticLod || HasCharacters(scenarioId);

    private static bool HasCharacters(string scenarioId) => scenarioId is RenderCharacters or RenderCharactersLod;

    private static GraphicsQualityLevel ParseQualityPreset(string preset) =>
        Enum.TryParse<GraphicsQualityLevel>(preset, ignoreCase: true, out var parsed)
            ? parsed
            : throw new ArgumentException($"Invalid quality preset '{preset}'. Expected Low, Medium, High, or Ultra.");

    private sealed record SingleRenderedOutcome(
        PerformanceRunMeasurement Run,
        string DeviceName,
        string ApiVersion,
        string DriverVersion,
        uint Width,
        uint Height);

    private static async Task<SingleRenderedOutcome> RunSingleRenderedAsync(
        int runIndex,
        string scenarioId,
        MeasureOptions options,
        GraphicsQualityLevel preset,
        CancellationToken cancellationToken)
    {
        var game = new PerfRenderedGame(scenarioId, options.Seed, options.Entities, preset);
        var gameOptions = new GameOptions();
        gameOptions.Window.Title = $"Smoke.Perf - {scenarioId}";
        gameOptions.Window.Width = options.Width;
        gameOptions.Window.Height = options.Height;
        gameOptions.Window.Resizable = false;
        gameOptions.Window.VSync = false;
        gameOptions.Graphics.DefaultPreset = preset;

        await using var app = new PerfGameWindow(game, gameOptions, runIndex, options);
        var runtimeOptions = new RuntimeOptions
        {
            Resizable = false,
            ShowWindow = true,
            GraphicsMemoryBudget = true,
            VulkanValidation = options.EnableVulkanValidation
        };

        var totalStart = Stopwatch.GetTimestamp();
        await SmokeRuntime.RunAsync(
            gameOptions.Window.Title,
            gameOptions.Window.Width,
            gameOptions.Window.Height,
            app,
            validationMessageHandler: options.EnableVulkanValidation ? msg => Console.Error.WriteLine($"[vulkan] {msg}") : null,
            options: runtimeOptions,
            cancellationToken: cancellationToken);

        return app.BuildOutcome(Stopwatch.GetElapsedTime(totalStart).TotalMilliseconds);
    }

    private sealed class PerfRenderedGame(
        string scenarioId,
        int seed,
        int entityCount,
        GraphicsQualityLevel preset) : Game
    {
        private VolumetricCloudNoise? _cloudField;
        private Camera3D _camera;
        private int _objectCount;
        private CharacterCrowd? _crowd;

        public int ObjectCount => _objectCount;
        public double LoadMs { get; private set; }
        /// <summary>Ticks spent in Update since the value was last taken.</summary>
        public long TakeUpdateTicks()
        {
            var ticks = _updateTicks;
            _updateTicks = 0;
            return ticks;
        }
        private long _updateTicks;

        protected override ValueTask LoadAsync(CancellationToken token)
        {
            var start = Stopwatch.GetTimestamp();
            if (scenarioId == RenderShadowsScene)
            {
                Scene.Add(Primitives.Box(new Vector3(80f, 0.4f, 80f)), new Vector3(0f, -0.2f, 0f), new Vector3(0.08f, 0.10f, 0.14f));
                var rng = new Random(seed);
                var grid = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(entityCount)));
                var boxMesh = Primitives.Box(new Vector3(0.9f, 1.4f, 0.9f));
                for (var i = 0; i < entityCount; i++)
                {
                    var gx = (i % grid - grid * 0.5f) * 1.8f;
                    var gz = (i / grid - grid * 0.5f) * 1.8f;
                    var gy = 0.7f + (float)(rng.NextDouble() * 1.5);
                    var color = new Vector3(
                        0.25f + (float)(rng.NextDouble() * 0.65),
                        0.25f + (float)(rng.NextDouble() * 0.65),
                        0.25f + (float)(rng.NextDouble() * 0.65));
                    Scene.Add(boxMesh, new Vector3(gx, gy, gz), color);
                }
                _objectCount = entityCount + 1;
            }
            else if (scenarioId is RenderStatic or RenderStaticLod)
            {
                Scene.Add(Primitives.Box(new Vector3(400f, 0.4f, 400f)), new Vector3(0f, -0.2f, 0f), new Vector3(0.08f, 0.10f, 0.14f));
                var visual = new MeshVisual(PrimitiveMeshBuilder.CreateSphere(64, 48), new Vector3(1.5f));
                if (scenarioId == RenderStaticLod)
                {
                    visual = visual with
                    {
                        Lods = new MeshLod[]
                        {
                            new(PrimitiveMeshBuilder.CreateSphere(43, 32), 0.25f),
                            new(PrimitiveMeshBuilder.CreateSphere(25, 18), 0.08f)
                        }
                    };
                }
                // A field that reaches from behind the camera into the distance.
                var grid = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(entityCount)));
                for (var i = 0; i < entityCount; i++)
                    Scene.Add(visual, new Vector3((i % grid - grid * 0.5f) * 4f, 0.75f, 40f - i / grid * 4f));
                _objectCount = entityCount + 1;
            }
            else if (HasCharacters(scenarioId))
            {
                Scene.Add(Primitives.Box(new Vector3(80f, 0.4f, 80f)), new Vector3(0f, -0.2f, 0f), new Vector3(0.08f, 0.10f, 0.14f));
                _crowd = new CharacterCrowd(Scene, entityCount, seed, levelsOfDetail: scenarioId == RenderCharactersLod);
                _objectCount = entityCount + 1;
            }
            else
            {
                if (scenarioId == RenderCloudsOn)
                    _cloudField = CloudField.Generate(seed, cancellationToken: token);
                Scene.Add(Primitives.Box(new Vector3(2f, 6f, 2f)), default, new Vector3(0.75f, 0.2f, 0.1f));
                _objectCount = 1;
            }

            LoadMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return ValueTask.CompletedTask;
        }

        protected override void ConfigureRenderer(IViewportRenderer renderer)
        {
            var profile = new GraphicsQualityProfile();
            var settings = profile.GetPreset(preset) with { RenderScale = 1.0f };
            profile.Apply(renderer, settings);

            renderer.VSyncEnabled = false;
            renderer.RenderScale = 1.0f;
            renderer.TemporalAntiAliasingEnabled = false;
            renderer.AutoExposure = AutoExposureSettings.Disabled;
            renderer.DynamicRenderScale = default;
            renderer.AsyncPipelineCompilationEnabled = false;
            renderer.MotionBlurSeconds = 0f;
            renderer.WindStrength = 0f;
            renderer.Light = DirectionalLight.Default;

            if (HasCrowd(scenarioId))
            {
                renderer.ShadowsEnabled = true;
                var cam = new Camera3D(
                    Eye: new Vector3(0f, 18f, 38f),
                    Target: Vector3.Zero,
                    Up: Vector3.UnitY,
                    VerticalFovRadians: 60f * MathF.PI / 180f,
                    NearPlane: 0.1f,
                    FarPlane: 250f);
                _camera = cam;
                renderer.Atmosphere = new ViewportAtmosphere(
                    horizonColor: new Vector3(0.45f, 0.62f, 0.80f),
                    zenithColor: new Vector3(0.14f, 0.34f, 0.68f),
                    fogStart: 35f,
                    fogEnd: 160f,
                    skyAmbientColor: new Vector3(0.42f, 0.52f, 0.68f),
                    groundAmbientColor: new Vector3(0.20f, 0.22f, 0.26f),
                    sunGlowIntensity: 0f,
                    exposure: 1.0f,
                    toneMappingEnabled: true,
                    cloudCoverage: 0f,
                    bloomIntensity: 0f,
                    ambientOcclusionStrength: 0f);
            }
            else
            {
                var cam = new Camera3D(
                    Eye: new Vector3(0f, 4f, 12f),
                    Target: Vector3.Zero,
                    Up: Vector3.UnitY,
                    VerticalFovRadians: 58f * MathF.PI / 180f,
                    NearPlane: 0.1f,
                    FarPlane: 250f);
                _camera = cam;
                renderer.Atmosphere = new ViewportAtmosphere(
                    new Vector3(0.47f, 0.78f, 0.95f),
                    new Vector3(0.09f, 0.36f, 0.78f),
                    14f,
                    85f,
                    new Vector3(0.5f, 0.64f, 0.85f),
                    new Vector3(0.28f, 0.28f, 0.37f),
                    toneMappingEnabled: true);
                if (renderer is IVolumetricCloudRenderer clouds)
                {
                    if (scenarioId == RenderCloudsOn && _cloudField is not null)
                    {
                        clouds.SetVolumetricCloudNoise(_cloudField);
                        clouds.VolumetricClouds = new VolumetricCloudSettings().WithQuality(VolumetricCloudQuality.Medium);
                    }
                    else
                    {
                        clouds.VolumetricClouds = default;
                    }
                }
            }
            EffectsReady = HasCrowd(scenarioId)
                ? renderer.ShadowsEnabled
                : renderer is IVolumetricCloudRenderer provider &&
                    (provider.VolumetricClouds is not null) == (scenarioId == RenderCloudsOn);
        }

        protected override void Draw(IViewportRenderer renderer) => renderer.SetCamera(in _camera);

        public bool EffectsReady { get; private set; }

        public int FixedSteps { get; private set; }
        protected override void Update(float deltaTime)
        {
            FixedSteps++;
            if (_crowd is null)
                return;
            var start = Stopwatch.GetTimestamp();
            _crowd.Update(deltaTime);
            _updateTicks += Stopwatch.GetTimestamp() - start;
        }
    }

    private sealed class PerfGameWindow : GameWindow
    {
        private const int BoundedDrainFrames = 3;
        private readonly PerfRenderedGame _game;
        private readonly int _runIndex;
        private readonly MeasureOptions _options;
        private readonly double[] _wallFrameSamples;
        private readonly PerformanceRegionRecorder? _regionRecorder;
        private readonly MemoryBudgetTracker _heapTracker = new();

        private GpuTimingCorrelator? _gpuCorrelator;
        private bool _previousGpuTimingEnabled;
        private bool _previousFrameWaitTimingEnabled;
        private bool _diagnosticsConfigured;
        private long _initStartTicks;
        private double _initMs;
        private long _warmupStartTicks;
        private double _warmupMs;
        private bool _warmupStarted;
        private int _warmupCount;
        private int _warmupSteps;
        private int _measuredSteps;
        private int _measuredCount;
        private int _drainCount;
        private long _measuredThreadAllocatedBytes;
        private int _gc0Before;
        private int _gc1Before;
        private int _gc2Before;
        private long _drawCallsSum;
        private int _drawCallsMax;
        private long _visibleInstancesSum;
        private long _submittedTrianglesSum;
        private int _renderCounterSamples;
        private ViewportMemorySnapshot _memorySnapshot;
        private bool _hasMemorySnapshot;
        private string _deviceName = "unknown";
        private string _apiVersion = "unknown";
        private uint _width;
        private string _driverVersion = "unknown";
        private uint _height;
        private string? _pipelineCacheMode;
        private double? _pipelineCreationMs;
        private MemoryMeasurementSummary? _capturedMemory;

        public PerfGameWindow(PerfRenderedGame game, GameOptions options, int runIndex, MeasureOptions measureOptions)
            : base(game, options, deferLoad: true)
        {
            _game = game;
            _runIndex = runIndex;
            _options = measureOptions;
            _wallFrameSamples = new double[measureOptions.MeasuredFrames];
            if (measureOptions.EnableRegions)
            {
                string[] characterRegions = HasCharacters(measureOptions.ScenarioId) ? ["game.animate", "render.skin_pack"] : [];
                _regionRecorder = new PerformanceRegionRecorder(
                    [
                        "runtime.update",
                        "runtime.render",
                        "render.visibility",
                        "render.shadow_select",
                        "render.cmd_record",
                        "render.queue_submit",
                        "render.fence_wait",
                        "render.image_acquire",
                        "render.queue_present",
                        .. characterRegions
                    ],
                    measureOptions.MeasuredFrames,
                    measureThreadAllocations: false);
            }
        }

        public override bool MeasureFrameAllocations => _options.EnableAllocations;

        public override void Initialize(IViewportRenderer renderer)
        {
            _initStartTicks = Stopwatch.GetTimestamp();
            base.Initialize(renderer);
            _initMs = Stopwatch.GetElapsedTime(_initStartTicks).TotalMilliseconds;

            if (renderer is IViewportRendererDiagnostics diag)
            {
                var device = renderer.GetSelectedDevice() ?? throw new InvalidOperationException("GPU identity unavailable.");
                _deviceName = $"{diag.DeviceName} ({device.VendorId:X4}:{device.DeviceId:X4})";
                _driverVersion = device.DriverVersion.ToString(CultureInfo.InvariantCulture);
                _apiVersion = diag.ApiVersion?.ToString() ?? "unknown";
                _width = diag.Width;
                _height = diag.Height;
                _previousGpuTimingEnabled = diag.GpuTimingEnabled;
                _previousFrameWaitTimingEnabled = diag.FrameWaitTimingEnabled;
                diag.GpuTimingEnabled = true;
                diag.FrameWaitTimingEnabled = true;
                _diagnosticsConfigured = true;
            }

            if (renderer is IPipelineCacheDiagnostics cacheDiag)
            {
                var cache = cacheDiag.PipelineCacheDiagnostics;
                _pipelineCacheMode = cache.CachePath is null ? "disabled" : cache.LoadedFromDisk ? "warm" : "cold";
                _pipelineCreationMs = Stopwatch.GetElapsedTime(0, cache.PipelineCreationTicks).TotalMilliseconds;
            }
        }

        public override bool OnPresented(IApplicationWindow window, IViewportRenderer renderer, RuntimeFrameTiming timing)
        {
            if (!base.OnPresented(window, renderer, timing))
                return false;

            var diag = renderer as IViewportRendererDiagnostics;
            var presented = renderer.PresentedFrameCount;
            var animateTicks = _game.TakeUpdateTicks();

            if (_warmupCount < _options.WarmupFrames)
            {
                if (!_warmupStarted)
                {
                    _warmupStarted = true;
                    _warmupStartTicks = Stopwatch.GetTimestamp();
                }
                _warmupCount++;
                _warmupSteps = _game.FixedSteps;
                if (_warmupCount == _options.WarmupFrames)
                    _warmupMs = Stopwatch.GetElapsedTime(_warmupStartTicks).TotalMilliseconds;
                return true;
            }

            if (_measuredCount == 0)
            {
                _gpuCorrelator = new GpuTimingCorrelator(presented, _options.MeasuredFrames);
                _gc0Before = GC.CollectionCount(0);
                _gc1Before = GC.CollectionCount(1);
                _gc2Before = GC.CollectionCount(2);
            }

            if (_measuredCount < _options.MeasuredFrames)
            {
                var wallMs = Stopwatch.GetElapsedTime(0, timing.UpdateTicks + timing.RenderTicks).TotalMilliseconds;
                _wallFrameSamples[_measuredCount] = wallMs;
                if (_options.EnableAllocations)
                    _measuredThreadAllocatedBytes += Math.Max(0L, timing.UpdateAllocatedBytes) + Math.Max(0L, timing.RenderAllocatedBytes);

                if (_regionRecorder is not null)
                {
                    _regionRecorder.RecordMilliseconds(0, Stopwatch.GetElapsedTime(0, timing.UpdateTicks).TotalMilliseconds);
                    _regionRecorder.RecordMilliseconds(1, Stopwatch.GetElapsedTime(0, timing.RenderTicks).TotalMilliseconds);
                }

                if (diag is not null)
                {
                    var stats = diag.LastPresentedFrameStats;
                    _drawCallsSum += stats.DrawCalls;
                    if (stats.DrawCalls > _drawCallsMax) _drawCallsMax = stats.DrawCalls;
                    _visibleInstancesSum += stats.VisiblePoses;
                    _submittedTrianglesSum += stats.SubmittedTriangles;
                    _renderCounterSamples++;

                    if (_regionRecorder is not null)
                    {
                        _regionRecorder.RecordMilliseconds(2, Stopwatch.GetElapsedTime(0, stats.VisibilitySelectionTicks).TotalMilliseconds);
                        _regionRecorder.RecordMilliseconds(3, Stopwatch.GetElapsedTime(0, stats.ShadowSelectionTicks).TotalMilliseconds);
                        _regionRecorder.RecordMilliseconds(4, Stopwatch.GetElapsedTime(0, stats.CommandRecordingTicks).TotalMilliseconds);
                        _regionRecorder.RecordMilliseconds(5, Stopwatch.GetElapsedTime(0, stats.QueueSubmitTicks).TotalMilliseconds);
                        _regionRecorder.RecordMilliseconds(6, Stopwatch.GetElapsedTime(0, stats.FenceWaitTicks).TotalMilliseconds);
                        _regionRecorder.RecordMilliseconds(7, Stopwatch.GetElapsedTime(0, stats.ImageAcquireTicks).TotalMilliseconds);
                        _regionRecorder.RecordMilliseconds(8, Stopwatch.GetElapsedTime(0, stats.QueuePresentTicks).TotalMilliseconds);
                        if (HasCharacters(_options.ScenarioId))
                        {
                            _regionRecorder.RecordMilliseconds(9, Stopwatch.GetElapsedTime(0, animateTicks).TotalMilliseconds);
                            _regionRecorder.RecordMilliseconds(10, Stopwatch.GetElapsedTime(0,
                                ((VulkanViewportRenderer)renderer).LastPresentedSkinning.PackTicks).TotalMilliseconds);
                        }
                    }

                    _gpuCorrelator?.RecordMeasuredPresent(presented);
                    if (diag.LastCompletedGpuTiming is { } gpu)
                        _gpuCorrelator?.Observe(gpu.Present, gpu.Milliseconds, gpu.ShadowMilliseconds, gpu.SceneMilliseconds);
                }

                _measuredCount++;
                if (_measuredCount == _options.MeasuredFrames)
                {
                    _measuredSteps = _game.FixedSteps - _warmupSteps;
                    _capturedMemory = HeadlessScenarios.CaptureMemory(
                        _options.EnableAllocations,
                        _measuredThreadAllocatedBytes,
                        _options.MeasuredFrames,
                        _gc0Before,
                        _gc1Before,
                        _gc2Before);

                    if (diag is not null)
                    {
                        _memorySnapshot = diag.GetMemorySnapshot();
                        _hasMemorySnapshot = true;
                        var maxHeaps = Math.Min(diag.MaximumMemoryHeaps, 16);
                        if (maxHeaps > 0)
                        {
                            Span<ViewportMemoryHeapBudget> heaps = stackalloc ViewportMemoryHeapBudget[maxHeaps];
                            var count = diag.QueryMemoryHeapBudgets(heaps);
                            if (count > 0)
                            {
                                Span<MemoryHeapSample> samples = stackalloc MemoryHeapSample[count];
                                for (var i = 0; i < count; i++)
                                {
                                    samples[i] = new MemoryHeapSample(
                                        heaps[i].HeapIndex,
                                        heaps[i].DeviceLocal,
                                        heaps[i].CapacityBytes,
                                        heaps[i].BudgetBytes,
                                        heaps[i].UsageBytes);
                                }
                                _heapTracker.Record(samples);
                            }
                        }
                    }
                }
                return true;
            }

            // Bounded drain outside CPU measurement so in-flight GPU timestamps complete naturally.
            if (diag?.LastCompletedGpuTiming is { } drained)
                _gpuCorrelator?.Observe(drained.Present, drained.Milliseconds, drained.ShadowMilliseconds, drained.SceneMilliseconds);

            _drainCount++;
            if (_drainCount >= BoundedDrainFrames)
            {
                DrainAndRestore(renderer);
                window.Close();
                return false;
            }
            return true;
        }

        private void DrainAndRestore(IViewportRenderer renderer)
        {
            if (renderer is not IViewportRendererDiagnostics diag || !_diagnosticsConfigured)
                return;
            try
            {
                if (diag.CompleteGpuTiming() is { } finalTiming)
                    _gpuCorrelator?.Observe(finalTiming.Present, finalTiming.Milliseconds, finalTiming.ShadowMilliseconds, finalTiming.SceneMilliseconds);
            }
            finally
            {
                diag.GpuTimingEnabled = _previousGpuTimingEnabled;
                diag.FrameWaitTimingEnabled = _previousFrameWaitTimingEnabled;
                _diagnosticsConfigured = false;
            }
        }

        public SingleRenderedOutcome BuildOutcome(double _)
        {
            var measuredSpan = _wallFrameSamples.AsSpan(0, _measuredCount);
            if (!FrameSampleStatistics.TrySummarize(measuredSpan, out var wallDist))
                throw new InvalidOperationException("No measured rendered frames were completed.");

            var gpuSummary = _gpuCorrelator?.Summarize();
            var counters = _renderCounterSamples > 0
                ? new RenderCounterSummary(
                    DrawCallsMean: (int)Math.Round((double)_drawCallsSum / _renderCounterSamples),
                    DrawCallsMax: _drawCallsMax,
                    VisibleInstancesMean: (int)Math.Round((double)_visibleInstancesSum / _renderCounterSamples),
                    SubmittedTrianglesMean: _submittedTrianglesSum / _renderCounterSamples,
                    SampleCount: _renderCounterSamples)
                : null;

            var gpuMemory = _hasMemorySnapshot
                ? new GpuMemorySummary(
                    RetainedDedicatedVramBytes: _memorySnapshot.RetainedDeviceLocalBytes,
                    MemoryBlockPoolBytes: _memorySnapshot.MemoryBlockPoolBytes,
                    TransientStagingBytes: _memorySnapshot.TransientStagingBytes,
                    AllocatorPeakBytes: _memorySnapshot.PeakAllocatedBytes,
                    HeapPeaks: _heapTracker.Supported ? _heapTracker.Peaks.ToArray() : null)
                : new GpuMemorySummary(null, null, null, null, null, "Renderer did not expose a GPU memory snapshot.");

            var shadows = HasCrowd(_options.ScenarioId);
            if (gpuSummary is not { Accounting.ValidSamples: > 0 })
                throw new InvalidOperationException("GPU timestamps were required but no measured presents yielded a sample.");
            var verified = _measuredCount == _options.MeasuredFrames && _game.EffectsReady &&
                _game.ObjectCount == (shadows ? _options.Entities + 1 : 1) &&
                counters is { DrawCallsMean: > 0, SubmittedTrianglesMean: > 0 } &&
                counters.SampleCount == _measuredCount && counters.VisibleInstancesMean >= (shadows ? 2 : 1);

            var run = new PerformanceRunMeasurement(
                RunIndex: _runIndex,
                Startup: new StartupPhaseMetrics(
                    StartClassification: _runIndex == 1 ? "first-window-in-process" : "warm-window-reused-process",
                    ProcessReused: _runIndex > 1,
                    InitMs: _initMs,
                    LoadMs: _game.LoadMs,
                    WarmupMs: _warmupMs,
                    PipelineCacheMode: _pipelineCacheMode ?? "unknown",
                    PipelineCreationMs: _pipelineCreationMs),
                WallFrameTimeMs: wallDist,
                Regions: _regionRecorder?.SummarizeAll() ?? [],
                SimulationSteps: _measuredSteps,
                DiscardedTimeMs: 0.0,
                Memory: _capturedMemory ?? HeadlessScenarios.CaptureMemory(false, 0, _measuredCount, 0, 0, 0),
                GpuTiming: gpuSummary,
                RenderCounters: counters,
                GpuMemory: gpuMemory,
                Invariants: new WorkloadInvariantSummary(
                    Verified: verified,
                    ExpectedSteps: _options.MeasuredFrames,
                    ActualSteps: _measuredCount,
                    ObjectCount: _game.ObjectCount,
                    StateChecksum: string.Create(CultureInfo.InvariantCulture, $"frames={_measuredCount};draws={counters?.DrawCallsMean ?? 0};gpuValid={gpuSummary?.Accounting.ValidSamples ?? 0}"),
                    FailureReason: verified ? null : "Incomplete render workload: check object count, enabled effects and submitted geometry."));

            return new SingleRenderedOutcome(run, _deviceName, _apiVersion, _driverVersion, _width, _height);
        }
    }
}
