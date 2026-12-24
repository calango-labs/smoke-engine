using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.World;

/// <summary>Samples a world's heightmap, grass cover and water into the description of a GPU grass field.</summary>
public static class GrassFieldBuilder
{
    public const float DefaultCoverStepMeters = 2f;

    /// <param name="cover">Grass density 0-1 at world X, Z. It is called from several threads.</param>
    public static GrassFieldDescription Build(GrassFieldStyle style, in WorldHeightmapDescriptor heightmap, ushort[] heightSamples,
        Func<float, float, float> cover, WaterDepthGrid water, float coverStep = DefaultCoverStepMeters)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(heightSamples);
        ArgumentNullException.ThrowIfNull(cover);
        ArgumentNullException.ThrowIfNull(water);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(coverStep);
        var map = heightmap;
        var size = (int)MathF.Ceiling(MathF.Max(map.WorldWidthMeters, map.WorldDepthMeters) / coverStep) + 1;
        var samples = new byte[size * size];
        Parallel.For(0, size, row =>
        {
            for (var column = 0; column < size; column++)
            {
                var x = column * coverStep;
                var z = row * coverStep;
                if (x > map.WorldWidthMeters || z > map.WorldDepthMeters || water.DepthAt(x, z, in map, heightSamples) > 0f)
                    continue;
                samples[row * size + column] = (byte)(Math.Clamp(cover(x, z), 0f, 1f) * 255f + 0.5f);
            }
        });
        return new GrassFieldDescription(style, heightSamples, map.SampleWidth, map.SampleHeight,
            new Vector2(map.HorizontalScaleX, map.HorizontalScaleZ), map.MinHeightMeters, map.HeightRangeMeters, samples, size, coverStep);
    }
}
