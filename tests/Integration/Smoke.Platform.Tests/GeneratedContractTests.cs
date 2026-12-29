using Smoke.Animation;
using Smoke.Assets;
using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Hosting;
using Smoke.Physics;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GeneratedContractTests
{
    [Fact]
    public void MaterialLayoutsMatchUniformAndStorageBufferOffsets()
    {
        Assert.Equal(256UL, VulkanViewportRenderer.MaterialStride(false, 256));
        Assert.Equal(512UL, VulkanViewportRenderer.MaterialStride(true, 256));
        Assert.Equal(256UL, VulkanViewportRenderer.MaterialStride(false, 16));
        Assert.Equal(320UL, VulkanViewportRenderer.MaterialStride(true, 16));
        Assert.Equal(320, Unsafe.SizeOf<GpuMaterialParams>());
        Assert.Equal(176, Unsafe.SizeOf<GpuBindlessMaterial>());
        Assert.Equal(96, Marshal.OffsetOf<GpuMaterialParams>(nameof(GpuMaterialParams.FoliagePalette0)).ToInt32());
        Assert.Equal(192, Marshal.OffsetOf<GpuMaterialParams>(nameof(GpuMaterialParams.ExtendedSurface)).ToInt32());
        Assert.Equal(208, Marshal.OffsetOf<GpuMaterialParams>(nameof(GpuMaterialParams.SubsurfaceProfile)).ToInt32());
        Assert.Equal(224, Marshal.OffsetOf<GpuMaterialParams>(nameof(GpuMaterialParams.TransmissionProfile)).ToInt32());
        Assert.Equal(240, Marshal.OffsetOf<GpuMaterialParams>(nameof(GpuMaterialParams.TransmissionParams)).ToInt32());
        Assert.Equal(256, Marshal.OffsetOf<GpuMaterialParams>(nameof(GpuMaterialParams.CustomParams0)).ToInt32());
        GpuBindlessMaterial material = new() { Tex0 = new(1, 2, 3, 4), Tex1 = new(5, 0, 0, 0) };
        var words = MemoryMarshal.Cast<GpuBindlessMaterial, uint>(MemoryMarshal.CreateReadOnlySpan(in material, 1));
        Assert.True(words[36..].SequenceEqual<uint>([1u, 2, 3, 4, 5, 0, 0, 0]));
    }

    [Fact]
    public void EveryAsyncSlotCanBePromoted()
    {
        using var renderer = new VulkanViewportRenderer(0, 0);
        var slots = Enum.GetValues<AsyncPipelineSlot>();
        Assert.Equal(AsyncPipelineCompilationTracker.SlotCount, slots.Length);
        foreach (var slot in slots)
            renderer.PromoteAsyncPipeline(slot, default);
        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.PromoteAsyncPipeline((AsyncPipelineSlot)999, default));
    }

    [Fact]
    public void AnimationHeaderPreservesVersionAndPayloadBounds()
    {
        var skeleton = new Skeleton(["root"], [-1], [JointTransform.Identity], [Matrix4x4.Identity]);
        using var output = new MemoryStream();
        new AnimationPack(skeleton, [], []).Write(output);
        var data = output.ToArray();
        Assert.True(data.AsSpan(0, 6).SequenceEqual("SMAP\u0003\0"u8));
        Assert.Equal(data.Length - 16, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12)));
        Assert.Equal(1, AnimationPack.Read(data).Skeleton.JointCount);
        Assert.Throws<InvalidDataException>(() => AnimationPack.Read(data.AsSpan(0, 15)));
        Assert.Throws<InvalidDataException>(() => AnimationPack.Read(data.AsSpan(0, data.Length - 1)));
        data[4]++;
        Assert.Throws<InvalidDataException>(() => AnimationPack.Read(data));
    }

    [Fact]
    public void CacheHeadersPreserveUnalignedLengthsAndLayeredImageData()
    {
        if (!CookedAssetCache.IsEnabled) return;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            byte[] pixel = [3, 4, 5, 6];
            CookedAssetCache.WriteBlob("sample", "test", pixel, directory.FullName);
            var blob = File.ReadAllBytes(Path.Combine(directory.FullName, "blobs", "sample_test.smkb"));
            Assert.True(blob.AsSpan(0, 9).SequenceEqual("SMKB\0\u0004\0\0\0"u8));
            Assert.True(CookedAssetCache.TryReadBlob("sample", "test", 4, out var bytes, directory.FullName));
            Assert.Equal(pixel, bytes);

            var first = new RgbaTextureImage(1, 1, pixel);
            var second = new RgbaTextureImage(16, 16, new byte[1024]);
            CookedAssetCache.WriteLayeredTexturePair("pair", "test", first, second, directory.FullName);
            var pair = File.ReadAllBytes(Path.Combine(directory.FullName, "textures", "pair_test.smkl"));
            Assert.True(pair.AsSpan(0, 8).SequenceEqual("SMKL\u0001\0\u0002\0"u8));
            Assert.True(CookedAssetCache.TryReadLayeredTexturePair("pair", "test", out var a, out var b, directory.FullName));
            Assert.True(a.Pixels.Span.SequenceEqual(pixel));
            Assert.True(b.Pixels.Span.SequenceEqual(second.Pixels.Span));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class Recorder : GameSubsystem, IAudioCueSink
    {
        public List<int> Calls { get; } = [];
        protected override void OnFixedUpdate(in FixedStepContext step) => Calls.Add(1);
        protected override void OnUpdate(in FrameStepContext frame)
        {
            Calls.Add(2);
            Events.Publish(new AudioCueEvent(4, default));
        }
        protected override void OnLateUpdate(in FrameStepContext frame) => Calls.Add(3);
        public void Dispatch(in AudioCueEvent cue) => Calls.Add(cue.CueId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostKeepsExternalCallbacksAndDispatchesBuiltInPhasesInOrder(bool asyncInit)
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        var recorder = new Recorder();
        using var builder = new GameHostBuilder();
        using var host = builder.UseFixedStep(0.01).AddPhysics(world).AddSubsystem(recorder)
            .AddAudioCues(recorder).Build();
        if (asyncInit) await host.InitializeAsync(TestContext.Current.CancellationToken);
        else host.Initialize();

        host.StepFrame(0.025);
        Assert.Equal([1, 1, 2, 3, 4], recorder.Calls);
        Assert.Equal(2UL, host.GetRequiredSubsystem<PhysicsStepSubsystem>().StepCount);
        recorder.Calls.Clear();
        host.GetRequiredSubsystem<AudioCueSubsystem>().IsEnabled = false;
        host.StepFrame(0.01, pauseOverride: true);
        Assert.Equal([2, 3], recorder.Calls);
    }
}
