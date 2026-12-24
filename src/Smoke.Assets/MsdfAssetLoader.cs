using Smoke.Graphics.Abstractions;

namespace Smoke.Assets;

/// <summary>
/// Convenience AOT-safe MSDF font set loader wiring <see cref="PngImageDecoder"/> and
/// <see cref="AssetJsonContext"/> into <see cref="MsdfFontAtlasLoader"/>.
/// </summary>
public static class MsdfAssetLoader
{
    public static MsdfFontAtlasSet LoadFontSet(string? fontsDirectory) =>
        MsdfFontAtlasLoader.LoadFontSet(
            fontsDirectory,
            pngBytes => PngImageDecoder.Decode(pngBytes, "MSDF Atlas", TextureColorSpace.Linear),
            AssetJsonContext.Default.MsdfAtlasJsonDocument);
}
