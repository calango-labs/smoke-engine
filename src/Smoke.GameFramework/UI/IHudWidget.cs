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
/// Open extension point for contributing custom HUD overlays/widgets rendered onto <see cref="UICanvas"/>
/// without modifying the host HUD renderer or frame data structs.
/// Draws are issued in normalized virtual coordinates (<see cref="UIVirtualSpace.VirtualHeight"/>) prior
/// to final swapchain scaling.
/// </summary>
public interface IHudWidget
{
    /// <summary>Called by the HUD owner after registration freezes and before the first draw.</summary>
    void Initialize(GameServiceRegistry services) { }

    int Order => 0;

    /// <summary>
    /// When true, this widget stays visible even when a full-screen overlay or station menu is active.
    /// </summary>
    bool VisibleInOverlays => false;

    void Draw(ref UICanvas canvas, GameContext context, float width, float height);
}

/// <summary>Builder extensions for registering <see cref="IHudWidget"/> contributors.</summary>
public static class HudWidgetHostBuilderExtensions
{
    public static GameHostBuilder AddHudWidget(this GameHostBuilder builder, IHudWidget widget)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(widget);
        return builder.AddContributor(widget);
    }

    /// <summary>
    /// Registers a toggleable <see cref="FpsOverlayWidget"/> both as an <see cref="IHudWidget"/>
    /// contributor and as a resolvable service in <see cref="GameServiceRegistry"/>.
    /// </summary>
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
