using Smoke.Graphics.Abstractions;
using Smoke.Platform;
using Smoke.Runtime;

namespace Smoke;

/// <summary>Draws frames for <see cref="HiddenWindow"/>. Every call comes from the window thread.</summary>
internal interface IHiddenWindowFrames
{
    void Initialize(IViewportRenderer renderer);
    void Draw(IViewportRenderer renderer);

    /// <summary>Runs after a successful present. Returns false to close the window.</summary>
    bool OnPresented(IViewportRenderer renderer);
    void OnShutdown(IViewportRenderer renderer);
}

/// <summary>Renders without showing a window. It keeps the runtime and the graphics backend out of the testing library.</summary>
internal static class HiddenWindow
{
    public static Task RunAsync(string title, int width, int height, IHiddenWindowFrames frames, bool vulkanValidation,
        Action<string>? validationMessageHandler, CancellationToken cancellationToken) =>
        SmokeRuntime.RunAsync(
            title,
            width,
            height,
            new Application(frames),
            validationMessageHandler,
            options: new RuntimeOptions
            {
                ShowWindow = false,
                Resizable = false,
                VulkanValidation = vulkanValidation,
                PipelineCacheDirectory = "off"
            },
            cancellationToken: cancellationToken);

    private sealed class Application(IHiddenWindowFrames frames) : IRuntimeApplication<IViewportRenderer>
    {
        public void Initialize(IViewportRenderer renderer) => frames.Initialize(renderer);

        public bool ProcessInput(IViewportRenderer renderer, in InputEvent input) => true;

        public void Update(IViewportRenderer renderer, bool drawable)
        {
            if (drawable)
                frames.Draw(renderer);
        }

        public bool OnPresented(IApplicationWindow window, IViewportRenderer renderer, RuntimeFrameTiming timing) =>
            frames.OnPresented(renderer);

        public void OnShutdown(IViewportRenderer renderer) => frames.OnShutdown(renderer);
    }
}
