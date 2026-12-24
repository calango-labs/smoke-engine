using Smoke.Graphics.Abstractions;

namespace Smoke.Characters;

/// <summary>A tagged, independently visible mesh subset in a shared skin and texture index space.</summary>
public readonly record struct SkinnedMeshPart(SkinnedMeshData Mesh, ulong Regions = 0)
{
    public bool IsVisible(ulong hiddenRegions) => (Regions & hiddenRegions) == 0;
}

/// <summary>Collects visible mesh subsets in input order, then assembles them outside pose evaluation.</summary>
public sealed class SkinnedMeshAssembler(int capacity)
{
    private readonly List<SkinnedMeshData> _visible = new(capacity);

    public void Add(in SkinnedMeshPart part, ulong hiddenRegions = 0)
    {
        if (part.IsVisible(hiddenRegions))
            _visible.Add(part.Mesh);
    }

    public SkinnedMeshData Assemble(string name)
    {
        try
        {
            return SkinnedMeshComposition.Combine(_visible, name);
        }
        finally
        {
            _visible.Clear();
        }
    }
}
