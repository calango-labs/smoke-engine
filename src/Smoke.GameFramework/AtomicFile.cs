namespace Smoke;

/// <summary>Crash-safe atomic file replacement via temporary sibling write, disk flush, and overwrite move.</summary>
public static class AtomicFile
{
    public static Task ReplaceAsync(string path, Func<FileStream, CancellationToken, Task> writeAsync,
        string tempPrefix = ".smoke-", CancellationToken cancellationToken = default) =>
        Core.AtomicFile.ReplaceAsync(path, writeAsync, tempPrefix, cancellationToken);
}
