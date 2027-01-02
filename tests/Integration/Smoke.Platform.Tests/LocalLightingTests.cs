using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.World;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class LocalLightingTests
{
    private sealed class Lamps(params LocalLight[] lights) : ILocalLightSource
    {
        public void CollectLights(in LocalLightCollectionContext context, Span<LocalLight> destination, ref int count)
        {
            foreach (var light in lights)
            {
                if (count < destination.Length)
                    destination[count++] = light;
            }
        }
    }

    private static LocalLight Lamp(float x, float range = 5f) => LocalLight.Point(new(x, 0f, 0f), Vector3.One, 1f, range);

    private static float[] Drawn(Vector3 eye, int maxLights, params Lamps[] sources)
    {
        using var builder = new GameHostBuilder();
        var lighting = new LocalLightingSubsystem(maxLights);
        builder.AddLocalLighting(lighting);
        foreach (var source in sources)
            builder.AddLocalLightSource(source);
        using var host = builder.Build();
        host.Initialize();
        var renderer = new RecordingViewportRenderer();
        lighting.Submit(renderer, eye);
        return [.. renderer.LocalLights.Select(static light => light.Position.X)];
    }

    [Fact]
    public void TheLightsNearTheCameraAreDrawnWhateverTheirOrder()
    {
        var street = new Lamps([.. Enumerable.Range(0, 20).Select(static i => Lamp(i * 10f))]);

        Assert.Equal([0f, 10f, 20f], Drawn(new(1f, 0f, 0f), 3, street));
        Assert.Equal([150f, 160f, 170f], Drawn(new(160f, 0f, 0f), 3, street));
        Assert.Equal([190f, 189f], Drawn(new(190f, 0f, 0f), 2, street, new Lamps(Lamp(189f))));
    }

    [Fact]
    public void ALightThatReachesTheCameraWinsOverANearerOneThatDoesNot() =>
        Assert.Equal([40f], Drawn(Vector3.Zero, 1, new Lamps(Lamp(10f, range: 2f), Lamp(40f, range: 100f))));

    [Fact]
    public void EveryLightIsDrawnWithinTheLimit()
    {
        var lamps = new Lamps([.. Enumerable.Range(0, 300).Select(static i => Lamp(i))]);

        Assert.Equal(LocalLightingSubsystem.DefaultMaxLights, Drawn(Vector3.Zero, LocalLightingSubsystem.DefaultMaxLights, lamps).Length);
        Assert.Equal(ClusteredLightGrid.MaxLights, Drawn(Vector3.Zero, 1000, lamps).Length);
        Assert.Equal([3f, 1f], Drawn(Vector3.Zero, 2, new Lamps(Lamp(3f), Lamp(1f))));
    }
}
