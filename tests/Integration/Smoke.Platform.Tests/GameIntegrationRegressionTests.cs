using Smoke.Graphics.Abstractions;
using Smoke.UI;
using Smoke.World;
using System.Diagnostics;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GameIntegrationRegressionTests
{
    [Fact]
    public void UITextWrapperWrapsWordsExplicitNewlinesAndLongTokensWithZeroAllocations()
    {
        var metrics = MsdfFontAtlasSet.CreateMonospaceFallback().GetMetrics(FontRole.FieldReportBody);
        const string sample = "Hello tactical world\nNext line\nSupercalifragilistic";
        Span<UITextLineSlice> lines = stackalloc UITextLineSlice[16];

        var count = UITextWrapper.Wrap(sample, maxWidth: 120f, fontSize: 16f, metrics, lines);
        Assert.Equal(6, count);
        for (var i = 0; i < count; i++)
            Assert.True(lines[i].Width <= 120.01f, $"Line {i} exceeded maxWidth: {lines[i].Width}");

        Assert.Equal("Hello", sample.Substring(lines[0].Start, lines[0].Length));
        Assert.Equal("tactical", sample.Substring(lines[1].Start, lines[1].Length));
        Assert.Equal("world", sample.Substring(lines[2].Start, lines[2].Length));
        Assert.Equal("Next line", sample.Substring(lines[3].Start, lines[3].Length));
        Assert.Equal("Supercalifra", sample.Substring(lines[4].Start, lines[4].Length));
        Assert.Equal("gilistic", sample.Substring(lines[5].Start, lines[5].Length));

        // Warm past tiered compilation threshold before measuring steady-state allocations.
        for (var i = 0; i < 64; i++)
            _ = UITextWrapper.Wrap(sample, 120f, 16f, metrics, lines);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
            _ = UITextWrapper.Wrap(sample, 120f, 16f, metrics, lines);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void ViewportMeshInstanceEqualityCoversDrawDistanceAndFlipbookWithZeroAllocations()
    {
        var pose = new ViewportMeshInstance(Vector3.Zero, Quaternion.Identity, Vector3.One)
        {
            DrawDistance = new MeshDistanceRange(4f, 12f),
            FlipbookFrame = 0u
        };
        var same = pose with { DrawDistance = new MeshDistanceRange(4f, 12f), FlipbookFrame = 0u };
        var differentRange = pose with { DrawDistance = new MeshDistanceRange(4f, 16f) };
        var differentFlipbook = pose with { FlipbookFrame = 7u };

        Assert.Equal(pose, same);
        Assert.Equal(pose.GetHashCode(), same.GetHashCode());
        Assert.True(pose == same);
        Assert.False(pose != same);

        Assert.NotEqual(pose, differentRange);
        Assert.False(pose == differentRange);
        Assert.True(pose != differentRange);

        Assert.NotEqual(pose, differentFlipbook);
        Assert.False(pose == differentFlipbook);
        Assert.True(pose != differentFlipbook);

        // Warm EqualityComparer<T>.Default singletons and tiered compilation before measuring.
        for (var i = 0; i < 64; i++)
        {
            _ = pose == same;
            _ = pose == differentRange;
            _ = pose == differentFlipbook;
        }

        var matches = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1024; i++)
        {
            if (pose == same)
                matches++;
            if (pose == differentRange)
                matches++;
            if (pose == differentFlipbook)
                matches++;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(1024, matches);
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void OrbitalFlockSimulatorFullCapacityIsDeterministicZeroAllocAndWithinBudget()
    {
        Span<OrbitalFlockAnchor> anchors = stackalloc OrbitalFlockAnchor[OrbitalFlockSimulator.MaxFlocks];
        for (var i = 0; i < 8; i++)
            anchors[i] = new OrbitalFlockAnchor(0x2000_0000u | (uint)(i + 10), new Vector3(1000f + i * 70f, 10f, 1200f), 0.9f, 1, 8);
        for (var i = 0; i < 4; i++)
            anchors[8 + i] = new OrbitalFlockAnchor(0x1000_0000u | (uint)i, new Vector3(1100f + i * 80f, 10f, 1400f), 0.85f, 2, 7);

        var viewer = new Vector3(1200f, 10f, 1300f);
        var simA = new OrbitalFlockSimulator();
        var simB = new OrbitalFlockSimulator();
        var posesA = new OrbitalBirdPose[OrbitalFlockSimulator.MaxTotalBirds];
        var posesB = new OrbitalBirdPose[OrbitalFlockSimulator.MaxTotalBirds];

        for (var tick = 0u; tick < 300u; tick++)
        {
            _ = simA.Step(anchors, 1f / 60f, tick);
            _ = simB.Step(anchors, 1f / 60f, tick);
            _ = simA.CopyBirdPoses(viewer, 1000f, posesA);
            _ = simB.CopyBirdPoses(viewer, 1000f, posesB);
            _ = simA.TryPollCall(viewer, 1000f, out _, out _);
            _ = simB.TryPollCall(viewer, 1000f, out _, out _);
        }

        Assert.Equal(OrbitalFlockSimulator.MaxFlocks, simA.ActiveFlockCount);
        Assert.True(simA.ActiveBirdCount >= 72);
        var countA = simA.CopyBirdPoses(viewer, 1000f, posesA);
        var countB = simB.CopyBirdPoses(viewer, 1000f, posesB);
        Assert.Equal(countA, countB);
        for (var i = 0; i < countA; i++)
            Assert.Equal(posesA[i], posesB[i]);

        const int iterationsPerBatch = 1000;
        const int batches = 3;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var bestMeanMs = double.PositiveInfinity;
        for (var batch = 0; batch < batches; batch++)
        {
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < iterationsPerBatch; i++)
            {
                var tick = (uint)(300 + batch * iterationsPerBatch + i);
                _ = simA.Step(anchors, 1f / 60f, tick);
                _ = simA.CopyBirdPoses(viewer, 1000f, posesA);
                _ = simA.TryPollCall(viewer, 1000f, out _, out _);
            }
            bestMeanMs = Math.Min(bestMeanMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds / iterationsPerBatch);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.Equal(0L, allocated);
        Assert.True(bestMeanMs <= 0.05, $"Expected OrbitalFlockSimulator full-capacity mean <= 0.05 ms, observed {bestMeanMs:F5} ms.");
    }
}
