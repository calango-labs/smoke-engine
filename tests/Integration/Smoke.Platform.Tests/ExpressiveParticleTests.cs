using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ExpressiveParticleTests
{
    [Fact]
    public void FlipbookLifetimeMappingEvaluatesFramesUvsAndBlendFactor()
    {
        var flipbook = new ParticleFlipbookConfig
        {
            Columns = 4,
            Rows = 4,
            FrameCount = 16,
            FramesPerSecond = 0f, // Lifetime-mapped
            BlendFrames = true
        };

        Assert.True(flipbook.IsEnabled);
        Assert.Equal(16, flipbook.EffectiveFrameCount);

        // Halfway through lifetime: 0.5 * (16 - 1) = 7.5 -> frame 7 blending 50% to frame 8.
        var mid = flipbook.Evaluate(ageSeconds: 1.0f, lifetimeSeconds: 2.0f);
        Assert.Equal(7, mid.FrameIndex);
        Assert.Equal(8, mid.NextFrameIndex);
        Assert.InRange(mid.BlendFactor, 0.499f, 0.501f);

        // Frame 7 in a 4x4 grid is col 3, row 1 -> u in [0.75, 1.0], v in [0.25, 0.5].
        Assert.Equal(new Vector4(0.75f, 0.25f, 0.25f, 0.25f), mid.CurrentUvRect);
        // Frame 8 is col 0, row 2 -> u in [0.0, 0.25], v in [0.5, 0.75].
        Assert.Equal(new Vector4(0.0f, 0.5f, 0.25f, 0.25f), mid.NextUvRect);

        var centerUv = mid.TransformUv(new Vector2(0.5f, 0.5f));
        Assert.InRange(centerUv.X, 0.874f, 0.876f);
        Assert.InRange(centerUv.Y, 0.374f, 0.376f);

        var nextCornerUv = mid.TransformNextUv(new Vector2(1.0f, 1.0f));
        Assert.InRange(nextCornerUv.X, 0.249f, 0.251f);
        Assert.InRange(nextCornerUv.Y, 0.749f, 0.751f);

        // End of lifetime clamps to final frame with zero blend.
        var end = flipbook.Evaluate(ageSeconds: 2.0f, lifetimeSeconds: 2.0f);
        Assert.Equal(15, end.FrameIndex);
        Assert.Equal(15, end.NextFrameIndex);
        Assert.Equal(0f, end.BlendFactor);
    }

    [Fact]
    public void FlipbookFpsPlaybackHandlesLoopingClampingAndBlendToggle()
    {
        var looping = new ParticleFlipbookConfig
        {
            Columns = 2,
            Rows = 2,
            FramesPerSecond = 4f,
            Loop = true,
            BlendFrames = true
        };

        // At 0.875s * 4 fps = 3.5 -> frame 3 blending 50% back to frame 0.
        var wrap = looping.Evaluate(ageSeconds: 0.875f, lifetimeSeconds: 2.0f);
        Assert.Equal(3, wrap.FrameIndex);
        Assert.Equal(0, wrap.NextFrameIndex);
        Assert.InRange(wrap.BlendFactor, 0.499f, 0.501f);

        var clamped = looping with { Loop = false, BlendFrames = false };
        var stepped = clamped.Evaluate(ageSeconds: 0.625f, lifetimeSeconds: 2.0f);
        Assert.Equal(2, stepped.FrameIndex);
        Assert.Equal(3, stepped.NextFrameIndex);
        Assert.Equal(0f, stepped.BlendFactor);

        var pastEnd = clamped.Evaluate(ageSeconds: 5.0f, lifetimeSeconds: 10.0f);
        Assert.Equal(3, pastEnd.FrameIndex);
        Assert.Equal(3, pastEnd.NextFrameIndex);
        Assert.Equal(0f, pastEnd.BlendFactor);
    }

    [Fact]
    public void FlipbookPackAndUnpackRoundTripsAndDisabledGridPacksZero()
    {
        Assert.Equal(0u, ParticleFlipbookConfig.PackFrame(1, 1, 0, 0, 0.5f));
        Assert.False(ParticleFlipbookConfig.UnpackFrame(0u, out var c0, out var r0, out _, out _, out _));
        Assert.Equal(1, c0);
        Assert.Equal(1, r0);

        var packed = ParticleFlipbookConfig.PackFrame(8, 4, 19, 20, 0.4f);
        Assert.NotEqual(0u, packed);
        Assert.True(ParticleFlipbookConfig.UnpackFrame(packed, out var cols, out var rows, out var frameA, out var frameB, out var blend));
        Assert.Equal(8, cols);
        Assert.Equal(4, rows);
        Assert.Equal(19, frameA);
        Assert.Equal(20, frameB);
        Assert.InRange(blend, 0.39f, 0.41f);
    }

    [Fact]
    public void ParticleSystemPopulatesFlipbookFrameAndGpuInstancePacksItSafely()
    {
        var system = new ParticleSystem(capacity: 8, seed: 1234u);
        var config = new ParticleEmitterConfig
        {
            MinLifetimeSeconds = 2f,
            MaxLifetimeSeconds = 2f,
            Flipbook = new ParticleFlipbookConfig { Columns = 4, Rows = 2, BlendFrames = true }
        };

        Assert.True(system.Emit(Vector3.Zero, in config));
        system.Update(1.0f);

        var instances = new ViewportMeshInstance[4];
        var written = system.BuildInstances(new Vector3(0f, 0f, 5f), instances);
        Assert.Equal(1, written);
        Assert.NotEqual(0u, instances[0].FlipbookFrame);
        Assert.True(ParticleFlipbookConfig.UnpackFrame(instances[0].FlipbookFrame, out var cols, out var rows, out var frameA, out _, out _));
        Assert.Equal(4, cols);
        Assert.Equal(2, rows);
        Assert.Equal(3, frameA);

        var gpuInst = GpuInstance.Pack(in instances[0], instances[0].Opacity);
        Assert.Equal(instances[0].FlipbookFrame, gpuInst.DentXY);
        Assert.Equal(0u, gpuInst.DentInwardDepth);

        // When a real dent is active, dent packing takes precedence and sets non-zero DentInwardDepth.
        var dented = instances[0] with
        {
            Dent = new MeshDent(Vector3.Zero, Vector3.UnitZ, Radius: 0.5f, Depth: 0.08f)
        };
        var gpuDented = GpuInstance.Pack(in dented, dented.Opacity);
        Assert.NotEqual(0u, gpuDented.DentInwardDepth >> 24);
    }

    [Fact]
    public void SoftParticleConfigPropagatesToBillboardMeshesAndPresets()
    {
        var defaultQuad = ParticleSystem.CreateBillboardQuadMesh();
        Assert.Equal(0f, defaultQuad.Materials.Span[0].SoftParticleDistance);

        var softQuad = ParticleSystem.CreateBillboardQuadMesh(name: "SoftSmoke", emissive: false, softParticleDistance: 0.75f);
        Assert.Equal(MaterialAlphaMode.Blend, softQuad.Materials.Span[0].AlphaMode);
        Assert.Equal(0.75f, softQuad.Materials.Span[0].SoftParticleDistance);

        var clampedQuad = ParticleSystem.CreateBillboardQuadMesh(name: "Clamped", softParticleDistance: -3f);
        Assert.Equal(0f, clampedQuad.Materials.Span[0].SoftParticleDistance);

        var (softPuff, images, textures) = ParticleSystem.CreateSoftBillboardQuadMesh(name: "SoftPuff", size: 16, softParticleDistance: 0.5f);
        Assert.Equal(0.5f, softPuff.Materials.Span[0].SoftParticleDistance);
        Assert.Single(images);
        Assert.Single(textures);

        Assert.True(ParticleEmitterConfig.SmokePlume.SoftParticleDistance > 0f);
        Assert.True(ParticleEmitterConfig.DriftingMist.SoftParticleDistance > 0f);
        Assert.True(ParticleEmitterConfig.DustImpact.SoftParticleDistance > 0f);
    }

    [Fact]
    public void RibbonTrailEmitsAgesExpiresAndInterpolatesOverAge()
    {
        var config = new RibbonTrailConfig
        {
            LifetimeSeconds = 1.0f,
            MinPointDistance = 0.5f,
            StartWidth = 0.4f,
            EndWidth = 0.0f,
            StartColor = new Vector3(1f, 0.5f, 0.2f),
            EndColor = new Vector3(0.2f, 0.1f, 0.8f),
            StartOpacity = 1.0f,
            EndOpacity = 0.0f
        };

        var trail = new RibbonTrailSystem(in config, maxPoints: 4);
        Assert.False(trail.HasGeometry);

        Assert.True(trail.AddPoint(new Vector3(0f, 0f, 0f)));
        // Closer than MinPointDistance -> skipped.
        Assert.False(trail.AddPoint(new Vector3(0.1f, 0f, 0f)));
        Assert.Equal(1, trail.PointCount);

        trail.Update(0.5f);
        Assert.True(trail.AddPoint(new Vector3(1f, 0f, 0f)));
        Assert.True(trail.HasGeometry);
        Assert.Equal(2, trail.PointCount);

        // Index 0 is oldest (age 0.5 -> t = 0.5), index 1 is newest (age 0 -> t = 0).
        trail.EvaluatePoint(0, out var pos0, out var width0, out var color0, out var opacity0, out var age0);
        Assert.Equal(Vector3.Zero, pos0);
        Assert.InRange(age0, 0.499f, 0.501f);
        Assert.InRange(width0, 0.199f, 0.201f);
        Assert.InRange(opacity0, 0.499f, 0.501f);
        Assert.InRange(color0.X, 0.599f, 0.601f);

        trail.EvaluatePoint(1, out var pos1, out var width1, out _, out var opacity1, out var age1);
        Assert.Equal(new Vector3(1f, 0f, 0f), pos1);
        Assert.Equal(0f, age1);
        Assert.InRange(width1, 0.399f, 0.401f);
        Assert.InRange(opacity1, 0.999f, 1.001f);

        // Advance another 0.6s -> oldest point reaches age 1.1 >= 1.0 and expires, newest stays at age 0.6.
        trail.Update(0.6f);
        Assert.Equal(1, trail.PointCount);
        Assert.False(trail.HasGeometry);

        // Ring buffer wraparound: adding 5 points into capacity 4 retains the 4 newest.
        trail.Clear();
        for (var i = 0; i < 5; i++)
            Assert.True(trail.AddPoint(new Vector3(i, 0f, 0f)));
        Assert.Equal(4, trail.PointCount);
        trail.EvaluatePoint(0, out var wrappedOldest, out _, out _, out _, out _);
        Assert.Equal(new Vector3(1f, 0f, 0f), wrappedOldest);
    }

    [Fact]
    public void RibbonTrailBuildsValidGeometryForCameraFacingAndCustomAxisModes()
    {
        var camConfig = RibbonTrailConfig.ProjectileTrail with
        {
            MinPointDistance = 0.1f,
            StartWidth = 0.5f,
            EndWidth = 0.5f,
            StartOpacity = 1f,
            EndOpacity = 1f
        };
        var trail = new RibbonTrailSystem(in camConfig, maxPoints: 16);
        trail.AddPoint(new Vector3(0f, 0f, 0f));
        trail.AddPoint(new Vector3(0f, 0f, 1f));
        trail.AddPoint(new Vector3(0f, 0f, 2f));

        Span<MeshVertex> verts = stackalloc MeshVertex[trail.RequiredVertexCount];
        Span<uint> indices = stackalloc uint[trail.RequiredIndexCount];
        Assert.True(trail.BuildGeometry(new Vector3(0f, 5f, 1f), verts, indices, out var vCount, out var iCount));
        Assert.Equal(6, vCount);
        Assert.Equal(12, iCount);

        // Verify U spans 0 -> 0.5 -> 1 and V is 0/1 across ribbon width.
        Assert.Equal(0f, verts[0].U);
        Assert.Equal(0f, verts[0].V);
        Assert.Equal(1f, verts[1].V);
        Assert.InRange(verts[2].U, 0.499f, 0.501f);
        Assert.Equal(1f, verts[4].U);

        // Width across the ribbon should match 0.5m.
        var left = new Vector3(verts[2].X, verts[2].Y, verts[2].Z);
        var right = new Vector3(verts[3].X, verts[3].Y, verts[3].Z);
        Assert.InRange(Vector3.Distance(left, right), 0.499f, 0.501f);

        // Tiled UVs with CustomAxis alignment (e.g. TireSkid).
        var skidConfig = RibbonTrailConfig.TireSkid with { TextureTileLength = 0.5f, MinPointDistance = 0.1f };
        var skidTrail = new RibbonTrailSystem(in skidConfig, maxPoints: 8);
        skidTrail.AddPoint(new Vector3(0f, 0f, 0f));
        skidTrail.AddPoint(new Vector3(0f, 0f, 1.5f));
        Assert.True(skidTrail.BuildGeometry(Vector3.UnitY * 10f, verts, indices, out vCount, out iCount));
        Assert.Equal(4, vCount);
        Assert.Equal(6, iCount);
        Assert.Equal(0f, verts[0].U);
        Assert.InRange(verts[2].U, 2.999f, 3.001f); // 1.5m / 0.5m tile length = 3.0

        var material = trail.CreateTrailMaterial("ProjectileRibbon");
        Assert.Equal(MaterialAlphaMode.Blend, material.AlphaMode);
        Assert.True(material.DoubleSided);
        Assert.Equal(camConfig.SoftParticleDistance, material.SoftParticleDistance);

        var (ribbonImage, ribbonTex) = RibbonTrailSystem.CreateSoftRibbonTexture(16, 8);
        Assert.Equal(16, ribbonImage.Width);
        Assert.Equal(8, ribbonImage.Height);
        Assert.Equal(0, ribbonTex.ImageIndex);
    }

    [Fact]
    public void GpuParticleDescriptionValidatesBoundsAndPresets()
    {
        GpuParticleSystemDescription.AmbientEmbers.Validate();
        GpuParticleSystemDescription.DustMotes.Validate();

        Assert.Throws<ArgumentOutOfRangeException>(() => (new GpuParticleSystemDescription { MaxParticles = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new GpuParticleSystemDescription { MaxParticles = GpuParticleSystemDescription.MaxSupportedParticles + 1 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new GpuParticleSystemDescription { SoftParticleDistance = -0.1f }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new GpuParticleSystemDescription { StartOpacity = 1.5f }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new GpuParticleSystemDescription { Origin = new Vector3(float.NaN, 0f, 0f) }).Validate());

        var burst = new GpuParticleBurst(new Vector3(1f, 2f, 3f), 256, SpeedScale: 1.5f, ScaleMultiplier: 0.8f);
        Assert.Equal(256, burst.Count);
        Assert.Equal(1.5f, burst.SpeedScale);
    }

    [Fact]
    public void ParticleSystemAndRibbonTrailAreZeroAllocationOnHotPaths()
    {
        var particles = new ParticleSystem(capacity: 64, seed: 42u);
        var emitter = ParticleEmitterConfig.SmokePlume with
        {
            Flipbook = new ParticleFlipbookConfig { Columns = 4, Rows = 4, BlendFrames = true, RandomStartFrame = true }
        };
        var instances = new ViewportMeshInstance[64];

        var trail = new RibbonTrailSystem(RibbonTrailConfig.WingtipContrail, maxPoints: 32);
        var vertices = new MeshVertex[64];
        var indices = new uint[186];

        // Warmup JIT and caches.
        particles.EmitBurst(Vector3.Zero, in emitter, 16);
        particles.Update(0.016f);
        particles.BuildInstances(new Vector3(0f, 2f, 5f), instances);
        trail.AddPoint(Vector3.Zero);
        trail.AddPoint(Vector3.UnitZ);
        trail.Update(0.016f);
        trail.BuildGeometry(new Vector3(0f, 2f, 5f), vertices, indices, out _, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = 0; frame < 20; frame++)
        {
            particles.Emit(new Vector3(frame * 0.1f, 0f, 0f), in emitter);
            particles.Update(0.016f);
            particles.BuildInstances(new Vector3(0f, 2f, 5f), instances);

            trail.AddPoint(new Vector3(0f, 0f, 2f + frame * 0.5f));
            trail.Update(0.016f);
            trail.BuildGeometry(new Vector3(0f, 2f, 5f), vertices, indices, out _, out _);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
    }
}
