namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Picks a render scale (<see cref="IRenderSettings.RenderScale"/>) for an output size. A high-density display has
/// several times the pixels of the logical window: a 1280 x 720 window on a 2x Retina panel is 2560 x 1440, four times
/// the shading work for the same view. The scene is the part whose cost follows the pixel count, so it renders within a
/// pixel budget and is upsampled; overlays and UI keep the output size.
/// </summary>
public static class ViewportRenderScale
{
    /// <summary>1920 x 1080: the default budget, where the scene shades at full HD and smaller outputs render 1:1.</summary>
    public const long DefaultPixelBudget = 1920L * 1080L;

    /// <summary>The scale at which an output of <paramref name="width"/> x <paramref name="height"/> renders at most <paramref name="pixelBudget"/> pixels.</summary>
    public static float ForPixelBudget(uint width, uint height, long pixelBudget = DefaultPixelBudget)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelBudget);
        var pixels = (double)width * height;
        if (pixels <= pixelBudget)
            return 1f;
        return (float)Math.Sqrt(pixelBudget / pixels);
    }
}
