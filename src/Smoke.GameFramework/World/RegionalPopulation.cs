namespace Smoke.World;

/// <summary>Tracks group population totals by region and updates both endpoints of a move.</summary>
public sealed class RegionalPopulation(int regionCount)
{
    private readonly int[] _counts = new int[regionCount];

    public int Count => _counts.Length;
    public int this[int region] => _counts[region];

    public void Clear() => Array.Clear(_counts);

    public void Add(int region, int members) => _counts[region] += members;

    public void Move(int source, int destination, int members)
    {
        ref var from = ref _counts[source];
        ref var to = ref _counts[destination];
        from -= members;
        to += members;
    }
}
