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

/// <summary>
/// Collects the lights of every source and draws the ones that matter most at the camera: those whose range reaches it, or comes closest
/// to it. The drawn lights keep the order in which the sources gave them.
/// </summary>
/// <remarks>The sources can give up to <see cref="ClusteredLightGrid.MaxLights"/> lights together. Later ones are left out.</remarks>
/// <param name="maxLights">The most lights drawn at once, from 1 to <see cref="ClusteredLightGrid.MaxLights"/>.</param>
public sealed partial class LocalLightingSubsystem(int maxLights = LocalLightingSubsystem.DefaultMaxLights) : LocalLightingPresenter
{
    public const int DefaultMaxLights = 32;

    private LocalLight[] _localLights = [];
    private float[] _distances = [];
    public int MaxLights { get; } = Math.Clamp(maxLights, 1, ClusteredLightGrid.MaxLights);

    protected override void OnInitialize()
    {
        _localLights = new LocalLight[ClusteredLightGrid.MaxLights];
        _distances = new float[ClusteredLightGrid.MaxLights];
    }

    public override void Submit(IViewportRenderer renderer, Vector3 cameraEye = default, float renderDeltaSeconds = 0f)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        var sources = Services.GetContributors<ILocalLightSource>();
        var lightCount = 0;
        var collectionContext = new LocalLightCollectionContext(renderer, cameraEye, renderDeltaSeconds);

        for (var i = 0; i < sources.Length && lightCount < _localLights.Length; i++)
            sources[i].CollectLights(in collectionContext, _localLights, ref lightCount);

        if (lightCount > MaxLights)
            lightCount = KeepNearest(cameraEye, lightCount);
        renderer.SetLocalLights(_localLights.AsSpan(0, lightCount));
    }

    /// <summary>Drops the lights whose range is the furthest from reaching the camera, relative to that range.</summary>
    private int KeepNearest(Vector3 cameraEye, int count)
    {
        var distances = _distances.AsSpan(0, count);
        for (var i = 0; i < count; i++)
        {
            ref readonly var light = ref _localLights[i];
            distances[i] = Vector3.DistanceSquared(light.Position, cameraEye) / MathF.Max(light.Range * light.Range, 1e-6f);
        }
        for (var excess = count - MaxLights; excess > 0; excess--)
        {
            var furthest = 0;
            for (var i = 1; i < count; i++)
            {
                if (distances[i] >= distances[furthest])
                    furthest = i;
            }
            distances[furthest] = float.NegativeInfinity;
        }
        var kept = 0;
        for (var i = 0; i < count; i++)
        {
            if (distances[i] >= 0f)
                _localLights[kept++] = _localLights[i];
        }
        return kept;
    }
}

/// <summary>Builder extensions for open <see cref="ILocalLightSource"/> composition.</summary>
public static class LocalLightingHostBuilderExtensions
{
    public static GameHostBuilder AddLocalLighting(this GameHostBuilder builder, int maxLights = LocalLightingSubsystem.DefaultMaxLights)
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
