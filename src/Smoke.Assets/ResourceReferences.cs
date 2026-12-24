namespace Smoke.Assets;

/// <summary>Tracks references independently of the caller's resource-retirement policy.</summary>
public struct ResourceReferences
{
    public int Count { get; private set; }

    public void Acquire() => Count++;

    public bool Release()
    {
        if (Count <= 0)
            throw new InvalidOperationException("The resource has no reference to release.");
        return --Count == 0;
    }
}
