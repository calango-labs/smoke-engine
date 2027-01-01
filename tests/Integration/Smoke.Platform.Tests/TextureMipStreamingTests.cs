using Smoke.Assets;
using Smoke.Graphics.Abstractions;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class TextureMipStreamingTests
{
    private sealed class FakeVramBudgetProvider : IVramBudgetProvider
    {
        public VramBudgetSnapshot Snapshot { get; set; } = VramBudgetSnapshot.Unavailable;
        public VramBudgetSnapshot QueryVramBudget() => Snapshot;
    }

    [Fact]
    public void MipSelectionRespondsToDistanceScreenCoverageAndTailClamp()
    {
        const int width = 1024;
        const int height = 1024;
        const int mipCount = 11; // 1024 -> 1
        var tail = TextureMipStreamingOrchestrator.ComputeTailTopMip(width, height, mipCount, minTailDimension: 64);
        Assert.Equal(4, tail); // 1024 >> 4 == 64

        const float radius = 2f;
        const float fov = MathF.PI / 3f; // 60 deg

        // Inside or touching bounding radius always requests top mip 0.
        Assert.Equal(0, TextureMipStreamingOrchestrator.ComputeDesiredTopMip(0f, radius, width, height, mipCount, tail, 1080f, fov));
        Assert.Equal(0, TextureMipStreamingOrchestrator.ComputeDesiredTopMip(2f, radius, width, height, mipCount, tail, 1080f, fov));

        var nearMip = TextureMipStreamingOrchestrator.ComputeDesiredTopMip(10f, radius, width, height, mipCount, tail, 1080f, fov);
        var midMip = TextureMipStreamingOrchestrator.ComputeDesiredTopMip(40f, radius, width, height, mipCount, tail, 1080f, fov);
        var farMip = TextureMipStreamingOrchestrator.ComputeDesiredTopMip(500f, radius, width, height, mipCount, tail, 1080f, fov);

        Assert.True(nearMip <= midMip);
        Assert.True(midMip <= farMip);
        Assert.Equal(tail, farMip);

        // Higher screen height (more projected pixels) demands an equal or finer mip at the same distance.
        var mip720p = TextureMipStreamingOrchestrator.ComputeDesiredTopMip(30f, radius, width, height, mipCount, tail, 720f, fov);
        var mip2160p = TextureMipStreamingOrchestrator.ComputeDesiredTopMip(30f, radius, width, height, mipCount, tail, 2160f, fov);
        Assert.True(mip2160p <= mip720p);
    }

    [Fact]
    public void ResidencyStateMatchesCookedBc7MipChainAndSlices()
    {
        var pixels = new byte[128 * 128 * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)(i & 0xFF);
            pixels[i + 1] = 128;
            pixels[i + 2] = 64;
            pixels[i + 3] = 255;
        }

        var cooked = CookedTexture.CookFromRgba(
            new RgbaTextureImage(128, 128, pixels, TextureColorSpace.Srgb),
            generateMipmaps: true,
            format: TexturePixelFormat.Bc7Rgba);
        var gpuImage = cooked.ToGpuImage();
        Assert.Equal(8, gpuImage.MipCount); // 128 -> 1

        var orchestrator = new TextureMipStreamingOrchestrator(capacity: 8);
        orchestrator.Configure(new TextureMipStreamingSettings
        {
            Enabled = true,
            VramBudgetBytes = 64UL * 1024 * 1024,
            MinResidentTailDimension = 32,
            HysteresisFrames = 1
        });

        var tail = TextureMipStreamingOrchestrator.ComputeTailTopMip(gpuImage.Width, gpuImage.Height, gpuImage.MipCount, 32);
        Assert.Equal(2, tail); // 128 >> 2 == 32

        var slot = orchestrator.Register(gpuImage.Width, gpuImage.Height, gpuImage.MipCount, gpuImage.LayerCount, gpuImage.PixelFormat, tail, worldRadiusMeters: 2f);
        Assert.True(orchestrator.TryGetResidency(slot, out var state));
        Assert.Equal(tail, state.ResidentTopMip);
        Assert.Equal(tail, state.TailTopMip);
        Assert.Equal((ulong)gpuImage.SliceFromMip(tail).Pixels.Length, state.ResidentBytes);
        Assert.Equal((ulong)gpuImage.Pixels.Length, state.FullChainBytes);

        // Promote to top mip 0 over two frames (one mip step per frame).
        Span<MipStreamingOperation> ops = stackalloc MipStreamingOperation[8];
        for (ulong frame = 1; frame <= 2; frame++)
        {
            orchestrator.UpdateObservation(slot, distanceMeters: 1f, screenHeightPixels: 1080f, verticalFovRadians: 1.0f, frame);
            var count = orchestrator.Evaluate(frame, ops);
            Assert.Equal(1, count);
            Assert.Equal(MipStreamingAction.Promote, ops[0].Action);
            Assert.Equal((ulong)gpuImage.SliceFromMip(ops[0].TargetTopMip).Pixels.Length, orchestrator.ResidentMipBytes);
        }

        Assert.True(orchestrator.TryGetResidency(slot, out state));
        Assert.Equal(0, state.ResidentTopMip);
        Assert.Equal(state.FullChainBytes, state.ResidentBytes);

        orchestrator.Unregister(slot);
        Assert.False(orchestrator.TryGetResidency(slot, out _));
        Assert.Equal(0UL, orchestrator.ResidentMipBytes);
    }

    [Fact]
    public void TightVramBudgetPromotesHighPriorityAndEvictsLowPriority()
    {
        // Two 512x512 BC7 textures (10 mips, tail at 64 -> mip 3).
        // Full chain (mip 0): ~349,552 B. Tail (mip 3): ~5,488 B.
        const int dim = 512;
        const int mips = 10;
        const int tail = 3;
        var fullBytes = TextureMipStreamingOrchestrator.ComputeResidentBytes(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, 0);
        var tailBytes = TextureMipStreamingOrchestrator.ComputeResidentBytes(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, tail);

        // Budget fits one full-res texture + one tail texture, but NOT two full-res textures.
        var budget = fullBytes + tailBytes + 1024UL;

        var orchestrator = new TextureMipStreamingOrchestrator(capacity: 8);
        orchestrator.Configure(new TextureMipStreamingSettings
        {
            Enabled = true,
            VramBudgetBytes = budget,
            MaxUploadsPerFrame = 4,
            MaxUploadBytesPerFrame = 16UL * 1024 * 1024,
            MinResidentTailDimension = 64,
            HysteresisFrames = 1,
            UseDriverMemoryBudget = false
        });

        var slotA = orchestrator.Register(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, tail, worldRadiusMeters: 2f);
        var slotB = orchestrator.Register(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, tail, worldRadiusMeters: 2f);

        Span<MipStreamingOperation> ops = stackalloc MipStreamingOperation[16];

        // Initially slotA is close (high priority), slotB is far. Promote slotA to mip 0.
        for (ulong frame = 1; frame <= 4; frame++)
        {
            orchestrator.UpdateObservation(slotA, distanceMeters: 1f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frame);
            orchestrator.UpdateObservation(slotB, distanceMeters: 200f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frame);
            orchestrator.Evaluate(frame, ops);
            Assert.True(orchestrator.ResidentMipBytes <= budget);
        }

        Assert.True(orchestrator.TryGetResidency(slotA, out var stateA));
        Assert.True(orchestrator.TryGetResidency(slotB, out var stateB));
        Assert.Equal(0, stateA.ResidentTopMip);
        Assert.Equal(tail, stateB.ResidentTopMip);

        // Now slotB becomes close with higher priorityWeight and slotA moves slightly away (still wanting mip 0/1, but lower priority).
        var sawDemotion = false;
        var sawPromotion = false;
        for (ulong frame = 5; frame <= 10; frame++)
        {
            orchestrator.UpdateObservation(slotA, distanceMeters: 15f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frame, priorityWeight: 0.5f);
            orchestrator.UpdateObservation(slotB, distanceMeters: 1f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frame, priorityWeight: 2.0f);
            var count = orchestrator.Evaluate(frame, ops);
            for (var i = 0; i < count; i++)
            {
                if (ops[i].SlotId == slotA && ops[i].Action == MipStreamingAction.Demote)
                    sawDemotion = true;
                if (ops[i].SlotId == slotB && ops[i].Action == MipStreamingAction.Promote)
                    sawPromotion = true;
            }
            Assert.True(orchestrator.ResidentMipBytes <= budget);
        }

        Assert.True(sawDemotion);
        Assert.True(sawPromotion);
        Assert.True(orchestrator.TryGetResidency(slotB, out stateB));
        Assert.Equal(0, stateB.ResidentTopMip);
        Assert.True(orchestrator.TryGetResidency(slotA, out stateA));
        Assert.True(stateA.ResidentTopMip > 0);
    }

    [Fact]
    public void DriverVramBudgetPressureEvictsTopMipsAndRecoversWhenPressureEases()
    {
        const int dim = 512;
        const int mips = 10;
        const int tail = 3;
        var fullBytes = TextureMipStreamingOrchestrator.ComputeResidentBytes(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, 0);
        var tailBytes = TextureMipStreamingOrchestrator.ComputeResidentBytes(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, tail);

        var provider = new FakeVramBudgetProvider
        {
            // Plentiful driver VRAM: 1 GB budget, 100 MB used.
            Snapshot = new VramBudgetSnapshot(BudgetBytes: 1024UL * 1024 * 1024, UsageBytes: 100UL * 1024 * 1024, IsAvailable: true)
        };

        var orchestrator = new TextureMipStreamingOrchestrator(capacity: 8, provider);
        orchestrator.Configure(new TextureMipStreamingSettings
        {
            Enabled = true,
            VramBudgetBytes = 64UL * 1024 * 1024,
            MinResidentTailDimension = 64,
            HysteresisFrames = 1,
            UseDriverMemoryBudget = true,
            DriverBudgetHeadroomFraction = 0.85f
        });

        var slotNear = orchestrator.Register(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, tail, worldRadiusMeters: 2f);
        var slotMid = orchestrator.Register(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, tail, worldRadiusMeters: 2f);
        Span<MipStreamingOperation> ops = stackalloc MipStreamingOperation[16];

        // Promote both textures to mip 0 while VRAM is plentiful.
        for (ulong frame = 1; frame <= 4; frame++)
        {
            orchestrator.UpdateObservation(slotNear, distanceMeters: 1f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frame);
            orchestrator.UpdateObservation(slotMid, distanceMeters: 2f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frame);
            orchestrator.Evaluate(frame, ops);
        }

        Assert.True(orchestrator.TryGetResidency(slotNear, out var nearState));
        Assert.True(orchestrator.TryGetResidency(slotMid, out var midState));
        Assert.Equal(0, nearState.ResidentTopMip);
        Assert.Equal(0, midState.ResidentTopMip);

        // Simulate external VRAM pressure: driver budget is 100 MB (85% target),
        // non-streaming usage consumes almost all of it, leaving room for only ~1 full texture + 1 tail.
        const ulong driverBudget = 100UL * 1024 * 1024;
        var targetCeiling = (ulong)(driverBudget * (double)orchestrator.Settings.DriverBudgetHeadroomFraction);
        var allowedForTextures = fullBytes + tailBytes + 1024UL;
        var otherUsage = targetCeiling - allowedForTextures;
        provider.Snapshot = new VramBudgetSnapshot(
            BudgetBytes: driverBudget,
            UsageBytes: otherUsage + orchestrator.ResidentMipBytes,
            IsAvailable: true);

        orchestrator.UpdateObservation(slotNear, distanceMeters: 1f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frameIndex: 5);
        orchestrator.UpdateObservation(slotMid, distanceMeters: 8f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frameIndex: 5);
        var pressureOps = orchestrator.Evaluate(frameIndex: 5, ops);

        Assert.True(pressureOps > 0);
        Assert.Equal(MipStreamingAction.Demote, ops[0].Action);
        Assert.Equal(slotMid, ops[0].SlotId); // Lower-priority texture evicted first.
        Assert.True(orchestrator.EffectiveVramBudgetBytes <= allowedForTextures);
        Assert.True(orchestrator.ResidentMipBytes <= orchestrator.EffectiveVramBudgetBytes);

        // Pressure eases: driver usage drops back down -> slotMid promotes back to mip 0.
        provider.Snapshot = new VramBudgetSnapshot(
            BudgetBytes: 1024UL * 1024 * 1024,
            UsageBytes: 100UL * 1024 * 1024,
            IsAvailable: true);
        for (ulong frame = 6; frame <= 10; frame++)
        {
            orchestrator.UpdateObservation(slotNear, distanceMeters: 1f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frame);
            orchestrator.UpdateObservation(slotMid, distanceMeters: 2f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frame);
            orchestrator.Evaluate(frame, ops);
        }

        Assert.True(orchestrator.TryGetResidency(slotMid, out midState));
        Assert.Equal(0, midState.ResidentTopMip);
    }

    [Fact]
    public void PerFrameUploadCountAndByteBudgetsThrottlePromotions()
    {
        const int dim = 512;
        const int mips = 10;
        const int tail = 3;
        var mip2Bytes = TextureMipStreamingOrchestrator.ComputeResidentBytes(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, 2);

        var orchestrator = new TextureMipStreamingOrchestrator(capacity: 16);
        orchestrator.Configure(new TextureMipStreamingSettings
        {
            Enabled = true,
            VramBudgetBytes = 64UL * 1024 * 1024,
            MaxUploadsPerFrame = 2,
            MaxUploadBytesPerFrame = mip2Bytes + 1UL, // Allows 1st upload, blocks 2nd upload in the same frame!
            MinResidentTailDimension = 64,
            HysteresisFrames = 1,
            UseDriverMemoryBudget = false
        });

        var s0 = orchestrator.Register(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, tail, 2f);
        var s1 = orchestrator.Register(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, tail, 2f);
        var s2 = orchestrator.Register(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, tail, 2f);

        Span<MipStreamingOperation> ops = stackalloc MipStreamingOperation[16];
        orchestrator.UpdateObservation(s0, 1f, 1080f, 1f, 1);
        orchestrator.UpdateObservation(s1, 1f, 1080f, 1f, 1);
        orchestrator.UpdateObservation(s2, 1f, 1080f, 1f, 1);

        var count = orchestrator.Evaluate(1, ops);
        Assert.Equal(1, count); // Byte cap throttled to 1 upload despite MaxUploadsPerFrame == 2.

        // Raise byte cap so MaxUploadsPerFrame == 2 becomes the binding constraint.
        orchestrator.Configure(orchestrator.Settings with { MaxUploadBytesPerFrame = 16UL * 1024 * 1024 });
        orchestrator.UpdateObservation(s0, 1f, 1080f, 1f, 2);
        orchestrator.UpdateObservation(s1, 1f, 1080f, 1f, 2);
        orchestrator.UpdateObservation(s2, 1f, 1080f, 1f, 2);
        count = orchestrator.Evaluate(2, ops);
        Assert.Equal(2, count); // Count cap limits to 2 uploads even though 3 slots want promotion.
    }

    [Fact]
    public void HysteresisPreventsThrashingOnOscillatingCameraDistance()
    {
        const int dim = 1024;
        const int mips = 11;
        const int tail = 4;

        var orchestrator = new TextureMipStreamingOrchestrator(capacity: 8);
        orchestrator.Configure(new TextureMipStreamingSettings
        {
            Enabled = true,
            VramBudgetBytes = 64UL * 1024 * 1024,
            MinResidentTailDimension = 64,
            HysteresisFrames = 4,
            UseDriverMemoryBudget = false
        });

        var slot = orchestrator.Register(dim, dim, mips, 1, TexturePixelFormat.Bc7Rgba, tail, worldRadiusMeters: 2f);
        Span<MipStreamingOperation> ops = stackalloc MipStreamingOperation[8];

        // Oscillate between near (desired 0) and far (desired 4) every frame -> zero promotions/demotions.
        // End on frame 21 (odd -> far) so frame 22 begins a fresh near streak.
        for (ulong frame = 1; frame <= 21; frame++)
        {
            var dist = (frame % 2 == 0) ? 1f : 500f;
            orchestrator.UpdateObservation(slot, dist, 1080f, 1f, frame);
            var count = orchestrator.Evaluate(frame, ops);
            Assert.Equal(0, count);
        }

        Assert.Equal(0L, orchestrator.PromotionCount);
        Assert.Equal(0L, orchestrator.DemotionCount);

        // Hold steady near for 3 frames (< HysteresisFrames=4) -> still 0 promotions; 4th frame promotes.
        for (ulong frame = 22; frame <= 24; frame++)
        {
            orchestrator.UpdateObservation(slot, 1f, 1080f, 1f, frame);
            Assert.Equal(0, orchestrator.Evaluate(frame, ops));
        }

        orchestrator.UpdateObservation(slot, 1f, 1080f, 1f, 25);
        Assert.Equal(1, orchestrator.Evaluate(25, ops));
        Assert.Equal(MipStreamingAction.Promote, ops[0].Action);

        // Hold steady far: graceful demotion requires 2 * HysteresisFrames == 8 stable frames.
        for (ulong frame = 26; frame <= 32; frame++)
        {
            orchestrator.UpdateObservation(slot, 500f, 1080f, 1f, frame);
            Assert.Equal(0, orchestrator.Evaluate(frame, ops));
        }

        orchestrator.UpdateObservation(slot, 500f, 1080f, 1f, 33);
        Assert.Equal(1, orchestrator.Evaluate(33, ops));
        Assert.Equal(MipStreamingAction.Demote, ops[0].Action);
        Assert.Equal(tail, ops[0].TargetTopMip);
    }

    [Fact]
    public void SteadyStateEvaluationAllocatesZeroBytes()
    {
        var provider = new FakeVramBudgetProvider
        {
            Snapshot = new VramBudgetSnapshot(BudgetBytes: 512UL * 1024 * 1024, UsageBytes: 64UL * 1024 * 1024, IsAvailable: true)
        };
        var orchestrator = new TextureMipStreamingOrchestrator(capacity: 16, provider);
        orchestrator.Configure(TextureMipStreamingSettings.Default);

        var s0 = orchestrator.Register(512, 512, 10, 1, TexturePixelFormat.Bc7Rgba, 3, 2f);
        var s1 = orchestrator.Register(512, 512, 10, 1, TexturePixelFormat.Bc7Rgba, 3, 2f);
        Span<MipStreamingOperation> ops = stackalloc MipStreamingOperation[16];

        // Warmup
        for (ulong frame = 1; frame <= 8; frame++)
        {
            orchestrator.UpdateObservation(s0, 1f, 1080f, 1f, frame);
            orchestrator.UpdateObservation(s1, 100f, 1080f, 1f, frame);
            orchestrator.Evaluate(frame, ops);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (ulong frame = 9; frame <= 24; frame++)
        {
            orchestrator.UpdateObservation(s0, 1f, 1080f, 1f, frame);
            orchestrator.UpdateObservation(s1, 100f, 1080f, 1f, frame);
            orchestrator.Evaluate(frame, ops);
        }
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void UnfittablePromotionDoesNotPointlesslyEvictLowerPriorityTextures()
    {
        // Small texture (512x512 BC7, 10 mips, tail at 256 -> mip 1) is demotable from mip 0 (~349 KB) to mip 1 (~87 KB).
        // Huge texture (2048x2048 RGBA8, 12 mips, tail at 256 -> mip 3, ~349 KB) at mip 2 (512x512 RGBA8) needs ~1.4 MB.
        // Budget fits small at mip 0 + huge at tail (mip 3), but NOT huge at mip 2 even if small is evicted to tail.
        var smallMip0 = TextureMipStreamingOrchestrator.ComputeResidentBytes(512, 512, 10, 1, TexturePixelFormat.Bc7Rgba, 0);
        var smallTail = TextureMipStreamingOrchestrator.ComputeResidentBytes(512, 512, 10, 1, TexturePixelFormat.Bc7Rgba, 1);
        var hugeTail = TextureMipStreamingOrchestrator.ComputeResidentBytes(2048, 2048, 12, 1, TexturePixelFormat.Rgba8, 3);
        var hugeMip2 = TextureMipStreamingOrchestrator.ComputeResidentBytes(2048, 2048, 12, 1, TexturePixelFormat.Rgba8, 2);

        // Ensure hugeMip2 + smallTail > budget >= smallMip0 + hugeTail.
        var budget = smallMip0 + hugeTail + 1024UL;
        Assert.True(hugeMip2 + smallTail > budget);

        var orchestrator = new TextureMipStreamingOrchestrator(capacity: 8);
        orchestrator.Configure(new TextureMipStreamingSettings
        {
            Enabled = true,
            VramBudgetBytes = budget,
            MinResidentTailDimension = 256,
            HysteresisFrames = 1,
            UseDriverMemoryBudget = false
        });

        var smallSlot = orchestrator.Register(512, 512, 10, 1, TexturePixelFormat.Bc7Rgba, 0, 2f);
        var hugeSlot = orchestrator.Register(2048, 2048, 12, 1, TexturePixelFormat.Rgba8, 3, 2f);

        Span<MipStreamingOperation> ops = stackalloc MipStreamingOperation[8];
        orchestrator.UpdateObservation(smallSlot, distanceMeters: 5f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frameIndex: 1, priorityWeight: 0.5f);
        orchestrator.UpdateObservation(hugeSlot, distanceMeters: 1f, screenHeightPixels: 1080f, verticalFovRadians: 1f, frameIndex: 1, priorityWeight: 2.0f);

        var count = orchestrator.Evaluate(1, ops);
        Assert.Equal(0, count);
        Assert.True(orchestrator.TryGetResidency(smallSlot, out var smallState));
        Assert.Equal(0, smallState.ResidentTopMip); // Not needlessly evicted!
        Assert.True(orchestrator.TryGetResidency(hugeSlot, out var hugeState));
        Assert.Equal(3, hugeState.ResidentTopMip);
    }

    [Fact]
    public void SettingsValidationRejectsInvalidDriverHeadroomFraction()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TextureMipStreamingSettings { Enabled = true, DriverBudgetHeadroomFraction = 0f }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TextureMipStreamingSettings { Enabled = true, DriverBudgetHeadroomFraction = 1.5f }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TextureMipStreamingSettings { Enabled = true, DriverBudgetHeadroomFraction = float.NaN }.Validate());

        // Disabled settings do not throw even with non-default fields.
        new TextureMipStreamingSettings { Enabled = false, DriverBudgetHeadroomFraction = 0f }.Validate();
    }

    [Fact]
    public void CookedTextureReadSupportsTallStripsWithinPixelBudgetAndRejectsOversizedDimensions()
    {
        const int stripW = 64;
        const int stripH = 8192;
        var pixels = new byte[stripW * stripH * 4];
        var cooked = CookedTexture.CookFromRgba(
            new RgbaTextureImage(stripW, stripH, pixels, TextureColorSpace.Srgb),
            generateMipmaps: false,
            format: TexturePixelFormat.Bc1Rgba);

        using var ms = new MemoryStream();
        cooked.Write(ms);
        var roundTripped = CookedTexture.Read(ms.ToArray());
        Assert.Equal(stripW, roundTripped.Width);
        Assert.Equal(stripH, roundTripped.Height);
        Assert.Equal(1, roundTripped.MipCount);

        // Exceeding pixel budget (8192x8192 > 4096x4096) or strip limit (1x32768 > 16384) must fail.
        var badHeader = ms.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(badHeader.AsSpan(8), 8192);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(badHeader.AsSpan(12), 8192);
        Assert.Throws<InvalidDataException>(() => CookedTexture.Read(badHeader));

        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(badHeader.AsSpan(8), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(badHeader.AsSpan(12), 32768);
        Assert.Throws<InvalidDataException>(() => CookedTexture.Read(badHeader));
    }

    [Fact]
    public void DepthSortDescendingOrdersKeysWithoutAllocations()
    {
        const int count = 96; // Crosses InsertionSortThreshold = 24.
        var keys = new float[count];
        var values = new int[count];
        var rng = new Random(42);
        for (var i = 0; i < count; i++)
        {
            keys[i] = i % 7 == 0 ? 12.5f : (float)(rng.NextDouble() * 200.0 - 50.0);
            values[i] = i;
        }

        var warmupKeys = (float[])keys.Clone();
        var warmupValues = (int[])values.Clone();
        DepthSort.SortDescending(warmupKeys, warmupValues);

        var runKeys = (float[])keys.Clone();
        var runValues = (int[])values.Clone();
        var before = GC.GetAllocatedBytesForCurrentThread();
        DepthSort.SortDescending(runKeys, runValues);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

        for (var i = 1; i < count; i++)
            Assert.True(runKeys[i - 1] >= runKeys[i], $"Out of descending order at index {i}: {runKeys[i - 1]} < {runKeys[i]}.");
        for (var i = 0; i < count; i++)
            Assert.Equal(keys[runValues[i]], runKeys[i]);
    }
}
