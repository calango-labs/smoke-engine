#!/usr/bin/env dotnet
#:property PublishAot=true
#:property IsAotCompatible=true
#:project ../../src/Smoke/Smoke.csproj

using Smoke;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.World;
using System.Numerics;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
await Game.RunAsync<CloudBenchmark>(options =>
{
    options.Window.Title = "Smoke cloud benchmark";
    options.Window.Width = 961;
    options.Window.Height = 541;
    options.Window.Resizable = false;
    options.Graphics.DefaultPreset = GraphicsQualityLevel.High;
}, timeout.Token);
return CloudBenchmark.Completed ? 0 : 1;

internal sealed class CloudBenchmark : Game
{
    private const int Frames = 100, Warmup = 30;
    private readonly double[] _samples = new double[Frames - Warmup];
    private VolumetricCloudNoise _field = null!;
    private int _frame, _count, _errors;
    private ulong _lastPresent;
    private byte[] _clear = [];
    public static bool Completed { get; private set; }

    protected override ValueTask LoadAsync(CancellationToken token)
    {
        _field = CloudField.Generate(17, cancellationToken: token);
        var marker = Scene.Add(Primitives.Box(new(2, 6, 2)), default, new(.75f, .2f, .1f));
        Camera.Follow(marker);
        Camera.Pitch = .22f;
        Camera.Distance = 12;
        return ValueTask.CompletedTask;
    }

    protected override void Update(float deltaTime) { }

    protected override void ConfigureRenderer(IViewportRenderer renderer)
    {
        var vk = (VulkanViewportRenderer)renderer;
        Console.WriteLine($"{renderer.DeviceName}, {renderer.Width}x{renderer.Height}, validation={vk.ValidationEnabled}");
        vk.ValidationMessage += message =>
        {
            Console.Error.WriteLine(message);
            Interlocked.Increment(ref _errors);
        };
        renderer.Atmosphere = new ViewportAtmosphere(new(.47f, .78f, .95f), new(.09f, .36f, .78f),
            14, 85, new(.5f, .64f, .85f), new(.28f, .28f, .37f), toneMappingEnabled: true);
        ((IViewportRendererDiagnostics)renderer).GpuTimingEnabled = true;
    }

    protected override void Draw(IViewportRenderer renderer)
    {
        var sky = (IVolumetricCloudRenderer)renderer;
        var diagnostics = (IViewportRendererDiagnostics)renderer;
        int stage = _frame / Frames, n = _frame % Frames;
        if (stage < 4)
        {
            if (n == 0 && stage > 0)
            {
                if (stage == 1) sky.SetVolumetricCloudNoise(_field);
                sky.VolumetricClouds = new VolumetricCloudSettings().WithQuality((VolumetricCloudQuality)(stage - 1));
            }
            if (stage > 0)
            {
                var delta = new Vector3(n * 1.5f, 0, n * .5f);
                sky.VolumetricCloudDrift = new(delta, delta, delta, delta, default);
            }
            if (n >= Warmup && diagnostics.LastCompletedGpuTiming is { } timing && timing.Present > _lastPresent)
            {
                _lastPresent = timing.Present;
                _samples[_count++] = timing.Milliseconds;
            }
            if (n == Frames - 1)
            {
                if (_count < 60) throw new InvalidOperationException("Insufficient distinct GPU timings.");
                Array.Sort(_samples, 0, _count);
                var bytes = ((VulkanViewportRenderer)renderer).CloudImageBytes();
                if ((stage == 0) != (bytes == 0)) throw new InvalidOperationException("Unexpected cloud image allocation.");
                Console.WriteLine($"{(stage == 0 ? "Off" : ((VolumetricCloudQuality)(stage - 1)).ToString())} " +
                    $"n={_count} median={_samples[_count / 2]:F3}ms p95={_samples[(_count - 1) * 95 / 100]:F3}ms " +
                    $"cloudImageBytes={bytes}");
                _count = 0;
            }
        }
        else
        {
            CheckImages((VulkanViewportRenderer)renderer, sky, n);
        }
        _frame++;
    }

    private void CheckImages(VulkanViewportRenderer vk, IVolumetricCloudRenderer sky, int n)
    {
        var clear = new VolumetricCloudSettings().WithQuality(VolumetricCloudQuality.Light) with
        {
            Coverage = 0, PlanetRadius = 6_371_000
        };
        if (n == 0)
        {
            vk.FrameReadbackEnabled = true;
            sky.VolumetricCloudDrift = default;
            sky.VolumetricClouds = clear;
        }
        if (n % 20 == 19) vk.RequestFrameReadback();
        if (n == 0 || n % 20 != 0) return;
        var pixels = vk.ReadPresentedFrameRgba();
        if (n == 20)
        {
            _clear = pixels;
            sky.VolumetricClouds = clear with { Coverage = .7f };
            return;
        }
        if (pixels.Length != _clear.Length || pixels.Length == 0) throw new InvalidOperationException("Invalid readback.");
        long difference = 0;
        for (int i = 0; i < pixels.Length; i++)
            difference += Math.Abs(pixels[i] - _clear[i]);
        double error = (double)difference / pixels.Length;
        Console.WriteLine($"Frame {n} mean byte difference from clear sky = {error:F3}");
        if (n == 40 || n == 60)
        {
            if (error < 1) throw new InvalidOperationException("Missing cloud layer.");
            if (n == 40) CheckCloudContrast(pixels, (int)vk.Width, (int)vk.Height);
            sky.VolumetricClouds = n == 40 ? clear with { HighClouds = new(7000, .8f, .65f) } : clear;
            return;
        }
        if (error > 1 || Volatile.Read(ref _errors) != 0)
            throw new InvalidOperationException("Stale cloud history or validation diagnostics.");
        Completed = true;
        Window.Close();
    }

    // Compare the same sight lines against clear sky, excluding the centre marker and the ground.
    private void CheckCloudContrast(byte[] pixels, int width, int height)
    {
        int brighter = 0, darker = 0;
        for (int y = 0; y < height / 2; y++)
        for (int x = 0; x < width; x++)
        {
            if (Math.Abs(x - width / 2) < width / 8) continue;
            int i = (y * width + x) * 4;
            int change = (pixels[i] - _clear[i]) + 2 * (pixels[i + 1] - _clear[i + 1]) + (pixels[i + 2] - _clear[i + 2]);
            if (change > 4 * 20) brighter++;
            if (change < -4 * 20) darker++;
        }
        Console.WriteLine($"Cloud highlights={brighter} shadows={darker}");
        if (Math.Min(brighter, darker) < width * height / 100)
            throw new InvalidOperationException("The cloud field lost its lit tops or shaded bases.");
    }
}
