using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Mathematics;
using Smoke.UI;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class WorldSpaceUITests
{
    private sealed class RecordingUIRenderer : IUIRenderer
    {
        public List<WorldSpaceUISurface> SubmittedSurfaces { get; } = [];
        public int SubmitCalls { get; private set; }

        public void SetUIFontAtlases(MsdfFontAtlasSet atlases) { }
        public void SetUIDrawList(UIDrawList? drawList) { }

        public void SetWorldSpaceUISurfaces(ReadOnlySpan<WorldSpaceUISurface> surfaces)
        {
            SubmitCalls++;
            SubmittedSurfaces.Clear();
            foreach (var surface in surfaces)
                SubmittedSurfaces.Add(surface);
        }
    }

    private sealed class DefaultNoOpUIRenderer : IUIRenderer
    {
        public void SetUIFontAtlases(MsdfFontAtlasSet atlases) { }
        public void SetUIDrawList(UIDrawList? drawList) { }
    }

    private sealed class DiegeticTerminalScreen : UIScreen
    {
        public UIButton ActivateButton;
        public int Activations;

        protected override UIElement Build() =>
            Panel(Column(
                Heading("TERMINAL").Style(new(48, 22, UIHorizontalAlign.Left, 4)),
                ActivateButton = Button("ENGAGE").OnActivate(() => Activations++)
            )).Style(new(400, HorizontalPadding: 16, BackgroundAlpha: 230)).Anchor(UIAnchor.Center);
    }

    [Fact]
    public void PixelToWorldMatrixMatchesCornersCenterAndRotatedOrientation()
    {
        var position = new Vector3(3f, 2f, -4f);
        var orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f); // +Z -> +X, +X -> -Z
        var surface = new WorldSpaceUISurface(
            position,
            orientation,
            widthMeters: 2f,
            heightMeters: 1f,
            pixelWidth: 800f,
            pixelHeight: 400f,
            drawList: null);

        var matrix = surface.CreatePixelToWorldMatrix();

        // Top-left (0, 0): local (-1, +0.5, 0) rotated 90 deg around Y -> (0, +0.5, +1)
        var topLeft = Vector4.Transform(new Vector4(0f, 0f, 0f, 1f), matrix);
        AssertVector3Near(position + new Vector3(0f, 0.5f, 1f), new Vector3(topLeft.X, topLeft.Y, topLeft.Z));
        AssertVector3Near(surface.PixelToWorld(new Vector2(0f, 0f)), new Vector3(topLeft.X, topLeft.Y, topLeft.Z));

        // Bottom-right (800, 400): local (+1, -0.5, 0) rotated 90 deg around Y -> (0, -0.5, -1)
        var bottomRight = Vector4.Transform(new Vector4(800f, 400f, 0f, 1f), matrix);
        AssertVector3Near(position + new Vector3(0f, -0.5f, -1f), new Vector3(bottomRight.X, bottomRight.Y, bottomRight.Z));
        AssertVector3Near(surface.UvToWorld(Vector2.One), new Vector3(bottomRight.X, bottomRight.Y, bottomRight.Z));

        // Center (400, 200) -> exact surface position
        var center = Vector4.Transform(new Vector4(400f, 200f, 0f, 1f), matrix);
        AssertVector3Near(position, new Vector3(center.X, center.Y, center.Z));
    }

    [Fact]
    public void ScreenRayRoundTripsWithVulkanViewProjectionAndHitsExactPixel()
    {
        var camera = new Camera3D(
            Eye: new Vector3(0f, 1.5f, 5f),
            Target: new Vector3(0f, 1.5f, 0f),
            Up: Vector3.UnitY,
            VerticalFovRadians: MathF.PI / 3f,
            NearPlane: 0.1f,
            FarPlane: 100f);
        const float aspect = 16f / 9f;

        var quad = new WorldSpaceUIQuad(
            position: new Vector3(0.4f, 1.6f, 0f),
            orientation: Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.25f),
            widthMeters: 2.4f,
            heightMeters: 1.2f,
            pixelWidth: 640f,
            pixelHeight: 320f);

        var targetPixel = new Vector2(480f, 80f);
        var surface = quad.ToSurface();
        var worldPoint = surface.PixelToWorld(targetPixel);

        // Project the 3D world point through Camera3D's Vulkan view-projection into normalized screen UV [0, 1].
        var clip = Vector4.Transform(new Vector4(worldPoint, 1f), camera.CreateVulkanViewProjection(aspect));
        var ndc = new Vector3(clip.X / clip.W, clip.Y / clip.W, clip.Z / clip.W);
        var screenUv = new Vector2((ndc.X + 1f) * 0.5f, (ndc.Y + 1f) * 0.5f);

        Assert.True(quad.TryScreenRay(in camera, aspect, screenUv, out var hit));
        Assert.True(hit.IsFrontFace);
        AssertVector3Near(worldPoint, hit.WorldPoint, 1e-4f);
        Assert.Equal(targetPixel.X, hit.PixelPosition.X, 3);
        Assert.Equal(targetPixel.Y, hit.PixelPosition.Y, 3);
        Assert.Equal(0.75f, hit.Uv.X, 4);
        Assert.Equal(0.25f, hit.Uv.Y, 4);
    }

    [Fact]
    public void RaycastHandlesFrontBackParallelOutsideAndDiegeticUIScreenClick()
    {
        var fonts = MsdfFontAtlasSet.CreateMonospaceFallback();
        var screen = new DiegeticTerminalScreen();
        var quad = new WorldSpaceUIQuad(
            position: new Vector3(0f, 1f, 0f),
            orientation: Quaternion.Identity,
            widthMeters: 2f,
            heightMeters: 1f,
            pixelWidth: 512f,
            pixelHeight: 256f);

        quad.DrawScreen(screen, fonts);
        Assert.True(quad.DrawList.PanelCount > 0);
        Assert.True(quad.DrawList.GlyphCount > 0);

        // Aim a 3D ray straight at the center of the ENGAGE button on the 3D surface.
        var buttonWorldCenter = quad.ToSurface().PixelToWorld(screen.ActivateButton.Bounds.Center);
        var frontRay = new Ray3(buttonWorldCenter + new Vector3(0f, 0f, 3f), -Vector3.UnitZ);
        Assert.True(quad.TryRaycast(frontRay, out var hit));
        Assert.True(hit.IsFrontFace);
        Assert.Equal(3f, hit.Distance, 4);

        // Forward 3D hit pixel coordinates into UIScreen pointer input.
        screen.PointerMove(hit.PixelPosition);
        screen.PointerDown(hit.PixelPosition);
        screen.PointerUp(hit.PixelPosition);
        Assert.Equal(1, screen.Activations);

        // Back-face ray rejected by default, accepted when includeBackFace is true.
        var backRay = new Ray3(buttonWorldCenter - new Vector3(0f, 0f, 3f), Vector3.UnitZ);
        Assert.False(quad.TryRaycast(backRay, out _, includeBackFace: false));
        Assert.True(quad.TryRaycast(backRay, out var backHit, includeBackFace: true));
        Assert.False(backHit.IsFrontFace);
        Assert.Equal(hit.PixelPosition.X, backHit.PixelPosition.X, 3);
        Assert.Equal(hit.PixelPosition.Y, backHit.PixelPosition.Y, 3);

        // Parallel ray and outside-bounds ray miss.
        Assert.False(quad.TryRaycast(new Ray3(new Vector3(0f, 1f, 2f), Vector3.UnitX), out _));
        Assert.False(quad.TryRaycast(new Ray3(new Vector3(5f, 1f, 2f), -Vector3.UnitZ), out _));
        // Ray pointing away from surface misses.
        Assert.False(quad.TryRaycast(new Ray3(new Vector3(0f, 1f, 2f), Vector3.UnitZ), out _));
    }

    [Fact]
    public void BillboardModesOrientSurfaceTowardCameraAndSupportRaycasting()
    {
        var surfacePos = new Vector3(2f, 1f, -3f);
        var cameraEye = new Vector3(6f, 5f, 1f);
        var cameraUp = Vector3.UnitY;

        var spherical = new WorldSpaceUISurface(
            surfacePos,
            Quaternion.Identity,
            widthMeters: 1.5f,
            heightMeters: 0.75f,
            pixelWidth: 300f,
            pixelHeight: 150f,
            drawList: null,
            billboardMode: WorldSpaceUIBillboardMode.Spherical);

        spherical.ComputeBasis(cameraEye, cameraUp, out var sRight, out var sUp, out var sNormal);
        var expectedToCam = Vector3.Normalize(cameraEye - surfacePos);
        AssertVector3Near(expectedToCam, sNormal, 1e-5f);
        Assert.Equal(0f, Vector3.Dot(sRight, sUp), 5);
        Assert.Equal(0f, Vector3.Dot(sRight, sNormal), 5);
        AssertVector3Near(sNormal, Vector3.Cross(sRight, sUp), 1e-5f);

        var cylindrical = new WorldSpaceUISurface(
            surfacePos,
            Quaternion.Identity,
            widthMeters: 1.5f,
            heightMeters: 0.75f,
            pixelWidth: 300f,
            pixelHeight: 150f,
            drawList: null,
            billboardMode: WorldSpaceUIBillboardMode.CylindricalY);

        cylindrical.ComputeBasis(cameraEye, cameraUp, out var cRight, out var cUp, out var cNormal);
        AssertVector3Near(Vector3.UnitY, cUp, 1e-5f);
        Assert.Equal(0f, cNormal.Y, 5);
        var expectedHoriz = Vector3.Normalize(new Vector3(cameraEye.X - surfacePos.X, 0f, cameraEye.Z - surfacePos.Z));
        AssertVector3Near(expectedHoriz, cNormal, 1e-5f);
        AssertVector3Near(cNormal, Vector3.Cross(cRight, cUp), 1e-5f);

        // Ray from camera eye to the top-right quarter point on the spherical billboard hits (0.75, 0.25).
        var worldTarget = spherical.UvToWorld(new Vector2(0.75f, 0.25f), cameraEye, cameraUp);
        var ray = new Ray3(cameraEye, worldTarget - cameraEye);
        Assert.True(spherical.TryRaycast(ray, cameraEye, cameraUp, out var hit));
        Assert.True(hit.IsFrontFace);
        Assert.Equal(0.75f, hit.Uv.X, 4);
        Assert.Equal(0.25f, hit.Uv.Y, 4);
    }

    [Fact]
    public void DepthTestAndSurfaceFlagsPropagateThroughRendererContract()
    {
        var fonts = MsdfFontAtlasSet.CreateMonospaceFallback();
        var depthTestedQuad = new WorldSpaceUIQuad(
            position: new Vector3(0f, 1.5f, -2f),
            orientation: Quaternion.Identity,
            widthMeters: 1.6f,
            heightMeters: 0.9f,
            pixelWidth: 640f,
            pixelHeight: 360f,
            depthTestEnabled: true,
            billboardMode: WorldSpaceUIBillboardMode.None,
            doubleSided: false,
            emissiveIntensity: 1.5f);

        var overlayQuad = new WorldSpaceUIQuad(
            position: new Vector3(1f, 2.5f, -2f),
            orientation: Quaternion.Identity,
            widthMeters: 0.8f,
            heightMeters: 0.4f,
            pixelWidth: 256f,
            pixelHeight: 128f,
            depthTestEnabled: false,
            billboardMode: WorldSpaceUIBillboardMode.Spherical,
            doubleSided: true,
            emissiveIntensity: 2.0f);

        var canvas = depthTestedQuad.BeginCanvas(fonts);
        canvas.DrawPanel(depthTestedQuad.SurfaceRect);
        canvas.DrawText(FontRole.TypewriterHeader, "HUD", new Vector2(12f, 12f), 24f, UIPalette.AgedPaper);

        var overlayCanvas = overlayQuad.BeginCanvas(fonts);
        overlayCanvas.DrawBox(overlayQuad.SurfaceRect, UIPalette.CharcoalCanvas, UIPalette.AlertAmber, 2f);

        var renderer = new RecordingUIRenderer();
        Span<WorldSpaceUISurface> surfaces = [depthTestedQuad.ToSurface(), overlayQuad.ToSurface()];
        renderer.SetWorldSpaceUISurfaces(surfaces);

        Assert.Equal(1, renderer.SubmitCalls);
        Assert.Equal(2, renderer.SubmittedSurfaces.Count);

        var first = renderer.SubmittedSurfaces[0];
        Assert.True(first.DepthTestEnabled);
        Assert.False(first.DoubleSided);
        Assert.Equal(WorldSpaceUIBillboardMode.None, first.BillboardMode);
        Assert.Equal(1.5f, first.EmissiveIntensity);
        Assert.True(first.HasContent);
        Assert.Same(depthTestedQuad.DrawList, first.DrawList);

        var second = renderer.SubmittedSurfaces[1];
        Assert.False(second.DepthTestEnabled);
        Assert.True(second.DoubleSided);
        Assert.Equal(WorldSpaceUIBillboardMode.Spherical, second.BillboardMode);
        Assert.Equal(2.0f, second.EmissiveIntensity);
        Assert.True(second.HasContent);

        // Clearing with an empty span resets submitted surfaces.
        renderer.SetWorldSpaceUISurfaces([]);
        Assert.Empty(renderer.SubmittedSurfaces);
    }

    [Fact]
    public void UnusedWorldSpaceUIAllocatesNoVulkanPassAndPerFrameUpdateIsZeroAllocation()
    {
        // Default IUIRenderer interface method is a safe no-op for renderers that don't override it.
        IUIRenderer defaultRenderer = new DefaultNoOpUIRenderer();
        defaultRenderer.SetWorldSpaceUISurfaces([]);

        // VulkanViewportRenderer never allocates VulkanWorldSpaceUIPass unless non-empty surfaces are submitted.
        using var vulkanRenderer = new VulkanViewportRenderer(default(VulkanSurfaceTarget));
        Assert.False(vulkanRenderer.HasAllocatedWorldSpaceUIPass);
        vulkanRenderer.SetWorldSpaceUISurfaces([]);
        Assert.False(vulkanRenderer.HasAllocatedWorldSpaceUIPass);

        // Warmed per-frame canvas draw + surface snapshot + raycast allocates zero managed bytes.
        var fonts = MsdfFontAtlasSet.CreateMonospaceFallback();
        var quad = new WorldSpaceUIQuad(
            position: new Vector3(0f, 1.5f, -3f),
            orientation: Quaternion.Identity,
            widthMeters: 2f,
            heightMeters: 1f,
            pixelWidth: 512f,
            pixelHeight: 256f);
        var ray = new Ray3(new Vector3(0f, 1.5f, 0f), -Vector3.UnitZ);

        // Warm up JIT/static state.
        RunFrame(quad, fonts, ray);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++)
            RunFrame(quad, fonts, ray);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, allocated);

        static void RunFrame(WorldSpaceUIQuad target, MsdfFontAtlasSet fontSet, Ray3 pickRay)
        {
            var c = target.BeginCanvas(fontSet);
            c.DrawPanel(target.SurfaceRect);
            c.DrawText(FontRole.AnalogTabularNumber, "042", new Vector2(16f, 16f), 20f, UIPalette.AlertAmber);
            var snapshot = target.ToSurface();
            _ = snapshot.CreatePixelToWorldMatrix();
            _ = snapshot.TryRaycast(pickRay, out _);
        }
    }

    [Fact]
    public void InvalidSurfaceDimensionsAndOrientationAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorldSpaceUISurface(
            new Vector3(float.NaN, 0f, 0f), Quaternion.Identity, 1f, 1f, 100f, 100f, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorldSpaceUISurface(
            Vector3.Zero, new Quaternion(0f, 0f, 0f, 0f), 1f, 1f, 100f, 100f, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorldSpaceUISurface(
            Vector3.Zero, Quaternion.Identity, 0f, 1f, 100f, 100f, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorldSpaceUISurface(
            Vector3.Zero, Quaternion.Identity, 1f, -1f, 100f, 100f, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorldSpaceUISurface(
            Vector3.Zero, Quaternion.Identity, 1f, 1f, 0f, 100f, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorldSpaceUISurface(
            Vector3.Zero, Quaternion.Identity, 1f, 1f, 100f, 100f, null, emissiveIntensity: -0.1f));
    }

    private static void AssertVector3Near(Vector3 expected, Vector3 actual, float tolerance = 1e-5f)
    {
        Assert.True(
            Vector3.Distance(expected, actual) <= tolerance,
            $"Expected {expected}, got {actual} (distance {Vector3.Distance(expected, actual)} > {tolerance}).");
    }
}
