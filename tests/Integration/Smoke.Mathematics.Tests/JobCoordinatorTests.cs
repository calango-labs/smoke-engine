using Smoke.Core;
using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class JobCoordinatorTests
{
    private sealed class CountingJob(int[] counts) : IParallelJob
    {
        public void Execute(int index, int workerIndex) => Interlocked.Increment(ref counts[index]);
    }

    [Fact]
    public void DispatchWaitsForBackgroundWorkWhenCallerThrows()
    {
        using var jobs = new JobCoordinator(2);
        using var started = new ManualResetEventSlim();
        var finished = 0;
        Assert.Throws<InvalidOperationException>(() => jobs.DispatchWorkers(2, worker =>
        {
            if (worker == 0)
            {
                Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                throw new InvalidOperationException();
            }
            started.Set();
            Thread.Sleep(50);
            Volatile.Write(ref finished, 1);
        }));
        Assert.Equal(1, Volatile.Read(ref finished));
        jobs.DispatchWorkers(2, _ => Interlocked.Increment(ref finished));
        Assert.Equal(3, finished);
    }

    [Fact]
    public void DispatchJoinsEveryGenerationBeforeReusingCallbacks()
    {
        using var jobs = new JobCoordinator(4);
        var counts = new int[4];
        Action<int> execute = worker =>
        {
            if (worker == 1 && (counts[worker] & 1) == 1)
                Thread.SpinWait(500);
            counts[worker]++;
        };
        for (var i = 0; i < 4096; i++)
        {
            jobs.DispatchWorkers((i & 1) == 0 ? 2 : 4, execute);
            Assert.Equal(i + 1, counts[1]);
            Assert.Equal((i + 1) / 2, counts[2]);
            Assert.Equal((i + 1) / 2, counts[3]);
        }
    }

    [Fact]
    public void DispatchReachesWorkersAroundTheMomentTheyGoToSleep()
    {
        using var jobs = new JobCoordinator(4);
        var total = 0;
        Action<int> execute = _ => Interlocked.Increment(ref total);
        for (var i = 0; i < 2000; i++)
        {
            jobs.DispatchWorkers(4, execute);
            Assert.Equal((i + 1) * 4, Volatile.Read(ref total));
            // Gaps from zero to well past the time that idle workers spin.
            Thread.SpinWait(i % 200 * 10);
            if (i % 500 == 0)
                Thread.Sleep(2);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ParallelFor_ExecutesEveryItemExactlyOnce(int workerCount)
    {
        using var jobs = new JobCoordinator(workerCount);
        const int itemCount = 512;
        var counts = new int[itemCount];
        var job = new CountingJob(counts);

        jobs.ParallelFor(itemCount, minBatchSize: 16, job);

        for (var i = 0; i < itemCount; i++)
            Assert.Equal(1, counts[i]);
    }

    [Fact]
    public void ParallelFor_SteadyStateDispatch_AllocatesZeroBytes()
    {
        using var jobs = new JobCoordinator(workerCount: 4);
        const int itemCount = 256;
        var counts = new int[itemCount];
        var job = new CountingJob(counts);

        // Warmup
        jobs.ParallelFor(itemCount, minBatchSize: 16, job);
        Array.Clear(counts);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var iter = 0; iter < 10; iter++)
            jobs.ParallelFor(itemCount, minBatchSize: 16, job);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
        for (var i = 0; i < itemCount; i++)
            Assert.Equal(10, counts[i]);
    }

    [Fact]
    public void BackgroundWorkerExceptionPropagatesToCallerAndLeavesCoordinatorReusable()
    {
        using var jobs = new JobCoordinator(workerCount: 2);
        var thrown = Assert.Throws<InvalidOperationException>(() => jobs.DispatchWorkers(2, worker =>
        {
            if (worker == 1)
                throw new InvalidOperationException("worker boom");
        }));
        Assert.Equal("worker boom", thrown.Message);

        var counts = new int[64];
        jobs.ParallelFor(counts.Length, minBatchSize: 8, new CountingJob(counts));
        for (var i = 0; i < counts.Length; i++)
            Assert.Equal(1, counts[i]);
    }
}
