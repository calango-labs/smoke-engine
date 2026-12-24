using System.Numerics;
using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class Noise2DTests
{
    [Fact]
    public void SampleBatchMatchesScalarAcrossPositiveNegativeAndTailLengths()
    {
        // Deliberately non-multiple of both 4 (NEON/SSE) and 8 (AVX2) to exercise SIMD body + scalar tail.
        const int count = 137;
        var xs = new float[count];
        var ys = new float[count];
        var batch = new float[count];

        for (var i = 0; i < count; i++)
        {
            xs[i] = -31.75f + i * 0.43f;
            ys[i] = 19.25f - i * 0.37f;
        }

        foreach (var seed in new[] { 0, 42, -1337, int.MaxValue })
        {
            Noise2D.SampleBatch(xs, ys, batch, seed);

            for (var i = 0; i < count; i++)
            {
                var expected = Noise2D.Sample(xs[i], ys[i], seed);
                Assert.InRange(expected, -1.0001f, 1.0001f);
                Assert.True(
                    MathF.Abs(expected - batch[i]) <= 1e-5f,
                    $"Mismatch at index {i} (seed {seed}): scalar={expected}, batch={batch[i]}");
            }
        }
    }

    [Fact]
    public void FbmBatchAndFbmGridMatchScalar()
    {
        const int width = 35;
        const int height = 19;
        const float originX = -12.5f;
        const float originY = 7.25f;
        const float stepX = 0.21f;
        const float stepY = 0.17f;
        const int seed = 9001;

        var total = width * height;
        var xs = new float[total];
        var ys = new float[total];
        var fbmBatch = new float[total];
        var fbmGrid = new float[total];
        var sampleGrid = new float[total];

        for (var row = 0; row < height; row++)
        {
            var y = originY + row * stepY;
            for (var col = 0; col < width; col++)
            {
                var idx = row * width + col;
                xs[idx] = originX + col * stepX;
                ys[idx] = y;
            }
        }

        Noise2D.FbmBatch(xs, ys, fbmBatch, seed, octaves: 4, lacunarity: 2.05f, gain: 0.48f);
        Noise2D.FbmGrid(originX, originY, stepX, stepY, width, height, fbmGrid, seed, octaves: 4, lacunarity: 2.05f, gain: 0.48f);
        Noise2D.SampleGrid(originX, originY, stepX, stepY, width, height, sampleGrid, seed);

        for (var i = 0; i < total; i++)
        {
            var expectedFbm = Noise2D.Fbm(xs[i], ys[i], seed, octaves: 4, lacunarity: 2.05f, gain: 0.48f);
            var expectedSample = Noise2D.Sample(xs[i], ys[i], seed);

            Assert.InRange(expectedFbm, -1.0001f, 1.0001f);
            Assert.True(MathF.Abs(expectedFbm - fbmBatch[i]) <= 1e-5f, $"FbmBatch mismatch at {i}");
            Assert.True(MathF.Abs(expectedFbm - fbmGrid[i]) <= 1e-4f, $"FbmGrid mismatch at {i}");
            Assert.True(MathF.Abs(expectedSample - sampleGrid[i]) <= 1e-4f, $"SampleGrid mismatch at {i}");
        }
    }

    [Fact]
    public void NoiseIsContinuousBoundedAndSeedSensitive()
    {
        var min = float.PositiveInfinity;
        var max = float.NegativeInfinity;
        var maxNeighborDelta = 0f;
        var seedDiffSum = 0f;

        for (var i = 0; i < 400; i++)
        {
            var x = i * 0.05f;
            var y = i * 0.03f - 5f;
            var a = Noise2D.Sample(x, y, seed: 1);
            var b = Noise2D.Sample(x + 0.01f, y + 0.01f, seed: 1);
            var c = Noise2D.Sample(x, y, seed: 2);

            min = MathF.Min(min, a);
            max = MathF.Max(max, a);
            maxNeighborDelta = MathF.Max(maxNeighborDelta, MathF.Abs(a - b));
            seedDiffSum += MathF.Abs(a - c);

            Assert.InRange(Noise2D.Sample01(x, y, seed: 1), 0f, 1f);
            Assert.InRange(Noise2D.Fbm01(x, y, seed: 1), 0f, 1f);
        }

        Assert.True(min < -0.25f && max > 0.25f, $"Expected non-degenerate range, got [{min}, {max}]");
        Assert.True(maxNeighborDelta < 0.08f, $"Expected smooth gradient noise, max delta={maxNeighborDelta}");
        Assert.True(seedDiffSum > 20f, $"Expected distinct outputs across seeds, diffSum={seedDiffSum}");
    }

    [Fact]
    public void HashCellIsDeterministicAndUniformInUnitSquare()
    {
        var sum = Vector2.Zero;
        const int side = 32;

        for (var y = -16; y < 16; y++)
        {
            for (var x = -16; x < 16; x++)
            {
                var h1 = Noise2D.HashCell(x, y, seed: 77);
                var h2 = Noise2D.HashCell(x, y, seed: 77);
                Assert.Equal(h1, h2);

                var u = Noise2D.HashCell01(x, y, seed: 77);
                Assert.InRange(u, 0f, 1f);
                Assert.True(u < 1f);

                var v = Noise2D.HashCellVector2(x, y, seed: 77);
                Assert.True(v.X >= 0f && v.X < 1f);
                Assert.True(v.Y >= 0f && v.Y < 1f);
                sum += v;
            }
        }

        var mean = sum / (side * side);
        Assert.InRange(mean.X, 0.42f, 0.58f);
        Assert.InRange(mean.Y, 0.42f, 0.58f);
    }

    [Fact]
    public void HotPathsAllocateZeroBytes()
    {
        var xs = new float[256];
        var ys = new float[256];
        var dst = new float[256];
        for (var i = 0; i < xs.Length; i++)
        {
            xs[i] = i * 0.13f;
            ys[i] = i * 0.19f;
        }

        // Warmup JIT.
        _ = Noise2D.Sample(1.2f, 3.4f, 1);
        _ = Noise2D.Fbm(1.2f, 3.4f, 1);
        _ = Noise2D.HashCellVector2(4, 9, 1);
        Noise2D.SampleBatch(xs, ys, dst, 1);
        Noise2D.FbmBatch(xs, ys, dst, 1);
        Noise2D.SampleGrid(0f, 0f, 0.1f, 0.1f, 16, 16, dst, 1);
        Noise2D.FbmGrid(0f, 0f, 0.1f, 0.1f, 16, 16, dst, 1);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var acc = 0f;
        for (var iter = 0; iter < 100; iter++)
        {
            acc += Noise2D.Sample(iter * 0.1f, iter * 0.2f, 1);
            acc += Noise2D.Fbm(iter * 0.1f, iter * 0.2f, 1);
            acc += Noise2D.HashCellVector2(iter, -iter, 1).X;
            Noise2D.SampleBatch(xs, ys, dst, 1);
            Noise2D.FbmBatch(xs, ys, dst, 1);
            Noise2D.SampleGrid(0f, 0f, 0.1f, 0.1f, 16, 16, dst, 1);
            Noise2D.FbmGrid(0f, 0f, 0.1f, 0.1f, 16, 16, dst, 1);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, allocated);
        Assert.True(float.IsFinite(acc));
    }

    [Fact]
    public void ValidatesInvalidArguments()
    {
        var xs = new float[8];
        var ys = new float[6];
        var dst = new float[4];

        Assert.Throws<ArgumentException>(() => Noise2D.SampleBatch(xs, ys, new float[8]));
        Assert.Throws<ArgumentException>(() => Noise2D.SampleBatch(xs, new float[8], dst));
        Assert.Throws<ArgumentOutOfRangeException>(() => Noise2D.Fbm(0f, 0f, octaves: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Noise2D.Fbm(0f, 0f, octaves: 17));
        Assert.Throws<ArgumentOutOfRangeException>(() => Noise2D.Fbm(0f, 0f, lacunarity: 0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => Noise2D.Fbm(0f, 0f, gain: -0.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => Noise2D.SampleGrid(float.NaN, 0f, 1f, 1f, 4, 4, new float[16]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Noise2D.SampleGrid(0f, 0f, 1f, 1f, -1, 4, new float[16]));
        Assert.Throws<ArgumentException>(() => Noise2D.SampleGrid(0f, 0f, 1f, 1f, 4, 4, new float[8]));
    }
}
