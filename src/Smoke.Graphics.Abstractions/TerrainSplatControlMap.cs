namespace Smoke.Graphics.Abstractions;

/// <summary>Writes the ground-layer weights at a world position into <paramref name="weights"/> (one entry per layer).</summary>
public delegate void SplatPainter(float worldX, float worldZ, Span<float> weights);

/// <summary>
/// Rasterizes ground paint into the per-pixel control map of an array terrain splat
/// (<see cref="MeshMaterial.SplatControlTextureIndex"/>). Each texel keeps the two heaviest layers and the share of the
/// second one, so the shader can blend them without ever filtering a layer index.
/// </summary>
public static class TerrainSplatControlMap
{
    /// <summary>Highest layer count a control texel can name: one byte per layer index, as the renderer's shader table allows.</summary>
    public const int MaxLayers = 8;

    /// <summary>
    /// Builds the control map for the square <c>[0, <paramref name="worldSize"/>]</c> in X and Z, sampling
    /// <paramref name="painter"/> at each texel centre. The result is a linear RGBA8 image (R base layer, G overlay layer,
    /// B overlay weight, A opaque).
    /// </summary>
    public static RgbaTextureImage Build(SplatPainter painter, int layerCount, float worldSize, float cellMeters,
        out SplatControlRect rect)
    {
        ArgumentNullException.ThrowIfNull(painter);
        ArgumentOutOfRangeException.ThrowIfLessThan(layerCount, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(layerCount, MaxLayers);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(worldSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellMeters);
        var size = (int)MathF.Ceiling(worldSize / cellMeters);
        var pixels = new byte[checked(size * size * 4)];
        Parallel.For(0, size, () => new float[layerCount], (z, _, weights) =>
        {
            for (var x = 0; x < size; x++)
            {
                Array.Clear(weights);
                painter((x + 0.5f) * cellMeters, (z + 0.5f) * cellMeters, weights);
                Encode(weights, pixels.AsSpan((z * size + x) * 4, 4));
            }
            return weights;
        }, static _ => { });

        rect = new SplatControlRect(0f, 0f, size * cellMeters, size * cellMeters);
        return new RgbaTextureImage(size, size, pixels, TextureColorSpace.Linear);
    }

    /// <summary>
    /// Packs the two heaviest weights into one control texel. A texel with no paint falls back to layer 0 alone, and a
    /// texel with a single painted layer names it as both base and overlay with a zero overlay weight.
    /// </summary>
    public static void Encode(ReadOnlySpan<float> weights, Span<byte> texel)
    {
        if (weights.Length < 2 || weights.Length > MaxLayers)
            throw new ArgumentException($"A control texel names 2 to {MaxLayers} layers.", nameof(weights));
        if (texel.Length < 4)
            throw new ArgumentException("A control texel is four bytes.", nameof(texel));

        var first = 0;
        for (var i = 1; i < weights.Length; i++)
        {
            if (weights[i] > weights[first])
                first = i;
        }
        var second = first == 0 ? 1 : 0;
        for (var i = 0; i < weights.Length; i++)
        {
            if (i != first && weights[i] > weights[second])
                second = i;
        }

        var firstWeight = MathF.Max(weights[first], 0f);
        var secondWeight = MathF.Max(weights[second], 0f);
        var total = firstWeight + secondWeight;
        var overlay = secondWeight > 0f ? secondWeight / total : 0f;
        texel[0] = (byte)(total > 0f ? first : 0);
        texel[1] = (byte)(overlay > 0f ? second : texel[0]);
        texel[2] = (byte)Math.Clamp((int)MathF.Round(overlay * 255f), 0, 255);
        texel[3] = 255;
    }
}
