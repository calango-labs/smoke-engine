using Smoke.Hosting;
using Smoke.Graphics.Abstractions;
using Smoke.Physics;

namespace Smoke.World;

/// <summary>
/// Runtime environment inputs needed by <see cref="RainPresentationSubsystem"/> (physics raycasts,
/// water surface interception, and temporary suppression such as showcases).
/// </summary>
public interface IRainEnvironmentSource
{
    IRaycastSource? Physics => null;
    IRainImpactSurface? AdditionalSurface => null;
    bool IsSuppressed => false;
}

/// <summary>
/// Streams <see cref="RainPresentation"/> particles during <see cref="GameHost.RenderFrame"/>
/// driven automatically by the registered <see cref="IWeatherState"/>.
/// </summary>
public abstract class RainPresenter : GameSubsystem, IRenderSubsystem, IRendererResourceOwner
{
    public override int ExecutionOrder => 205;
    public abstract void OnRender(in RenderStepContext context);
    public abstract void ReleaseRendererResources();
    protected override void OnShutdown() => ReleaseRendererResources();
}

public sealed partial class RainPresentationSubsystem(RainOptions options) : RainPresenter
{
    private IRainEnvironmentSource environmentSource = null!;
    private IWeatherState _weather = null!;
    private IRaycastSource? _queries;

    protected override void OnInitialize()
    {
        environmentSource = Services.GetRequired<IRainEnvironmentSource>();
        _weather = Services.GetRequired<IWeatherState>();
        Services.TryGet(out _queries);
    }

    private RainPresentation? _rain;
    private IViewportRenderer? _initializedRenderer;

    public override void OnRender(in RenderStepContext context)
    {
        var physics = environmentSource.Physics ?? _queries;
        if (environmentSource.IsSuppressed || (physics is null && environmentSource.AdditionalSurface is null))
            return;

        if (_rain is null || !ReferenceEquals(_initializedRenderer, context.Renderer))
        {
            _rain?.Dispose();
            _rain = new RainPresentation(context.Renderer, options);
            _initializedRenderer = context.Renderer;
        }

        var weather = _weather;
        _rain.Update(
            physics,
            context.CameraEye,
            context.RenderDeltaSeconds,
            weather.RainIntensityAt(context.CameraEye),
            weather.WindDirectionNormalized * weather.WindSpeedMetersPerSecond,
            submerged: context.CameraSubmersionMeters > 0f,
            additionalSurface: environmentSource.AdditionalSurface);
    }

    public override void ReleaseRendererResources()
    {
        _rain?.Dispose();
        _rain = null;
        _initializedRenderer = null;
    }

}

public static class RainHostBuilderExtensions
{
    public static GameHostBuilder AddRain(this GameHostBuilder builder, RainPresenter presenter) =>
        builder.ReplaceSubsystem<RainPresenter>(presenter);

    public static GameHostBuilder AddRain(this GameHostBuilder builder, IRainEnvironmentSource environmentSource,
        RainOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(environmentSource);
        options ??= new RainOptions();
        options.Validate();
        return builder.TryUseDefaultService(environmentSource)
            .TryAddSubsystem<RainPresenter>(new RainPresentationSubsystem(options));
    }
}
