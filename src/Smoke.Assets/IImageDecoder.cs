using Smoke.Graphics.Abstractions;

namespace Smoke.Assets;

/// <summary>Decodes encoded imported images into tightly packed RGBA8 textures.</summary>
public interface IImageDecoder
{
    RgbaTextureImage Decode(ImportedImage image, TextureColorSpace? colorSpace = null);

    RgbaTextureImage[] DecodeAll(ReadOnlySpan<ImportedImage> images, TextureColorSpace? colorSpace = null)
    {
        var result = new RgbaTextureImage[images.Length];
        for (var i = 0; i < images.Length; i++)
            result[i] = Decode(images[i], colorSpace ?? images[i].ColorSpace);
        return result;
    }
}
