namespace Smoke.Graphics.Abstractions;

/// <summary>
/// A simpler triangle list for a <see cref="SkinnedMeshData"/>, drawn while an instance is small on screen. It reuses the vertices, joint
/// weights and materials of the mesh, so it costs only its indices.
/// </summary>
public sealed class SkinnedMeshLod
{
    private readonly uint[] _indices;
    private readonly MeshPrimitive[] _primitives;

    /// <param name="screenSize">See <see cref="ScreenSize"/>.</param>
    /// <param name="indices">Triangles over the vertices of the full mesh.</param>
    /// <param name="primitives">Ranges of <paramref name="indices"/> and the mesh materials they use.</param>
    public SkinnedMeshLod(float screenSize, ReadOnlySpan<uint> indices, ReadOnlySpan<MeshPrimitive> primitives)
    {
        if (!(screenSize is > 0f and <= 1f))
            throw new ArgumentOutOfRangeException(nameof(screenSize), "The screen size must be above 0 and at most 1.");
        if (primitives.IsEmpty)
            throw new ArgumentException("A level of detail needs at least one primitive.", nameof(primitives));
        foreach (ref readonly var primitive in primitives)
        {
            if (primitive.IndexCount == 0 || primitive.IndexCount % 3 != 0 ||
                (ulong)primitive.FirstIndex + primitive.IndexCount > (ulong)indices.Length)
                throw new ArgumentException("A primitive has an invalid index range.", nameof(primitives));
        }
        ScreenSize = screenSize;
        _indices = indices.ToArray();
        _primitives = primitives.ToArray();
    }

    /// <summary>
    /// The level is used below this size: the diameter of the sphere around the animated bounds, as a fraction of the view height.
    /// That sphere is larger than the visible body, because it holds every pose.
    /// </summary>
    public float ScreenSize { get; }
    public ReadOnlyMemory<uint> Indices => _indices;
    public ReadOnlyMemory<MeshPrimitive> Primitives => _primitives;
}
