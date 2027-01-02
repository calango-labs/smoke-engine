using Smoke.Graphics.Abstractions;
using Smoke.Hosting;

namespace Smoke.UI;

/// <summary>
/// Helpers for the HUD's normalized virtual 1080-pixel-tall layout space, scaled uniformly to the swapchain.
/// </summary>
public static class UIVirtualSpace
{
    public const float VirtualHeight = 1080f;

    public static uint GetVirtualWidth(uint width, uint height) =>
        height == 0 ? 1920u : (uint)MathF.Round(width / (height / VirtualHeight));

    public static float GetVirtualScale(uint height) => height / VirtualHeight;
}

/// <summary>
/// A HUD overlay or menu drawn each frame onto <see cref="UICanvas"/>. Register it with
/// <see cref="HudWidgetHostBuilderExtensions.AddHudWidget"/>.
/// </summary>
public interface IHudWidget
{
    /// <summary>Resolves services. Called once on the renderer thread, after loading and before the first draw.</summary>
    void Initialize(GameServiceRegistry services) { }

    /// <summary>Lower values draw first. Ties keep registration order. Read once, before the first draw.</summary>
    /// <remarks>The renderer draws the text of all widgets above all their boxes, so a box cannot cover the text of another widget.</remarks>
    int Order => 0;

    /// <summary>Draws the widget. Called once per rendered frame on the renderer thread, also while the simulation is paused.</summary>
    /// <param name="canvas">The shared canvas, in the virtual coordinates of <see cref="UIVirtualSpace"/>. They are scaled to the framebuffer after all widgets draw.</param>
    /// <param name="context">The host context.</param>
    /// <param name="width">The virtual width, which follows the aspect ratio of the framebuffer.</param>
    /// <param name="height">The virtual height, always <see cref="UIVirtualSpace.VirtualHeight"/>.</param>
    void Draw(ref UICanvas canvas, GameContext context, float width, float height);
}

/// <summary>Builder extensions for registering <see cref="IHudWidget"/> contributors.</summary>
public static class HudWidgetHostBuilderExtensions
{
    /// <summary>Registers a widget that the host draws in every <see cref="GameHost.RenderFrame"/> with a nonzero drawable size.</summary>
    /// <remarks>
    /// <para>
    /// The widgets own the renderer's UI draw list. Draw all other screen UI through a widget too: a game that calls
    /// <see cref="IUIRenderer.SetUIDrawList"/> itself, such as in its Draw method, replaces the widgets.
    /// </para>
    /// <para>
    /// To choose the fonts, register an <see cref="MsdfFontAtlasSet"/> with <see cref="GameHostBuilder.UseService"/>.
    /// It is given to the renderer before the first draw and replaces an earlier <see cref="IUIRenderer.SetUIFontAtlases"/> call.
    /// Without that service widgets use the built-in monospace font. Do not call SetUIFontAtlases with another set then,
    /// because the glyphs would not match the text layout.
    /// </para>
    /// </remarks>
    public static GameHostBuilder AddHudWidget(this GameHostBuilder builder, IHudWidget widget)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(widget);
        return builder.AddContributor(widget).TryAddSubsystem(new HudWidgetSubsystem());
    }

    /// <summary>
    /// Registers an <see cref="FpsOverlayWidget"/> with <see cref="AddHudWidget"/> and as a service,
    /// so the game can change <see cref="FpsOverlayWidget.Enabled"/> later.
    /// </summary>
    /// <param name="builder">The builder of the host that draws the overlay.</param>
    /// <param name="metrics">The source of the numbers. Also register it with <see cref="GameHostBuilder.AddSubsystem"/>, or the overlay shows zero.</param>
    /// <param name="enabled">Whether the overlay starts visible.</param>
    public static GameHostBuilder AddFpsOverlayWidget(
        this GameHostBuilder builder, FpsMetricsSubsystem metrics, bool enabled = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(metrics);
        var widget = new FpsOverlayWidget(metrics) { Enabled = enabled };
        return builder
            .UseService(widget)
            .AddHudWidget(widget);
    }
}
