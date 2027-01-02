using Smoke.Debugging;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Inspection.Visual;
using Smoke.Navigation;
using Smoke.Perception;
using Smoke.Physics;
using Smoke.UI;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.Presentation;
using Smoke.Testing;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    /// <summary>A small yard with something for every debug layer to show.</summary>
    internal sealed class DebugViewGame : Game
    {
        private readonly Vector3[] _path = new Vector3[32];
        private int _pathLength;

        public GameScene World => Scene;
        public PhysicsWorld Physics { get; } = new(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        public NavMeshWorld Mesh { get; private set; } = null!;
        public CharacterController Body { get; private set; } = null!;
        public DebugViews Views { get; } = new();
        public Vector3 Eye { get; } = new(0f, 13f, 15f);

        protected override void Load()
        {
            (Vector3 Center, Vector3 Size, Vector3 Color)[] boxes =
            [
                (new(0f, -0.5f, 0f), new(24f, 1f, 24f), new(0.28f, 0.3f, 0.3f)),
                (new(-2f, 1f, 0f), new(10f, 2f, 0.6f), new(0.4f, 0.36f, 0.32f)),
                (new(6f, 1f, -6f), new(2f, 2f, 5f), new(0.4f, 0.36f, 0.32f)),
            ];
            var geometry = new NavMeshGeometryBuilder();
            foreach (var (center, size, color) in boxes)
            {
                Scene.Add(Primitives.Box(size), center, color);
                Physics.AddStaticBox(size, center);
                geometry.AddBox(center, size, Quaternion.Identity);
            }
            Mesh = NavMeshWorld.BuildTiled(geometry, new NavMeshBuildSettings());
            _pathLength = Mesh.CreateQuery().PlanPath(new(-7f, 0f, 6f), new(-5f, 0f, -7f), _path, new(1f)).Count;

            foreach (var position in (ReadOnlySpan<Vector3>)[new(4f, 0.5f, 5f), new(4.2f, 1.5f, 5f), new(5.1f, 0.5f, 5f)])
            {
                Scene.Add(Primitives.Cube(), position, new(0.5f, 0.45f, 0.35f));
                Physics.AddDynamicBox(Vector3.One, position, 20f);
            }
            Physics.AddDynamicSphere(0.6f, new(8f, 0.6f, 3f), 5f);
            Physics.AddStaticBoxTrigger(new(3f, 1.5f, 3f), new(-9f, 0.75f, -3f), TriggerZoneKind.Generic, 1u);
            Vector3[] ramp = [new(8f, 0f, 9f), new(11f, 0f, 9f), new(11f, 1.5f, 6f), new(8f, 1.5f, 6f)];
            Physics.AddStaticMesh(ramp, [0, 1, 2, 0, 2, 3], Vector3.Zero, Quaternion.Identity);
            Body = new(Physics, new CharacterControllerSettings { EnableCharacterContacts = true }, new(-7f, 0f, 6f));
            for (var i = 0; i < 30; i++)
                Physics.Step(1f / 60f);
        }

        protected override void Update(float deltaTime) { }

        private readonly UIDrawList _hud = new();
        private readonly MsdfFontAtlasSet _fonts = MsdfFontAtlasSet.CreateMonospaceFallback();

        public void Show(IViewportRenderer renderer, in Camera3D camera)
        {
            if (Views.Begin(Eye, 1f / 60f))
            {
                Views.AddColliders(Physics);
                Views.AddContacts(Physics);
                Views.AddNavigationMesh(Mesh);
                Views.AddPath(_path.AsSpan(0, _pathLength));
                Views.AddSightCone(new(-7f, 1.2f, 6f), Vector2.Normalize(new(1f, -0.4f)), new SightCone(7f, MathF.Cos(0.6f)));
                Views.AddHearingRange(new(-7f, 0.2f, 6f), new HearingRange(4f));
                Views.AddLabel(new(-7f, 2.2f, 6f), "patrol 0.8");
                Views.AddLabel(new(8f, 1.6f, 3f), "ball", DebugViews.ColorOf(3));
            }
            _hud.Begin();
            Views.DrawLabels(new UICanvas(_hud, _fonts), camera, 960f, 600f, 18f);
            renderer.SetUIDrawList(_hud);
            Views.Submit(renderer);
        }

        protected override void Unload()
        {
            Body.Dispose();
            Physics.Dispose();
        }
    }

    [Fact]
    public async Task DebugViewsDrawEachLayerAndNothingWhenOff()
    {
        EnsureVulkanOrSkipOrFail();
        var temporary = Directory.CreateTempSubdirectory();
        try
        {
            // Set SMOKE_DEBUG_VIEWS_PATH to keep the frames for inspection.
            var folder = Environment.GetEnvironmentVariable("SMOKE_DEBUG_VIEWS_PATH") ?? temporary.FullName;
            DebugLayers[] layers =
            [
                DebugLayers.None, DebugLayers.Colliders, DebugLayers.Contacts, DebugLayers.NavigationMesh, DebugLayers.Paths,
                DebugLayers.SightCones, DebugLayers.HearingRanges, DebugLayers.Stimuli, DebugLayers.Labels, DebugLayers.All, DebugLayers.None
            ];
            var eye = new Vector3(0f, 13f, 15f);
            var camera = Look(eye, new(0f, 0f, 0.5f), 55f);
            var dropped = new int[layers.Length];
            var stages = layers.Select((layer, i) => new GameCaptureStage<DebugViewGame>($"{i}-{layer}", "yard", camera, Path.Combine(folder, $"{i}-{layer}.png"),
                ConfigureStageRenderer: (game, renderer) =>
                {
                    game.Views.Layers = layer;
                    game.Views.AddStimulus(new SensoryStimulusEvent(SensoryChannel.Hearing, new(3f, 0.3f, -3f), 1f, 5f));
                    game.Views.AddStimulus(new(-5f, 0.3f, -6f), 2f, SensoryChannel.Olfaction);
                    game.Show(renderer, camera);
                    dropped[i] = game.Views.DroppedLines;
                })).ToArray();
            var result = await VisualCaptureHost.CaptureAsync(
                ct => GameTestSession<DebugViewGame>.CreateAsync(static () => new DebugViewGame(), cancellationToken: ct),
                static game => game.World, stages, width: 960, height: 600, cancellationToken: TestContext.Current.CancellationToken);

            var plain = result.Captures[0].Image!.Pixels.ToArray();
            for (var i = 1; i < layers.Length; i++)
            {
                var pixels = result.Captures[i].Image!.Pixels.Span;
                var changed = 0;
                for (var p = 0; p < pixels.Length; p += 4)
                    if (Math.Abs(pixels[p] - plain[p]) + Math.Abs(pixels[p + 1] - plain[p + 1]) + Math.Abs(pixels[p + 2] - plain[p + 2]) > 60)
                        changed++;
                if (layers[i] == DebugLayers.None)
                    Assert.InRange(changed, 0, 20);
                else
                    Assert.True(changed > 60, $"{layers[i]} changed {changed} pixels.");
            }
            Assert.All(dropped, static count => Assert.Equal(0, count));
        }
        finally { temporary.Delete(true); }
    }
}
