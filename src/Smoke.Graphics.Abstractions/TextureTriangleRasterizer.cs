using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Fills RGB channels of an RGBA8 image at covered pixel centers.</summary>
public static class TextureTriangleRasterizer
{
    public static void Fill(Span<byte> pixels, int width, int height, Vector2 a, Vector2 b, Vector2 c, UIColorRgba color, float padding)
    {
        var area = Cross(b - a, c - a);
        if (MathF.Abs(area) < 0.001f)
            return;
        var min = Vector2.Min(a, Vector2.Min(b, c));
        var max = Vector2.Max(a, Vector2.Max(b, c));
        var startX = Math.Max(0, (int)MathF.Floor(min.X));
        var endX = Math.Min(width - 1, (int)MathF.Ceiling(max.X));
        var startY = Math.Max(0, (int)MathF.Floor(min.Y));
        var endY = Math.Min(height - 1, (int)MathF.Ceiling(max.Y));
        var sign = MathF.Sign(area);
        var edgeAB = b - a;
        var edgeBC = c - b;
        var edgeCA = a - c;
        var paddingAB = -padding * edgeAB.Length();
        var paddingBC = -padding * edgeBC.Length();
        var paddingCA = -padding * edgeCA.Length();
        for (var y = startY; y <= endY; y++)
            for (var x = startX; x <= endX; x++)
            {
                var p = new Vector2(x + 0.5f, y + 0.5f);
                if (sign * Cross(edgeAB, p - a) >= paddingAB &&
                    sign * Cross(edgeBC, p - b) >= paddingBC &&
                    sign * Cross(edgeCA, p - c) >= paddingCA)
                {
                    var index = (y * width + x) * 4;
                    pixels[index] = color.R;
                    pixels[index + 1] = color.G;
                    pixels[index + 2] = color.B;
                }
            }
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
}
