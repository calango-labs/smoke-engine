using Smoke.Core;
using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class FileChangeWatcherTests : IDisposable
{
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    // The temporary folder of macOS is a symbolic link.
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(AppContext.BaseDirectory, $"watch-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string name, string text = "first")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static string WaitForChange(FileChangeWatcher watcher)
    {
        string? path = null;
        Assert.True(SpinWait.SpinUntil(() => watcher.TryGetChanged(out path), Deadline), "No change was reported.");
        return path!;
    }

    /// <summary>Collects reports until <paramref name="expected"/> was seen. Files of a burst can settle in any order.</summary>
    private static List<string> WaitFor(FileChangeWatcher watcher, string expected)
    {
        var paths = new List<string>();
        while (!paths.Contains(expected))
            paths.Add(WaitForChange(watcher));
        return paths;
    }

    [Fact]
    public void ADirectWriteReportsTheFileAndNotItsNeighbors()
    {
        string first = Write("a.bin"), second = Write("b.bin"), other = Write("c.bin");
        using var watcher = new FileChangeWatcher(Settle);
        watcher.WatchFile(first);
        watcher.WatchFile(second);
        Assert.False(watcher.TryGetChanged(out _));

        File.WriteAllText(other, "changed");
        File.WriteAllText(second, "changed");
        Assert.All(WaitFor(watcher, second), path => Assert.Equal(second, path));
        File.WriteAllText(first, "changed");
        Assert.Contains(first, WaitFor(watcher, first));
    }

    [Fact]
    public async Task AtomicReplacementReportsTheTargetOnly()
    {
        var path = Write("model.smasset");
        using var watcher = new FileChangeWatcher(Settle);
        watcher.WatchDirectory(_root);

        await AtomicFile.ReplaceAsync(path, static (stream, token) => stream.WriteAsync("second"u8.ToArray(), token).AsTask(),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.All(WaitFor(watcher, path), reported => Assert.Equal(path, reported));
    }

    [Fact]
    public void ABurstIsReportedAfterItEnds()
    {
        var path = Write("a.bin");
        var settle = TimeSpan.FromSeconds(1);
        using var watcher = new FileChangeWatcher(settle);
        watcher.WatchFile(path);
        for (var i = 0; i < 20; i++)
        {
            File.WriteAllText(path, $"version {i}");
            watcher.NotifyChange(path);
        }

        var end = System.Diagnostics.Stopwatch.GetTimestamp();
        Assert.Equal(path, WaitForChange(watcher));
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(end) > settle * 0.9);
        Assert.False(watcher.TryGetChanged(out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SubfoldersAreOptional(bool includeSubdirectories)
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        string inside = Write(Path.Combine("sub", "a.json")), ignored = Write(Path.Combine("sub", "a.txt")), top = Write("top.json");
        using var watcher = new FileChangeWatcher(Settle);
        watcher.WatchDirectory(_root, "*.json", includeSubdirectories);

        File.WriteAllText(ignored, "changed");
        File.WriteAllText(inside, "changed");
        if (includeSubdirectories)
            Assert.Equal(inside, WaitForChange(watcher));
        File.WriteAllText(top, "changed");
        var reported = WaitFor(watcher, top);
        Assert.DoesNotContain(ignored, reported);
        if (!includeSubdirectories)
            Assert.DoesNotContain(inside, reported);
    }

    [Fact]
    public void AFolderThatArrivesWithFilesReportsThem()
    {
        var outside = Directory.CreateDirectory(_root + "-outside").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "a.json"), "first");
            using var watcher = new FileChangeWatcher(Settle);
            watcher.WatchDirectory(_root, "*.json", includeSubdirectories: true);
            Directory.Move(outside, Path.Combine(_root, "sub"));
            Assert.Equal(Path.Combine(_root, "sub", "a.json"), WaitForChange(watcher));
        }
        finally
        {
            if (Directory.Exists(outside))
                Directory.Delete(outside, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFileCreatedLaterIsReported(bool folderExists)
    {
        var folder = Path.Combine(_root, "later");
        if (folderExists)
            Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "a.bin");
        using var watcher = new FileChangeWatcher(Settle);
        watcher.WatchFile(path);
        Assert.False(watcher.TryGetChanged(out _));

        Directory.CreateDirectory(folder);
        File.WriteAllText(path, "first");
        Assert.Equal(path, WaitForChange(watcher));
        File.WriteAllText(path, "second version");
        Assert.Equal(path, WaitForChange(watcher));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFolderThatAppearsBetweenRegistrationsReportsTheEarlierFile(bool registerFolder)
    {
        var folder = Path.Combine(_root, "later");
        var path = Path.Combine(folder, "a.bin");
        using var watcher = new FileChangeWatcher(Settle);
        watcher.WatchFile(path);
        Directory.CreateDirectory(folder);
        File.WriteAllText(path, "first");
        if (registerFolder)
            watcher.WatchDirectory(folder, "*.json");
        else
            watcher.WatchFile(Path.Combine(folder, "b.bin"));

        Assert.Equal(path, WaitForChange(watcher));
    }

    [Fact]
    public void AnEventWithoutAChangeIsNotReportedOnMacOS()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Only macOS announces writes from before the registration.");
        string same = Write("a.bin"), changed = Write("b.bin");
        using var watcher = new FileChangeWatcher(Settle);
        watcher.WatchFile(same);
        watcher.WatchFile(changed);

        // Raises events like those that macOS delivers late, for a write before the file was registered.
        var written = File.GetLastWriteTimeUtc(same);
        File.WriteAllText(same, "first");
        File.SetLastWriteTimeUtc(same, written);
        File.WriteAllText(changed, "changed");
        Assert.All(WaitFor(watcher, changed), path => Assert.Equal(changed, path));
    }

    [Fact]
    public void LostEventsAreRecoveredFromTheFiles()
    {
        string changed = Write("a.bin"), same = Write("b.bin");
        using var watcher = new FileChangeWatcher(Settle);
        watcher.WatchFile(changed);
        watcher.WatchDirectory(_root);
        WriteWithoutEvent();
        watcher.CheckAll();

        Assert.Equal([changed], WaitFor(watcher, changed));
        Assert.False(watcher.TryGetChanged(out _));
        // It keeps listening.
        File.WriteAllText(same, "changed");
        Assert.Contains(same, WaitFor(watcher, same));

        // The pending event of this write is dropped with the old system watcher at worst, and merged with the check at best.
        void WriteWithoutEvent() => File.WriteAllText(changed, "changed");
    }

    [Fact]
    public void PollingWithoutChangesAllocatesNothing()
    {
        var path = Write("a.bin");
        using var watcher = new FileChangeWatcher();
        watcher.WatchFile(path);
        watcher.WatchDirectory(_root);
        var changes = 0;

        // macOS can still announce the write above during the first rounds.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10_000; i++)
                changes += watcher.TryGetChanged(out _) ? 1 : 0;
            return GC.GetAllocatedBytesForCurrentThread() == before;
        }, Deadline), "Every round of polls allocated.");
        Assert.Equal(0, changes);
    }

    [Fact]
    public void NothingIsReportedAfterDispose()
    {
        var path = Write("a.bin");
        var watcher = new FileChangeWatcher(TimeSpan.Zero);
        watcher.WatchFile(path);
        watcher.NotifyChange(path);
        watcher.Dispose();
        watcher.Dispose();
        Assert.False(watcher.TryGetChanged(out _));
        Assert.Throws<ObjectDisposedException>(() => watcher.WatchFile(path));
    }
}
