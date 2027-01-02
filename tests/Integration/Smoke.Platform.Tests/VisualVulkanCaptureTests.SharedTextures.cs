using Smoke.Assets;
using Smoke.Assets.Authoring.World;
using Smoke.Assets.Gltf;
using Smoke.Assets.World;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.Inspection.Visual;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Platform.Windows;
using Smoke.Testing;
using System.Numerics;
using System.Runtime.InteropServices;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    [Fact]
    [Trait("Category", "VisualVulkan")]
    public async Task WorldModelsShareOneTextureOnDiskAndInMemory()
    {
        EnsureVulkanOrSkipOrFail();
        if (!OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("smoke-shared-textures-").FullName;
        try
        {
            var one = await MeasureTexturedWorldAsync(Path.Combine(root, "one"), models: 1);
            var four = await MeasureTexturedWorldAsync(Path.Combine(root, "four"), models: 4);
            TestContext.Current.TestOutputHelper?.WriteLine($"one={one} four={four}");

            Assert.True(four.Disk < one.Disk * 1.2, $"Disk bytes: {one.Disk} with one model, {four.Disk} with four.");
            Assert.Equal(one.Cpu, four.Cpu);
            Assert.True(four.Gpu < one.Gpu * 1.2, $"GPU bytes: {one.Gpu} with one model, {four.Gpu} with four.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Boxes whose base color is their own and whose emission is the same image, listed in varying order.</summary>
    private sealed class SharedTextureGame(bool shared) : Game
    {
        public GameScene World => Scene;

        protected override void Load()
        {
            var stripes = Checker(0, 0, 200) with { IsShared = shared };
            for (var i = 0; i < 4; i++)
            {
                var own = Checker((byte)(60 * i), 160, 0);
                var box = Primitives.Box(new(1.5f));
                var material = box.Mesh.Materials.Span[0] with
                {
                    BaseColorTextureIndex = 0,
                    EmissiveTextureIndex = 1,
                    EmissiveRed = 1f,
                    EmissiveGreen = 1f,
                    EmissiveBlue = 1f
                };
                // The box has no texture coordinates of its own.
                MeshVertex[] vertices = [.. box.Mesh.Vertices.ToArray().Select(v =>
                    new MeshVertex(v.X, v.Y, v.Z, 1, 1, 1, v.NX, v.NY, v.NZ, v.X + v.Z + 0.5f, v.Y + v.Z * 0.5f + 0.5f))];
                var mesh = new MeshData($"box{i}", vertices, box.Mesh.Indices.ToArray(), box.Mesh.Primitives.ToArray(), [material]);
                // The last box also lists the shared image twice.
                RgbaTextureImage[] images = i switch { 0 => [own, stripes], 3 => [stripes, stripes, own], _ => [stripes, own] };
                MeshTexture[] textures = i switch
                {
                    0 => [new(0, default), new(1, default)],
                    3 => [new(2, default), new(1, default)],
                    _ => [new(1, default), new(0, default)]
                };
                Scene.Add(new MeshVisual(mesh, Vector3.One, images, textures), new(i * 2f - 3f, 0f, 0f));
            }

            static RgbaTextureImage Checker(byte red, byte green, byte blue)
            {
                var pixels = new byte[256 * 256 * 4];
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    var on = ((i / 4 % 256 / 64) + (i / 4 / 256 / (blue > 0 ? 64 : 32))) % 2 == 0;
                    (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = on ? (red, green, blue, (byte)255) : ((byte)0, (byte)0, (byte)0, (byte)255);
                }
                return CookedTexture.CookFromRgba(new RgbaTextureImage(256, 256, pixels), format: TexturePixelFormat.Bc1Rgba).ToGpuImage();
            }
        }

        protected override void Update(float deltaTime) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "VisualVulkan")]
    public async Task SharedImagesDrawLikeSeparateOnes(bool streaming)
    {
        EnsureVulkanOrSkipOrFail();
        var root = SkinnedOutputDirectory($"shared-images-{streaming}");
        var separate = await CaptureAsync(false);
        var shared = await CaptureAsync(true);
        Assert.True(separate.Pixels.Span.SequenceEqual(shared.Pixels.Span), $"The images differ. evidence={root}");
        DeleteTemporaryOutput(root);

        async Task<VisualImageBuffer> CaptureAsync(bool share)
        {
            var messages = new List<string>();
            await using var session = await GameTestSession<SharedTextureGame>.CreateAsync(() => new SharedTextureGame(share),
                cancellationToken: TestContext.Current.CancellationToken);
            session.StepFrames(1, 1d / 60d);
            var result = await VisualVulkanCaptureSession.CaptureExistingSessionAsync(session, static g => g.World,
                [new VisualCaptureStage<SharedTextureGame>("boxes", "front", Look(new(1f, 2f, 6f), Vector3.Zero, 60f),
                    Path.Combine(root, $"shared-{share}.png"))],
                width: 960, height: 540, warmupFrames: 30,
                configureRenderer: (renderer, preset) =>
                {
                    var info = VisualDeterministicRenderer.Configure(renderer, preset);
                    renderer.MipStreaming = streaming ? TextureMipStreamingSettings.Default : TextureMipStreamingSettings.Disabled;
                    return info;
                },
                vulkanValidation: true,
                validationMessageHandler: message => { lock (messages) messages.Add(message); },
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.DoesNotContain(messages, IsRendererMessage);
            var capture = Assert.Single(result.Captures);
            Assert.True(capture.Succeeded, $"{capture.ErrorCode}: {capture.ErrorMessage}");
            return capture.Image!;
        }
    }

    /// <summary>Bytes of a cooked world whose models differ in shape and use the same 1024x1024 image.</summary>
    private static async Task<(long Disk, long Cpu, long Gpu)> MeasureTexturedWorldAsync(string root, int models)
    {
        var token = TestContext.Current.CancellationToken;
        var pixels = new byte[1024 * 1024 * 4];
        new Random(7).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        var quad = ParticleSystem.CreateBillboardQuadMesh();
        var world = new GlbSceneSpec("w",
            [.. Enumerable.Range(0, models).Select(i => new GlbSceneNodeSpec($"n{i}", null, i, new Vector3(i, 0f, 0f),
                Extras: [ImportedExtraProperty.FromString("semanticId", $"n{i}")]))],
            [.. Enumerable.Range(0, models).Select(i => new GlbSceneMeshSpec($"m{i}",
                [.. quad.Vertices.ToArray().Select(v => new MeshVertex(v.X * (i + 1), v.Y, v.Z, 1, 1, 1, 0, 0, 1, v.U, v.V))],
                quad.Indices.ToArray(), [new MeshPrimitive(0, (uint)quad.Indices.Length, 0)]))],
            [MeshMaterial.PreviewDefault with { BaseColorTextureIndex = 0 }],
            Images: [new ImportedImage("i", ImportedImageFormat.Png, PngImageWriter.Encode(pixels, 1024, 1024))],
            Textures: [new MeshTexture(0, default)]);
        var source = Path.Combine(root, "w.glb");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(source, GlbSceneWriter.Encode(world));
        var output = Path.Combine(root, "out");
        var cook = await GlbWorldPipeline.CookWorldAsync(source, output, null, token);
        Assert.True(cook.Published, string.Join(Environment.NewLine, cook.ValidationReport.Findings.Select(f => f.Message)));
        var disk = new DirectoryInfo(output).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

        var scene = new GameScene();
        (await AuthoredWorld.LoadAsync(cook.IndexPath!, token)).Populate(scene);
        var recorder = new RecordingViewportRenderer();
        scene.Initialize(recorder);
        var cpu = recorder.Batches.SelectMany(static b => b.Images)
            .Select(static i => { MemoryMarshal.TryGetArray(i.Pixels, out var a); return a.Array!; })
            .Distinct().Sum(static a => (long)a.Length);

        using var window = new WindowsApplicationWindow("Smoke Shared Textures", 320, 180, resizable: false);
        using var renderer = new VulkanViewportRenderer(VulkanSurfaceTarget.Win32(window.Handle, window.ModuleHandle), validation: true);
        var diagnostics = (IViewportRendererDiagnostics)renderer;
        for (var i = 0; i < 3; i++)
            renderer.RenderFrame(320, 180);
        var before = diagnostics.GetMemorySnapshot().RetainedDeviceLocalBytes;
        var batches = recorder.Batches.Select(b => renderer.AddMeshBatch(b.Mesh,
            [new ViewportMeshInstance(Vector3.Zero, Quaternion.Identity, Vector3.One)], b.Images, b.Textures)).ToArray();
        for (var i = 0; i < 3; i++)
            renderer.RenderFrame(320, 180);
        var gpu = (long)(diagnostics.GetMemorySnapshot().RetainedDeviceLocalBytes - before);

        // The image stays until the last model that uses it is gone.
        foreach (var batch in batches)
        {
            renderer.RemoveMeshBatch(batch);
            for (var i = 0; i < 6; i++)
                renderer.RenderFrame(320, 180);
        }
        diagnostics.TrimTransientMemory();
        renderer.RenderFrame(320, 180);
        Assert.Equal(before, diagnostics.GetMemorySnapshot().RetainedDeviceLocalBytes);
        return (disk, cpu, gpu);
    }
}
