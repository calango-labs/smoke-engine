namespace Smoke.UI;

/// <summary>Tracks the key associated with the last successfully submitted UI.</summary>
public struct UIPresentationCache<TKey> where TKey : struct, IEquatable<TKey>
{
    private TKey? _submitted;
    public readonly bool Matches(in TKey key) => _submitted is { } submitted && submitted.Equals(key);
    public void Record(TKey? key) => _submitted = key;
    public void Invalidate() => _submitted = null;
}
