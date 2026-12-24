namespace Smoke.Core;

/// <summary>Asynchronously loads and retires keyed disposable resources for a changing set of relevant keys.</summary>
/// <remarks>
/// A single logical caller controls relevance and borrows loaded resources until their key is removed or the
/// streamer is disposed. Each load must return a fresh lease. Cancellation is advisory and leases must support
/// disposal on the thread that finishes retiring a load.
/// </remarks>
public sealed class RelevanceStreamer<TKey, TResource> : IAsyncDisposable
    where TKey : notnull
    where TResource : class, IDisposable
{
    private sealed record Request(CancellationTokenSource Cancellation, Task<TResource> Load);

    private readonly Func<TKey, CancellationToken, Task<TResource>> _load;
    private readonly Dictionary<TKey, Request> _current;
    private readonly List<Task> _retired = [];
    private Task? _disposal;

    public RelevanceStreamer(Func<TKey, CancellationToken, Task<TResource>> load, IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(load);
        _load = load;
        _current = new Dictionary<TKey, Request>(comparer);
    }

    /// <summary>Starts newly relevant loads, retries failed loads, and retires irrelevant loads.</summary>
    public void SetRelevant(ReadOnlySpan<TKey> keys)
    {
        ObjectDisposedException.ThrowIf(_disposal is not null, this);
        _retired.RemoveAll(static task => task.IsCompletedSuccessfully);

        foreach (var (key, request) in _current)
        {
            if (Contains(keys, key) && !request.Load.IsFaulted && !request.Load.IsCanceled)
                continue;

            _current.Remove(key);
            _retired.Add(ReleaseAsync(request));
        }

        foreach (var key in keys)
        {
            if (_current.ContainsKey(key))
                continue;

            var cancellation = new CancellationTokenSource();
            _current.Add(key, new Request(cancellation, LoadAsync(key, cancellation.Token)));
        }
    }

    /// <summary>Returns the current load's resource when ready, for use while the key stays relevant.</summary>
    public TResource? GetLoaded(TKey key)
    {
        ObjectDisposedException.ThrowIf(_disposal is not null, this);
        return _current.TryGetValue(key, out var request) && request.Load.IsCompletedSuccessfully
            ? request.Load.Result
            : null;
    }

    /// <summary>Waits for loads and retirements outstanding at the call, and reports current load and cleanup failures.</summary>
    public Task WhenIdleAsync()
    {
        ObjectDisposedException.ThrowIf(_disposal is not null, this);
        _retired.RemoveAll(static task => task.IsCompletedSuccessfully);
        var work = new List<Task>(_current.Count + _retired.Count);
        work.AddRange(_retired);
        foreach (var request in _current.Values)
            work.Add(request.Load);

        return Task.WhenAll(work);
    }

    public ValueTask DisposeAsync()
    {
        if (_disposal is null)
        {
            foreach (var request in _current.Values)
                _retired.Add(ReleaseAsync(request));

            _current.Clear();
            _disposal = Task.WhenAll(_retired);
            _retired.Clear();
        }

        return new ValueTask(_disposal);
    }

    private bool Contains(ReadOnlySpan<TKey> keys, TKey target)
    {
        var comparer = _current.Comparer;
        for (var i = 0; i < keys.Length; i++)
        {
            if (comparer.Equals(keys[i], target))
                return true;
        }
        return false;
    }

    private async Task<TResource> LoadAsync(TKey key, CancellationToken cancellationToken) =>
        await _load(key, cancellationToken).ConfigureAwait(false)
        ?? throw new InvalidOperationException($"The load for key '{key}' returned no resource.");

    private static async Task ReleaseAsync(Request request)
    {
        using var cancellation = request.Cancellation;
        try
        {
            if (!request.Load.IsCompleted)
                await cancellation.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            TResource? resource = null;
            try
            {
                resource = await request.Load.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A retired load cannot affect the current relevance set.
            }

            resource?.Dispose();
        }
    }
}
