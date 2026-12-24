namespace Smoke.Core;

/// <summary>Writes and flushes a temporary sibling file before replacing the destination.</summary>
public static class AtomicFile
{
    public static async Task ReplaceAsync(string path, Func<FileStream, CancellationToken, Task> writeAsync,
        string tempPrefix = ".smoke-", CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(writeAsync);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory ?? ".", $"{tempPrefix}{Guid.NewGuid():N}.tmp");
        var ownsTemporaryFile = false;
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                ownsTemporaryFile = true;
                await writeAsync(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch when (ownsTemporaryFile)
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // Preserve the original write failure if temporary file cleanup also fails.
            }
            throw;
        }
    }
}
