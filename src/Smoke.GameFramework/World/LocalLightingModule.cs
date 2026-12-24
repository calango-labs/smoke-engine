using Smoke.Hosting;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.World;

/// <summary>Frame rendering parameters passed to each registered <see cref="ILocalLightSource"/>.</summary>
public readonly record struct LocalLightCollectionContext(
    IViewportRenderer Renderer,
    Vector3 CameraEye,
    float RenderDeltaSeconds);

/// <summary>
/// Open extension point for contributing dynamic local lights (flashlight, headlights, campfires,
/// street lamps, fire zones) to <see cref="LocalLightingSubsystem"/> without modifying it.
/// </summary>
public interface ILocalLightSource
{
    void CollectLights(in LocalLightCollectionContext context, Span<LocalLight> destination, ref int count);
}

/// <summary>One provider for normal rendering and explicit refreshes such as loading a save.</summary>
public abstract class LocalLightingPresenter : GameSubsystem, IRenderSubsystem
{
    public override int ExecutionOrder => 200;

    protected sealed override void OnRegisterServices(GameServiceRegistry services)
    {
        if (!services.TryAdd(this) && !ReferenceEquals(this, services.GetRequired<LocalLightingPresenter>()))
            throw new InvalidOperationException("Select a single presenter with AddLocalLighting.");
    }

    public void OnRender(in RenderStepContext context)
    {
        if (!context.IsSimulationPaused)
            Submit(context.Renderer, context.CameraEye, context.RenderDeltaSeconds);
    }

    public abstract void Submit(IViewportRenderer renderer, Vector3 cameraEye = default, float renderDeltaSeconds = 0f);
}

/// <summary>Collects contributor lights in order up to the configured capacity.</summary>
public sealed partial class LocalLightingSubsystem(int maxLights = 4) : LocalLightingPresenter
{
    private LocalLight[] _localLights = [];
    public int MaxLights { get; } = Math.Max(maxLights, 1);

    protected override void OnInitialize() => _localLights = new LocalLight[MaxLights];

    public override void Submit(IViewportRenderer renderer, Vector3 cameraEye = default, float renderDeltaSeconds = 0f)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        var sources = Services.GetContributors<ILocalLightSource>();
        var lightCount = 0;
        var collectionContext = new LocalLightCollectionContext(renderer, cameraEye, renderDeltaSeconds);

        for (var i = 0; i < sources.Length && lightCount < _localLights.Length; i++)
            sources[i].CollectLights(in collectionContext, _localLights, ref lightCount);

        renderer.SetLocalLights(_localLights.AsSpan(0, lightCount));
    }
}

/// <summary>Builder extensions for open <see cref="ILocalLightSource"/> composition.</summary>
public static class LocalLightingHostBuilderExtensions
{
    public static GameHostBuilder AddLocalLighting(this GameHostBuilder builder, int maxLights = 4)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.TryAddSubsystem<LocalLightingPresenter>(new LocalLightingSubsystem(maxLights));
    }

    public static GameHostBuilder AddLocalLighting(this GameHostBuilder builder, LocalLightingPresenter presenter) =>
        builder.ReplaceSubsystem<LocalLightingPresenter>(presenter);

    public static GameHostBuilder AddLocalLightSource(this GameHostBuilder builder, ILocalLightSource source)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddContributor(source);
    }
}
