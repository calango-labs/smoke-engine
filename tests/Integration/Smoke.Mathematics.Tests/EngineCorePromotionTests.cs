using Smoke.Core;
using Smoke.Diagnostics;
using Smoke.Platform;
using System.Numerics;
using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class EngineCorePromotionTests
{
    [Fact]
    public void Transform3FastMatrixMatchesStandardComposition()
    {
        var transform = new Transform3(
            new Vector3(3.5f, -2f, 4.25f),
            Quaternion.CreateFromYawPitchRoll(0.6f, -0.3f, 0.2f),
            new Vector3(1.5f, 0.75f, 2.25f));
        var expected = Matrix4x4.CreateScale(transform.Scale) *
            Matrix4x4.CreateFromQuaternion(transform.Orientation) *
            Matrix4x4.CreateTranslation(transform.Position);
        var actual = transform.ToMatrix();

        var sample = new Vector3(1f, 2f, -3f);
        Assert.True(Vector3.Distance(Vector3.Transform(sample, expected), Vector3.Transform(sample, actual)) < 1e-5f);
        Assert.True(Vector3.Distance(transform.TransformPoint(sample), Vector3.Transform(sample, expected)) < 1e-5f);
    }

    [Fact]
    public void BoundingBox3AndCamera3DHelpersWorkAsExpected()
    {
        var box = BoundingBox3.CreateFromPoints([new Vector3(-1, 0, 2), new Vector3(3, 4, -2)]);
        Assert.Equal(new Vector3(1, 2, 0), box.Center);
        Assert.Equal(new Vector3(4, 4, 4), box.Size);
        Assert.Equal(0f, box.DistanceSquared(new Vector3(0, 1, 0)));
        Assert.Equal(4f, box.DistanceSquared(new Vector3(5, 2, 0)), 4);

        var eye = Camera3D.ComputeOrbitEye(new Vector3(1, 2, 3), 0f, 0f, 5f);
        Assert.True(Vector3.Distance(new Vector3(1, 2, 8), eye) < 1e-5f);

        var capsuleA = new UprightCapsule(Vector3.Zero, 1.8f, 0.35f);
        var capsuleB = new UprightCapsule(new Vector3(0.5f, 0f, 0f), 1.8f, 0.35f);
        var capsuleAbove = new UprightCapsule(new Vector3(0f, 2.5f, 0f), 1.8f, 0.35f);
        Assert.True(capsuleA.Overlaps(in capsuleB));
        Assert.False(capsuleA.Overlaps(in capsuleAbove));
    }

    [Fact]
    public void FixedStepClockClampsCatchUpAndExposesAlpha()
    {
        var clock = new FixedStepClock(0.02, maxCatchUpSteps: 3);
        Assert.Equal(1, clock.TakeSteps(0.03));
        Assert.InRange(clock.Alpha, 0.49, 0.51);
        Assert.Equal(3, clock.TakeSteps(1.0));
        clock.Reset();
        Assert.Equal(0.0, clock.Alpha);
    }

    [Fact]
    public void ChunkedEventLogSharesBlocksAndPreservesSnapshots()
    {
        var builder = new ChunkedEventLog<int>.Builder();
        for (var i = 0; i < ChunkedEventLog<int>.BlockSize + 10; i++)
            builder.Add(i);
        var snap1 = builder.Capture();
        builder.Add(9999);
        var snap2 = builder.Capture();

        Assert.Equal(ChunkedEventLog<int>.BlockSize + 10, snap1.Length);
        Assert.Equal(ChunkedEventLog<int>.BlockSize + 11, snap2.Length);
        Assert.Equal(9999, snap2[^1]);
    }

    [Fact]
    public void FrameTimingsSummarizeIsNonDestructive()
    {
        var timings = new FrameTimings(4);
        timings.Record(400);
        timings.Record(100);
        timings.Record(300);
        timings.Record(200);
        var first = timings.SummarizeExtended();
        var second = timings.SummarizeExtended();
        Assert.Equal(first, second);
        Assert.Equal(4, first.SampleCount);
    }

    [Fact]
    public void KeyboardStateTracksPressedHeldAxisAndClearsOnFocusLoss()
    {
        var kb = new KeyboardState();
        kb.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.W, IsDown: true));
        Assert.True(kb.IsDown(KeyCode.W));
        Assert.True(kb.WasPressed(KeyCode.W));
        Assert.Equal(1f, kb.Axis(KeyCode.W, KeyCode.S));

        kb.EndFrame();
        Assert.False(kb.WasPressed(KeyCode.W));
        Assert.True(kb.IsDown(KeyCode.W));

        kb.Process(new InputEvent(InputEventKind.Focus, IsDown: false));
        Assert.False(kb.IsDown(KeyCode.W));
    }

    [Fact]
    public void FileHotReloadTrackerDebouncesChangesAndPollsZeroAlloc()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"smoke-hotreload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var file = Path.Combine(tempDir, "scene.smscene");
        File.WriteAllText(file, "{}");
        try
        {
            using var tracker = new FileHotReloadTracker(file, debounceMilliseconds: 40);
            Assert.False(tracker.TryConsumeChanged());

            // Warmup and assert 0-byte polling when idle.
            _ = GC.GetAllocatedBytesForCurrentThread();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 500; i++)
                Assert.False(tracker.TryConsumeChanged());
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, allocated);

            // Trigger burst changes; should consume once after debounce settles.
            tracker.NotifyChange();
            Assert.False(tracker.TryConsumeChanged());
            Thread.Sleep(60);
            Assert.True(tracker.TryConsumeChanged());
            Assert.False(tracker.TryConsumeChanged());

            // Also verify real disk write triggers watcher.
            File.WriteAllText(file, "{\"version\":1}");
            var observed = false;
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline)
            {
                if (tracker.TryConsumeChanged())
                {
                    observed = true;
                    break;
                }
                Thread.Sleep(15);
            }
            Assert.True(observed);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ZstandardCodecBufferReusesContextsAcrossRepeatedRoundTrips()
    {
        using var codec = new ZstandardCodecBuffer();
        Span<byte> source = stackalloc byte[512];
        for (var i = 0; i < source.Length; i++)
            source[i] = (byte)((i * 13) & 0xFF);
        Span<byte> compressed = stackalloc byte[1024];
        Span<byte> roundTrip = stackalloc byte[512];

        // Warmup JIT.
        Assert.True(codec.TryCompress(source, compressed, out var written));
        Assert.True(codec.TryDecompress(compressed[..written], roundTrip, out var read));
        Assert.Equal(source.Length, read);

        // .NET 11.0.1 System.IO.Compression allocates ~608 B per round-trip internally during off-tick I/O;
        // verify context reuse succeeds cleanly within a tight bounded per-call ceiling.
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            Assert.True(codec.TryCompress(source, compressed, out written));
            Assert.True(codec.TryDecompress(compressed[..written], roundTrip, out read));
            Assert.Equal(source.Length, read);
            Assert.True(source.SequenceEqual(roundTrip));
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(allocated, 0, 1024L * 100);
    }

    [Fact]
    public void Transform3ComposeMatricesMatchesToMatrixWithZeroAllocations()
    {
        Span<Transform3> transforms =
        [
            new(new Vector3(1f, 2f, 3f), Quaternion.CreateFromYawPitchRoll(0.5f, -0.2f, 0.1f), new Vector3(1f, 2f, 0.5f)),
            new(new Vector3(-4f, 0f, 8f), Quaternion.CreateFromYawPitchRoll(-1.1f, 0.3f, -0.4f), Vector3.One),
            Transform3.Identity
        ];
        Span<Matrix4x4> matrices = stackalloc Matrix4x4[3];

        // Warmup JIT.
        Transform3.ComposeMatrices(transforms, matrices);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            Transform3.ComposeMatrices(transforms, matrices);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        for (var i = 0; i < transforms.Length; i++)
            Assert.Equal(transforms[i].ToMatrix(), matrices[i]);
    }
}
