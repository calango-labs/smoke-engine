using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Enumeration;

namespace Smoke.Core;

/// <summary>
/// Reports which files changed, once their writes have settled. Polling allocates nothing while no file changes.
/// </summary>
/// <remarks>
/// A file counts as changed when it is written, created or replaced by a rename, also if its folder appears later. Deleted files are
/// not reported. Register files and poll from one thread at a time. Only <see cref="NotifyChange"/> can be called from any thread.
/// </remarks>
public sealed class FileChangeWatcher : IDisposable
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    private static readonly TimeSpan RestoreInterval = TimeSpan.FromSeconds(1);

    private readonly record struct Stamp(long Length, DateTime Written);
    private readonly record struct FileEvent(Folder? Folder, string Path, long Time);

    /// <summary>A file that waits for its writes to settle. Unless it is known to have changed, its stamp decides.</summary>
    private readonly record struct Pending(long Time, bool IsChanged);

    private sealed class Folder(string path)
    {
        public string Path { get; } = path;
        public HashSet<string> Files { get; } = new(PathComparer);
        public List<(string Filter, bool Recursive)> Patterns { get; } = [];
        public FileSystemWatcher? Watcher { get; set; }
        /// <summary>Set from a worker thread when the system dropped events or the folder went away.</summary>
        public volatile bool IsLost;

        public bool IsRecursive => Patterns.Exists(static pattern => pattern.Recursive);

        public bool Includes(string file)
        {
            if (Files.Contains(file))
                return true;
            bool isChild = PathComparer.Equals(System.IO.Path.GetDirectoryName(file), Path);
            foreach (var (filter, recursive) in Patterns)
            {
                if ((isChild || recursive) && FileSystemName.MatchesSimpleExpression(filter, System.IO.Path.GetFileName(file.AsSpan())))
                    return true;
            }
            return false;
        }
    }

    private readonly TimeSpan _settleTime;
    private readonly Dictionary<string, Folder> _folders = new(PathComparer);
    private readonly Dictionary<string, Stamp> _stamps = new(PathComparer);
    private readonly Dictionary<string, Pending> _pending = new(PathComparer);
    private readonly ConcurrentQueue<FileEvent> _events = new();
    private long _lastRestore;
    private bool _hasWork;
    private bool _disposed;

    /// <summary>Creates a watcher without files.</summary>
    /// <param name="settleTime">How long a file must stay unchanged before it is reported. 150 milliseconds when omitted.</param>
    public FileChangeWatcher(TimeSpan? settleTime = null)
    {
        _settleTime = settleTime ?? TimeSpan.FromMilliseconds(150);
        ArgumentOutOfRangeException.ThrowIfLessThan(_settleTime, TimeSpan.Zero, nameof(settleTime));
    }

    /// <summary>Watches one file, which does not have to exist yet.</summary>
    public void WatchFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var folder = GetFolder(Path.GetDirectoryName(fullPath) ??
            throw new ArgumentException($"'{path}' is not a file path.", nameof(path)));
        if (folder.Files.Contains(fullPath))
            return;
        // Listening starts before the stamp is read, so no change falls between them.
        bool isListening = EnsureListening(folder);
        folder.Files.Add(fullPath);
        if (isListening)
            _stamps.TryAdd(fullPath, ReadStamp(fullPath));
    }

    /// <summary>Watches the files of a folder, which does not have to exist yet.</summary>
    /// <param name="path">The folder.</param>
    /// <param name="filter">A file name with <c>*</c> and <c>?</c> wildcards.</param>
    /// <param name="includeSubdirectories">Whether files in folders below it count too.</param>
    public void WatchDirectory(string path, string filter = "*", bool includeSubdirectories = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(filter);
        var folder = GetFolder(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        bool isListening = EnsureListening(folder);
        folder.Patterns.Add((filter, includeSubdirectories));
        if (!isListening)
            return;
        folder.Watcher!.IncludeSubdirectories = folder.IsRecursive;
        Scan(folder, folder.Path, report: false);
    }

    /// <summary>Reports <paramref name="path"/> as changed after the settle time. Any thread can call it.</summary>
    public void NotifyChange(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Enqueue(new(null, Path.GetFullPath(path), Stopwatch.GetTimestamp()));
    }

    /// <summary>Gets the full path of one file that changed and settled. Call it again until it returns false.</summary>
    public bool TryGetChanged([NotNullWhen(true)] out string? path)
    {
        path = null;
        if (_disposed || !Volatile.Read(ref _hasWork))
            return false;

        // Cleared first: an event that arrives from here on sets it again.
        Volatile.Write(ref _hasWork, false);
        bool isComplete = RestoreFolders();
        while (_events.TryDequeue(out var change))
            Record(in change);
        while (path is null && TakeSettled(out var settled, out bool isChanged))
        {
            var stamp = ReadStamp(settled);
            isChanged |= !_stamps.TryGetValue(settled, out var known) || known != stamp;
            _stamps[settled] = stamp;
            // Temporary files are gone by the time they settle.
            if (isChanged && stamp != default)
                path = settled;
        }
        if (!isComplete || _pending.Count > 0)
            Volatile.Write(ref _hasWork, true);
        return path is not null;
    }

    /// <summary>Stops watching. Nothing is reported afterwards.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var folder in _folders.Values)
            folder.Watcher?.Dispose();
        _folders.Clear();
        _pending.Clear();
        _events.Clear();
    }

    /// <summary>Compares every watched file with its last known state, as after the system drops events.</summary>
    internal void CheckAll()
    {
        foreach (var folder in _folders.Values)
            folder.IsLost = true;
        Volatile.Write(ref _hasWork, true);
    }

    private Folder GetFolder(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_folders.TryGetValue(path, out var folder))
            _folders.Add(path, folder = new Folder(path));
        return folder;
    }

    private void Enqueue(in FileEvent change)
    {
        _events.Enqueue(change);
        Volatile.Write(ref _hasWork, true);
    }

    /// <summary>
    /// Listens to a folder before something is registered in it. If the folder appeared since an earlier registration, the files
    /// of that one are reported.
    /// </summary>
    private bool EnsureListening(Folder folder)
    {
        if (folder.Watcher is not null)
            return true;
        if (!Listen(folder))
            return false;
        Scan(folder, folder.Path, report: true);
        return true;
    }

    private bool Listen(Folder folder)
    {
        folder.Watcher?.Dispose();
        folder.Watcher = null;
        folder.IsLost = false;
        FileSystemWatcher? watcher = null;
        try
        {
            if (Directory.Exists(folder.Path))
            {
                watcher = new FileSystemWatcher(folder.Path)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName |
                        NotifyFilters.CreationTime | NotifyFilters.Size,
                    IncludeSubdirectories = folder.IsRecursive,
                    InternalBufferSize = 64 * 1024
                };
                FileSystemEventHandler onChange = (_, e) => Enqueue(new(folder, e.FullPath, Stopwatch.GetTimestamp()));
                watcher.Changed += onChange;
                watcher.Created += onChange;
                watcher.Renamed += (_, e) => Enqueue(new(folder, e.FullPath, Stopwatch.GetTimestamp()));
                watcher.Error += (_, _) =>
                {
                    folder.IsLost = true;
                    Volatile.Write(ref _hasWork, true);
                };
                watcher.EnableRaisingEvents = true;
                folder.Watcher = watcher;
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // The folder went away in between.
            watcher?.Dispose();
        }
        Volatile.Write(ref _hasWork, true);
        return false;
    }

    /// <summary>Listens again to folders that appeared or lost events. Returns whether every folder is being watched.</summary>
    private bool RestoreFolders()
    {
        bool isComplete = true;
        bool isDue = Stopwatch.GetElapsedTime(_lastRestore) >= RestoreInterval;
        foreach (var folder in _folders.Values)
        {
            if (folder.Watcher is not null && !folder.IsLost)
                continue;
            if (folder.Watcher is null && !isDue)
            {
                isComplete = false;
                continue;
            }
            _lastRestore = Stopwatch.GetTimestamp();
            if (Listen(folder))
                Scan(folder, folder.Path, report: true);
            else
                isComplete = false;
        }
        return isComplete;
    }

    private void SetPending(string file, long time, bool isChanged)
    {
        isChanged |= _pending.TryGetValue(file, out var pending) && pending.IsChanged;
        _pending[file] = new(time, isChanged);
    }

    private void Record(in FileEvent change)
    {
        if (change.Folder is not { } folder)
        {
            SetPending(change.Path, change.Time, isChanged: true);
            return;
        }
        // A folder can arrive with its files, which then raise no events of their own.
        if (folder.IsRecursive && Directory.Exists(change.Path))
            Scan(folder, change.Path, report: true);
        else if (folder.Includes(change.Path))
        {
            // macOS can announce a write from before the file was registered. Elsewhere events are always new, and two quick writes of
            // the same size can have equal stamps.
            SetPending(folder.Files.TryGetValue(change.Path, out var registered) ? registered : change.Path, change.Time,
                isChanged: !OperatingSystem.IsMacOS());
        }
    }

    /// <summary>Reads the state of the watched files below <paramref name="root"/> and optionally reports those that differ.</summary>
    private void Scan(Folder folder, string root, bool report)
    {
        foreach (var file in folder.Files)
            Check(file);
        try
        {
            bool isRoot = PathComparer.Equals(root, folder.Path);
            foreach (var (filter, recursive) in folder.Patterns)
            {
                if (!isRoot && !recursive)
                    continue;
                var options = new EnumerationOptions { RecurseSubdirectories = recursive, AttributesToSkip = 0 };
                foreach (var file in Directory.EnumerateFiles(root, filter, options))
                    Check(file);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            folder.IsLost = true;
            Volatile.Write(ref _hasWork, true);
        }

        void Check(string file)
        {
            var stamp = ReadStamp(file);
            if (!report)
                _stamps.TryAdd(file, stamp);
            else if (stamp != default && (!_stamps.TryGetValue(file, out var known) || known != stamp))
                SetPending(file, Stopwatch.GetTimestamp(), isChanged: true);
        }
    }

    private bool TakeSettled([NotNullWhen(true)] out string? path, out bool isChanged)
    {
        foreach (var (file, pending) in _pending)
        {
            if (Stopwatch.GetElapsedTime(pending.Time) < _settleTime)
                continue;
            _pending.Remove(file);
            path = file;
            isChanged = pending.IsChanged;
            return true;
        }
        path = null;
        isChanged = false;
        return false;
    }

    private static Stamp ReadStamp(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? new(file.Length, file.LastWriteTimeUtc) : default;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }
}
