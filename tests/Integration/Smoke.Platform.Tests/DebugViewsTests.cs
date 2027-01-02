using Smoke.Debugging;
using Smoke.Graphics.Abstractions;
using Smoke.Navigation;
using Smoke.Perception;
using Smoke.Physics;
using Smoke.Presentation;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class DebugViewsTests
{
    private class FakeRenderer : System.Reflection.DispatchProxy
    {
        public readonly List<DebugDrawList?> Lists = new(4096);

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IViewportRenderer.SetDebugDrawList))
                Lists.Add((DebugDrawList?)args![0]);
            return null;
        }

        public static (IViewportRenderer Renderer, FakeRenderer State) Create()
        {
            var renderer = Create<IViewportRenderer, FakeRenderer>();
            return (renderer, (FakeRenderer)(object)renderer);
        }
    }

    [Fact]
    public void LayersThatAreOffCostNothingAndEachLayerDrawsAlone()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new(20f, 1f, 20f), new(0f, -0.5f, 0f));
        world.AddDynamicBox(Vector3.One, new(0f, 0.5f, 0f), 10f);
        world.Step(1f / 60f);
        world.Step(1f / 60f);
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new(0f, -0.5f, 0f), new(20f, 1f, 20f), Quaternion.Identity);
        var mesh = NavMeshWorld.BuildSolo(geometry, new NavMeshBuildSettings());
        Vector3[] path = [new(0f, 0f, 0f), new(4f, 0f, 0f), new(4f, 0f, 4f)];
        var (renderer, state) = FakeRenderer.Create();
        var views = new DebugViews();

        Frame();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            Frame();
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Empty(state.Lists);

        foreach (var layer in Enum.GetValues<DebugLayers>())
        {
            if (layer is DebugLayers.None or DebugLayers.All)
                continue;
            views.Layers = layer;
            Frame();
            var list = state.Lists[^1]!;
            Assert.True(list.DepthTestedLineCount + list.OverlayLineCount > 0, layer.ToString());
            before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++)
                Fill();
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        views.Layers = DebugLayers.None;
        var submitted = state.Lists.Count;
        Frame();
        Frame();
        Assert.Equal(submitted + 1, state.Lists.Count);
        Assert.Null(state.Lists[^1]);

        void Frame()
        {
            Fill();
            views.Submit(renderer);
        }

        void Fill()
        {
            views.Begin(new(0f, 2f, 0f), 1f / 60f);
            views.AddColliders(world);
            views.AddContacts(world);
            views.AddNavigationMesh(mesh);
            views.AddPath(path);
            views.AddSightCone(Vector3.UnitY, Vector2.UnitX, new SightCone(5f, 0.5f));
            views.AddHearingRange(Vector3.UnitY, new HearingRange(5f));
            views.AddStimulus(new SensoryStimulusEvent(SensoryChannel.Hearing, Vector3.Zero, 1f, 3f));
        }
    }

    [Fact]
    public void DistanceLimitsATownAndOverflowIsReported()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        world.AddStaticBox(new(2000f, 1f, 2000f), new(0f, -0.5f, 0f));
        for (var x = 0; x < 60; x++)
            for (var z = 0; z < 60; z++)
                world.AddStaticBox(new(4f, 3f, 4f), new(x * 10f, 1.5f, z * 10f));
        var (renderer, state) = FakeRenderer.Create();
        var views = new DebugViews { Layers = DebugLayers.Colliders };
        Draw(views, 40f);
        var list = state.Lists[^1]!;
        Assert.Equal(0, views.DroppedLines);
        Assert.InRange(list.DepthTestedLineCount, 300, 1200);
        foreach (var vertex in list.DepthTestedVertices)
            Assert.InRange(Vector3.Distance(vertex.Position, new(300f, 2f, 300f)), 0f, 40.1f);

        var small = new DebugViews(maxLines: 100) { Layers = DebugLayers.Colliders };
        Draw(small, 40f);
        Assert.Equal(list.DepthTestedLineCount - 100, small.DroppedLines);
        Draw(small, 3f);
        Assert.Equal(0, small.DroppedLines);

        void Draw(DebugViews target, float distance)
        {
            target.MaxDistance = distance;
            Assert.True(target.Begin(new(300f, 2f, 300f), 0f));
            target.AddColliders(world);
            target.Submit(renderer);
        }
    }

    [Fact]
    public void StimuliFadeAndTheNewestReplaceTheOldest()
    {
        var (renderer, state) = FakeRenderer.Create();
        var views = new DebugViews { Layers = DebugLayers.Stimuli, StimulusSeconds = 1f };
        for (var i = 0; i < 100; i++)
            views.AddStimulus(new(i * 0.1f, 0f, 0f), 1f);
        // A sphere of 24 lines and a ring of 48 each.
        Assert.Equal(64 * 72, Count(0f));
        Assert.True(Count(0.9f) > 0);
        Assert.Equal(0, Count(0.2f));

        int Count(float elapsed)
        {
            views.Begin(Vector3.Zero, elapsed);
            views.Submit(renderer);
            return state.Lists[^1]!.DepthTestedLineCount;
        }
    }
}
