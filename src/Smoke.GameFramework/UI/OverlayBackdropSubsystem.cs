using Smoke.Hosting;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;

namespace Smoke.UI;

/// <summary>Reports whether an active overlay or modal menu wants blurred background dimming.</summary>
public interface IOverlayBackdropSource
{
    bool WantsBackdropBlur { get; }
}

/// <summary>
/// Smoothly fades <see cref="IViewportRenderer.BackdropBlur"/> during <see cref="GameHost.RenderFrame"/>
/// based on the registered <see cref="IOverlayBackdropSource"/>.
/// </summary>
public sealed partial class OverlayBackdropSubsystem : GameSubsystem, IRenderSubsystem
{
    private const float FadeSeconds = 0.15f;
    private IOverlayBackdropSource? _source;

    public override int ExecutionOrder => 209;

    protected override void OnInitialize()
    {
        Services.TryGet(out _source);
    }

    public void OnRender(in RenderStepContext context)
    {
        var target = _source?.WantsBackdropBlur == true ? 1f : 0f;
        var step = Math.Clamp(context.RenderDeltaSeconds, 0f, 0.1f) / FadeSeconds;
        context.Renderer.BackdropBlur = ScalarMath.Approach(context.Renderer.BackdropBlur, target, step);
    }
}

/// <summary>Builder extensions for adding <see cref="OverlayBackdropSubsystem"/>.</summary>
public static class OverlayBackdropHostBuilderExtensions
{
    public static GameHostBuilder AddOverlayBackdrop(this GameHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.TryAddSubsystem(new OverlayBackdropSubsystem());
    }
}
