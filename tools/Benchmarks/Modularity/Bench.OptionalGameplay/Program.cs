using Smoke.Hosting;
using System.Diagnostics;
using System.Globalization;

const int warmup = 10_000;
const int frames = 100_000;
// Warm up process-wide initialization before measuring a fresh instance.
using (var first = new GameHostBuilder().Build())
    first.Initialize();
var startBytes = GC.GetAllocatedBytesForCurrentThread();
using var host = new GameHostBuilder().Build();
host.Initialize();
var startupBytes = GC.GetAllocatedBytesForCurrentThread() - startBytes;
if (!host.Subsystems.IsEmpty || !host.SaveParticipants.IsEmpty)
    throw new InvalidOperationException("An empty host registered optional state.");

for (var i = 0; i < warmup; i++)
    host.StepFrame(1d / 60);

Span<double> times = stackalloc double[20];
var index = host.FrameIndex;
foreach (ref var sample in times)
{
    var start = Stopwatch.GetTimestamp();
    var before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < frames; i++)
        host.StepFrame(1d / 60);
    var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    sample = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    if (allocated != 0)
        throw new InvalidOperationException($"Empty host allocated {allocated} bytes.");
}
if (host.FrameIndex - index != (ulong)(times.Length * frames))
    throw new InvalidOperationException("Unexpected frame count.");
times.Sort();
Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"startupBytes={startupBytes} framesPerBatch={frames} batches={times.Length} allocatedBytes=0 medianMs={(times[9]+times[10])/2:F3} p95Ms={times[18]:F3}"));
