using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.UI;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class HudWidgetTests
{
    private sealed class HudGame(Action<GameHostBuilder>? configure = null, MsdfFontAtlasSet? rendererFonts = null) : Game
    {
        protected override void Configure(GameHostBuilder host) => configure?.Invoke(host);
        protected override void Update(float deltaTime) { }
        protected override void ConfigureRenderer(IViewportRenderer renderer)
        {
            if (rendererFonts is not null)
                renderer.SetUIFontAtlases(rendererFonts);
        }
    }

    private sealed class BoxWidget(int order, float x) : IHudWidget
    {
        public int Initialized;
        public bool DrawnBeforeInitialize;
        public Vector2 Size;
        public MsdfFontAtlasSet? Fonts;
        public int Order => order;

        public void Initialize(GameServiceRegistry services)
        {
            Assert.True(services.IsFrozen);
            Initialized++;
        }

        public void Draw(ref UICanvas canvas, GameContext context, float width, float height)
        {
            DrawnBeforeInitialize |= Initialized == 0;
            Size = new(width, height);
            Fonts = canvas.Fonts;
            canvas.DrawBox(new UIRect(x, 90, 30, 60), default, default);
            canvas.DrawText(FontRole.FieldReportBody, "Hi", new(x, 90), 30, default);
        }
    }

    private static ApplicationWindowTests.NullViewportRenderer Start(GameWindow window)
    {
        var renderer = new ApplicationWindowTests.NullViewportRenderer();
        window.Initialize(renderer);
        return renderer;
    }

    [Fact]
    public void RegisteredWidgetsDrawInOrderScaledToTheFramebuffer()
    {
        BoxWidget last = new(5, 300), first = new(-1, 0), tie = new(5, 600);
        using var window = new GameWindow(new HudGame(host => host.AddHudWidget(last).AddHudWidget(first).AddHudWidget(tie)));
        var renderer = Start(window);
        Assert.Equal(0, first.Initialized);

        window.Update(renderer, 0u, 0u);
        Assert.Equal(0, renderer.UISubmissions);
        window.Update(renderer, 1280u, 720u);
        window.Update(renderer, 1280u, 720u);

        foreach (var widget in new[] { last, first, tie })
        {
            Assert.Equal(1, widget.Initialized);
            Assert.False(widget.DrawnBeforeInitialize);
        }
        Assert.Equal(2, renderer.UISubmissions);
        Assert.Equal(new Vector2(1920, 1080), first.Size);
        var panels = renderer.SubmittedUI!.Panels;
        Assert.Equal(3, panels.Length);
        Assert.Equal(0f, panels[0].MinPosition.X, 3);
        Assert.Equal(200f, panels[1].MinPosition.X, 3);
        Assert.Equal(400f, panels[2].MinPosition.X, 3);
        Assert.Equal(60f, panels[0].MinPosition.Y, 3);
        Assert.Equal(100f, panels[0].MaxPosition.Y, 3);
        Assert.Equal(6, renderer.SubmittedUI.GlyphCount);

        window.Update(renderer, 2560u, 2160u);
        Assert.Equal(new Vector2(1280, 1080), first.Size);
        Assert.Equal(180f, renderer.SubmittedUI.Panels[0].MinPosition.Y, 3);
    }

    [Fact]
    public void HostSkipsWidgetsWithoutADrawableSize()
    {
        var widget = new BoxWidget(0, 0);
        using var host = new GameHostBuilder().AddHudWidget(widget).Build();
        host.Initialize();
        var renderer = new ApplicationWindowTests.NullViewportRenderer();
        foreach (var (width, height) in new[] { (0u, 0u), (1280u, 0u), (0u, 720u) })
            host.RenderFrame(new RenderStepContext(renderer, default, 0, 1, false, DrawableWidth: width, DrawableHeight: height));
        Assert.Equal(0, renderer.UISubmissions);
        Assert.Equal(0, widget.Initialized);
    }

    [Fact]
    public void GamesWithoutWidgetsRegisterAndSubmitNothing()
    {
        using var window = new GameWindow(new HudGame());
        var renderer = Start(window);
        window.Update(renderer, 1280u, 720u);
        Assert.Equal(0, renderer.UISubmissions);
        Assert.Equal(2, window.Host.Subsystems.Length);
        foreach (var subsystem in window.Host.Subsystems)
            Assert.IsNotAssignableFrom<IRenderSubsystem>(subsystem);
    }

    [Fact]
    public void FontServiceReachesWidgetsAndRendererOverEarlierRendererFonts()
    {
        var service = MsdfFontAtlasSet.CreateMonospaceFallback();
        var other = MsdfFontAtlasSet.CreateMonospaceFallback();
        var widget = new BoxWidget(0, 0);
        using (var window = new GameWindow(new HudGame(host => host.UseService(service).AddHudWidget(widget), other)))
        {
            var renderer = Start(window);
            window.Update(renderer, 1280u, 720u);
            Assert.Same(service, widget.Fonts);
            Assert.Same(service, renderer.UIFonts);
        }

        using var withoutService = new GameWindow(new HudGame(host => host.AddHudWidget(new BoxWidget(0, 0)), other));
        var untouched = Start(withoutService);
        withoutService.Update(untouched, 1280u, 720u);
        Assert.Same(other, untouched.UIFonts);
    }

    [Fact]
    public void WidgetFramesDoNotAllocateAfterWarmUp()
    {
        using var window = new GameWindow(new HudGame(host => host.AddHudWidget(new BoxWidget(0, 0)).AddHudWidget(new BoxWidget(1, 90))));
        var renderer = Start(window);
        for (var i = 0; i < 100; i++)
            window.Update(renderer, 1280u, 720u);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            window.Update(renderer, 1280u, 720u);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void FpsOverlayDrawsMeasuredFramesOnlyWhileEnabled()
    {
        var metrics = new FpsMetricsSubsystem();
        using var window = new GameWindow(new HudGame(host => host.AddSubsystem(metrics).AddFpsOverlayWidget(metrics, enabled: true)));
        var renderer = Start(window);
        window.Present(renderer, window.StepFrame(0.25, Vector3.Zero));

        Assert.Equal(4, metrics.DisplayedFps);
        Assert.Equal(1, renderer.SubmittedUI!.PanelCount);
        Assert.Equal("4FPS250.0ms".Length, renderer.SubmittedUI.GlyphCount);

        window.Host.Services.GetRequired<FpsOverlayWidget>().Enabled = false;
        window.Present(renderer, window.StepFrame(0.25, Vector3.Zero));
        Assert.Equal(0, renderer.SubmittedUI.PanelCount);
        Assert.Equal(0, renderer.SubmittedUI.GlyphCount);
    }
}
