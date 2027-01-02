using Smoke.Graphics.Abstractions;
using Smoke.Hosting;

namespace Smoke.UI;

/// <summary>Draws the registered <see cref="IHudWidget"/> contributors. Added only by <see cref="HudWidgetHostBuilderExtensions.AddHudWidget"/>.</summary>
internal sealed partial class HudWidgetSubsystem : GameSubsystem, IRenderSubsystem
{
    private UIDrawList _drawList = null!;
    private MsdfFontAtlasSet _fonts = null!;
    private bool _ownsRendererFonts;
    private IHudWidget[]? _widgets;

    // Other render subsystems can still change what widgets show in this frame.
    public override int ExecutionOrder => int.MaxValue;

    protected override void OnInitialize()
    {
        _drawList = new UIDrawList();
        _ownsRendererFonts = Services.TryGet<MsdfFontAtlasSet>(out var fonts);
        _fonts = fonts ?? MsdfFontAtlasSet.CreateMonospaceFallback();
    }

    public void OnRender(in RenderStepContext context)
    {
        if (context.DrawableWidth == 0 || context.DrawableHeight == 0)
            return;

        var widgets = _widgets ??= PrepareWidgets(context.Renderer);
        float width = UIVirtualSpace.GetVirtualWidth(context.DrawableWidth, context.DrawableHeight);
        var canvas = new UICanvas(_drawList, _fonts);
        _drawList.Begin();
        foreach (var widget in widgets)
            widget.Draw(ref canvas, Context, width, UIVirtualSpace.VirtualHeight);
        _drawList.ScaleSince(0, 0, UIVirtualSpace.GetVirtualScale(context.DrawableHeight));
        context.Renderer.SetUIDrawList(_drawList);
    }

    private IHudWidget[] PrepareWidgets(IViewportRenderer renderer)
    {
        if (_ownsRendererFonts)
            renderer.SetUIFontAtlases(_fonts);
        // OrderBy is stable, so equal orders keep registration order.
        var widgets = Services.GetContributors<IHudWidget>().ToArray().OrderBy(static widget => widget.Order).ToArray();
        foreach (var widget in widgets)
            widget.Initialize(Services);
        return widgets;
    }
}
