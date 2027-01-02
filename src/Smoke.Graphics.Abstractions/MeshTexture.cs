namespace Smoke.Graphics.Abstractions;

public enum TextureAddressMode { Repeat, ClampToEdge, MirroredRepeat }

public enum TextureFilter { Linear, Nearest }

/// <summary>Color space of a sampled texture image (sRGB for color maps, Linear for normal/roughness/metallic/AO data).</summary>
public enum TextureColorSpace { Srgb, Linear }

/// <summary>Pixel or GPU block-compression storage format for cooked texture mip levels.</summary>
public enum TexturePixelFormat : byte
{
    Rgba8 = 0,
    Bc1Rgba = 1,
    Bc3Rgba = 2,
    Bc4R = 3,
    Bc5Rg = 4,
    Bc7Rgba = 5
}

/// <summary>Sampler state for a sampled mesh texture.</summary>
public readonly record struct MeshSampler(TextureAddressMode WrapU, TextureAddressMode WrapV,
    TextureFilter MinFilter, TextureFilter MagFilter);

/// <summary>References an image in the accompanying image collection.</summary>
public readonly record struct MeshTexture(int ImageIndex, MeshSampler Sampler);

/// <summary>Top-down, tightly packed pixel or block-compressed mip-chain image with color space and format metadata.</summary>
public readonly record struct RgbaTextureImage(int Width, int Height, ReadOnlyMemory<byte> Pixels,
    TextureColorSpace ColorSpace = TextureColorSpace.Srgb)
{
    public TexturePixelFormat PixelFormat { get; init; } = TexturePixelFormat.Rgba8;
    public int MipCount { get; init; } = 1;

    /// <summary>
    /// Array layers of the image. A value above 1 is uploaded as a 2D array and sampled with <c>sampler2DArray</c>; all
    /// layers share the width, height, format and mip count. <see cref="Pixels"/> is mip-major: for each mip level, every
    /// layer's mip follows the previous one, so one copy per level covers the whole array.
    /// </summary>
    public int LayerCount { get; init; } = 1;

    /// <summary>
    /// Lets the renderer keep one GPU copy for all the meshes that use this same image and <see cref="Pixels"/> memory. The
    /// pixels must not change afterwards. Images with mips keep a copy per mesh while mip streaming is enabled.
    /// </summary>
    public bool IsShared { get; init; }

    /// <summary>Total byte size of <see cref="Pixels"/> expected for this image's dimensions, mips and layers.</summary>
    public int ExpectedByteSize => checked(GetMipChainByteSize(Width, Height, MipCount, PixelFormat) * LayerCount);

    /// <summary>
    /// Computes the byte offset within <see cref="Pixels"/> where mip level <paramref name="topMip"/> begins.
    /// </summary>
    public int GetMipOffsetBytes(int topMip)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(topMip);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(topMip, MipCount);

        var offset = 0;
        var mipW = Width;
        var mipH = Height;
        for (var level = 0; level < topMip; level++)
        {
            offset = checked(offset + checked(GetMipByteSize(mipW, mipH, PixelFormat) * LayerCount));
            mipW = Math.Max(1, mipW >> 1);
            mipH = Math.Max(1, mipH >> 1);
        }
        return offset;
    }

    /// <summary>
    /// Returns a zero-copy view of this image starting at <paramref name="topMip"/> with reduced dimensions and mip count.
    /// </summary>
    public RgbaTextureImage SliceFromMip(int topMip)
    {
        var offset = GetMipOffsetBytes(topMip);
        var slicedWidth = topMip >= 31 ? 1 : Math.Max(1, Width >> topMip);
        var slicedHeight = topMip >= 31 ? 1 : Math.Max(1, Height >> topMip);
        return new RgbaTextureImage(slicedWidth, slicedHeight, Pixels[offset..], ColorSpace)
        {
            PixelFormat = PixelFormat,
            MipCount = MipCount - topMip,
            LayerCount = LayerCount
        };
    }

    /// <summary>Computes the byte size of one mip level for the given dimensions and pixel/block format.</summary>
    public static int GetMipByteSize(int width, int height, TexturePixelFormat format)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (format == TexturePixelFormat.Rgba8)
            return checked(width * height * 4);
        var blocksX = Math.Max(1, (width + 3) / 4);
        var blocksY = Math.Max(1, (height + 3) / 4);
        var blockBytes = format is TexturePixelFormat.Bc1Rgba or TexturePixelFormat.Bc4R ? 8 : 16;
        return checked(blocksX * blocksY * blockBytes);
    }

    /// <summary>Computes the total byte size of a contiguous mip chain starting at <paramref name="width"/>×<paramref name="height"/>.</summary>
    public static int GetMipChainByteSize(int width, int height, int mipCount, TexturePixelFormat format)
    {
        if (mipCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(mipCount));
        var total = 0;
        var mipW = width;
        var mipH = height;
        for (var level = 0; level < mipCount; level++)
        {
            total = checked(total + GetMipByteSize(mipW, mipH, format));
            mipW = Math.Max(1, mipW >> 1);
            mipH = Math.Max(1, mipH >> 1);
        }
        return total;
    }
}
