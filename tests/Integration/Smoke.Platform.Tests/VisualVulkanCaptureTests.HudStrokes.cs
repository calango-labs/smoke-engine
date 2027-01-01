using Smoke.Graphics.Abstractions;
using Smoke.Inspection.Vulkan;
using Smoke.Platform.Tests.VisualTesting;
using Smoke.UI;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    [Fact]
    public async Task HudStrokesReachTheCapturedFrame()
    {
        EnsureVulkanOrSkipOrFail();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            // Set SMOKE_HUD_CAPTURE_PATH to keep the frame for inspection.
            var path = Environment.GetEnvironmentVariable("SMOKE_HUD_CAPTURE_PATH")
                ?? Path.Combine(directory.FullName, "hud.png");
            var fonts = MsdfFontAtlasSet.CreateMonospaceFallback();
            var list = new UIDrawList(maxPanels: 1024);
            var ui = new UICanvas(list, fonts);
            var white = new UIColorRgba(240, 240, 240);
            var accent = new UIColorRgba(255, 140, 20);
            var glass = new UIColorRgba(60, 180, 255, 128);

            ui.DrawBox(new UIRect(0, 0, 640, 360), new UIColorRgba(24, 26, 28), default, 0f);
            var dial = new Vector2(160, 190);
            const float start = MathF.PI * 0.75f, sweep = MathF.PI * 1.5f;
            ui.DrawArc(dial, 110f, start, sweep, new UIColorRgba(70, 74, 80), 18f);
            ui.DrawArc(dial, 110f, start, sweep * 0.65f, accent, 18f);
            ui.DrawArc(dial, 126f, start, sweep, white, 2f);
            ui.DrawArc(dial, 70f, 0f, MathF.Tau, glass, 14f);
            for (var i = 0; i <= 9; i++)
            {
                var (sine, cosine) = MathF.SinCos(start + sweep * i / 9f);
                var direction = new Vector2(cosine, sine);
                ui.DrawLine(dial + direction * 88f, dial + direction * 100f, white, 2f);
            }
            var (needleSine, needleCosine) = MathF.SinCos(start + sweep * 0.65f);
            ui.DrawLine(dial, dial + new Vector2(needleCosine, needleSine) * 96f, white, 4f);

            var map = new UIRect(350, 60, 260, 240);
            ui.DrawBox(map, new UIColorRgba(40, 44, 48), white, 1f);
            Span<Vector2> track = stackalloc Vector2[40];
            for (var i = 0; i < track.Length; i++)
            {
                var (sine, cosine) = MathF.SinCos(MathF.Tau * i / track.Length);
                track[i] = map.Center + new Vector2(cosine * 100f, sine * (70f + 25f * MathF.Sin(3f * MathF.Tau * i / track.Length)));
            }
            ui.DrawPolyline(track, white, 8f, closed: true, clip: map);
            ui.DrawPolyline([new(330, 90), new(420, 150), new(470, 80), new(500, 180), new(640, 120)], accent, 6f, clip: map);
            ui.DrawPolyline([new(380, 270), new(440, 230), new(500, 280), new(590, 240)], glass, 10f, clip: map);

            var camera = VisualBeaconFlightScene.GameplayCamera;
            var result = await VisualVulkanCaptureSession.CaptureAsync(
                VisualBeaconFlightScene.ApproachAsync, static g => g.World,
                [new VisualCaptureStage<VisualBeaconFlightScene>("hud", "game", camera, path)],
                drawAdditional: (_, renderer) => renderer.SetUIDrawList(list),
                cancellationToken: TestContext.Current.CancellationToken);

            var image = result.Captures[0].Image!;
            var pixels = image.Pixels.Span;
            // Halfway along the needle is white; the background between the panels stays dark.
            var (sampleSine, sampleCosine) = MathF.SinCos(start + sweep * 0.65f);
            var sample = dial + new Vector2(sampleCosine, sampleSine) * 48f;
            var needle = ((int)sample.Y * image.Width + (int)sample.X) * 4;
            Assert.True(pixels[needle] > 180 && pixels[needle + 1] > 180 && pixels[needle + 2] > 180);
            Assert.True(pixels[(20 * image.Width + 320) * 4] < 60);
        }
        finally { directory.Delete(true); }
    }
}
