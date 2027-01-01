using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Platform;
using Smoke.Runtime;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    private sealed class SmallShadowMapApplication : IRuntimeApplication<IViewportRenderer>
    {
        private int _frame;

        public ulong BytesAfterLoadingFrames { get; private set; }
        public ulong BytesAfterSceneFrames { get; private set; }
        public int ShadowCasters { get; private set; }

        // Long enough for the runtime to draw at least one loading frame.
        public void Prepare(Action<float> reportProgress) => Thread.Sleep(200);

        public void Initialize(IViewportRenderer renderer)
        {
            var vulkan = (VulkanViewportRenderer)renderer;
            BytesAfterLoadingFrames = vulkan.ShadowMapBytes;
            renderer.SetBatchPreview("Small shadow map", new(-5f), new(5f));
            renderer.SetCamera(Look(new(0f, 3f, 9f), Vector3.Zero));
            renderer.AddMeshBatch(Primitives.Box(Vector3.One).Mesh, [Pose(Vector3.Zero)]);
            vulkan.ShadowsEnabled = true;
            vulkan.ShadowMapSize = 1024;
        }

        public bool ProcessInput(IViewportRenderer renderer, in InputEvent input) => true;

        public void Update(IViewportRenderer renderer, bool drawable) { }

        public bool OnPresented(IApplicationWindow window, IViewportRenderer renderer, RuntimeFrameTiming timing)
        {
            var vulkan = (VulkanViewportRenderer)renderer;
            BytesAfterSceneFrames = vulkan.ShadowMapBytes;
            ShadowCasters = vulkan.LastPresentedShadows.Casters;
            return ++_frame < 4;
        }
    }

    [Fact]
    [Trait("Category", "VisualVulkan")]
    public void LoadingFramesDoNotAllocateTheDefaultShadowMap()
    {
        EnsureVulkanOrSkipOrFail();
        var application = new SmallShadowMapApplication();
        var messages = new List<string>();
        SmokeRuntime.Run("Smoke Small Shadow Map", 320, 180, application, messages.Add, new RuntimeOptions
        {
            ShowWindow = false,
            Resizable = false,
            VulkanValidation = Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1",
            PipelineCacheDirectory = "off"
        });

        Assert.DoesNotContain(messages, IsRendererMessage);
        Assert.InRange(application.BytesAfterLoadingFrames, 1UL, 1024UL * 1024);
        Assert.NotEqual(0, application.ShadowCasters);
        // Cascades of 1024 texels, well below the 64 MiB that the default size takes.
        Assert.InRange(application.BytesAfterSceneFrames, 8UL * 1024 * 1024, 32UL * 1024 * 1024);
    }
}
