using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>World-space rain footprint and cloud base rendered above it. The default value disables the cloud.</summary>
public readonly record struct ViewportRainCloud(Vector2 Center, Vector2 Radii, float BaseAltitude, float Intensity)
{
    /// <summary>Maximum number of concurrent convective rain cells packed into sky/scene uniforms.</summary>
    public const int MaxCells = 12;

    /// <summary>Linear brightness of the cell's distant haze under the current daylight.</summary>
    public float HazeLuminance { get; init; } = 0.2f;

    public bool IsActive => Intensity > 0f && Radii.X > 0f && Radii.Y > 0f;

    /// <summary>Packs a rain cell into shader layout <c>(centerX, centerZ, radius, density)</c>.</summary>
    public static Vector4 PackCell(Vector2 center, float radiusMeters, float density)
    {
        var cx = float.IsFinite(center.X) ? center.X : 0f;
        var cz = float.IsFinite(center.Y) ? center.Y : 0f;
        var r = float.IsFinite(radiusMeters) ? MathF.Max(0f, radiusMeters) : 0f;
        var d = float.IsFinite(density) ? Math.Clamp(density, 0f, 1f) : 0f;
        return new Vector4(cx, cz, r, d);
    }

    /// <summary>Copies and clamps valid active rain cells (radius &gt; 0 and density &gt; 0) up to <see cref="MaxCells"/>.</summary>
    public static int CopyClampedCells(ReadOnlySpan<Vector4> source, Span<Vector4> destination)
    {
        var limit = Math.Min(MaxCells, destination.Length);
        var written = 0;
        for (var i = 0; i < source.Length && written < limit; i++)
        {
            var c = source[i];
            if (!float.IsFinite(c.X) || !float.IsFinite(c.Y) || !float.IsFinite(c.Z) || !float.IsFinite(c.W))
                continue;
            if (c.Z <= 0f || c.W <= 0f)
                continue;
            destination[written++] = new Vector4(c.X, c.Y, c.Z, Math.Clamp(c.W, 0f, 1f));
        }
        return written;
    }
}
