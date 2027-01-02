using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.ExceptionServices;

namespace Smoke.Assets;

/// <summary>
/// Native AOT-compatible, BCL-only PNG decoder supporting non-interlaced 8-bit Grayscale, RGB, Palette (PLTE/tRNS),
/// Grayscale+Alpha, and RGBA images with all five PNG scanline filters.
/// </summary>
public sealed class PngImageDecoder : IImageDecoder
{
    public const int MaximumDimension = 4096;
    public const int MaximumStripLength = 16384;
    public const int MaximumDecodedBytes = 128 * 1024 * 1024;
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    public static PngImageDecoder Instance { get; } = new();

    public RgbaTextureImage Decode(ImportedImage image, TextureColorSpace? colorSpace = null)
    {
        if (image.Format != ImportedImageFormat.Png)
            throw new NotSupportedException($"Image '{image.Name}' is a {image.Format}. Convert it to PNG.");
        return Decode(image.Bytes.Span, image.Name, colorSpace ?? image.ColorSpace);
    }

    /// <summary>Decodes every image on the thread pool; the decoder keeps no state between images.</summary>
    public RgbaTextureImage[] DecodeAll(ReadOnlySpan<ImportedImage> images, TextureColorSpace? colorSpace = null)
    {
        var source = images.ToArray();
        var result = new RgbaTextureImage[source.Length];
        if (source.Length < 2)
        {
            for (var i = 0; i < source.Length; i++)
                result[i] = Decode(source[i], colorSpace ?? source[i].ColorSpace);
            return result;
        }
        try
        {
            Parallel.For(0, source.Length, i => result[i] = Decode(source[i], colorSpace ?? source[i].ColorSpace));
        }
        catch (AggregateException exception)
        {
            // Callers tell a corrupt image from an unsupported one by the exception type.
            ExceptionDispatchInfo.Throw(exception.Flatten().InnerExceptions[0]);
        }
        return result;
    }

    /// <summary>Whether the engine can load a texture of this size. Cooks refuse the others.</summary>
    internal static bool IsSupportedSize(int width, int height) =>
        width is > 0 and <= MaximumStripLength && height is > 0 and <= MaximumStripLength &&
        (long)width * height <= (long)MaximumDimension * MaximumDimension;

    internal static NotSupportedException CreateSizeException(string subject, int width, int height) =>
        new($"{subject} has {width} by {height} pixels. Resize it to at most {MaximumDimension} by {MaximumDimension} pixels, or the same area with sides up to {MaximumStripLength}.");

    public static RgbaTextureImage Decode(ReadOnlySpan<byte> pngBytes, string name = "PNG",
        TextureColorSpace colorSpace = TextureColorSpace.Srgb)
    {
        if (pngBytes.Length < 33 || !pngBytes[..8].SequenceEqual(Signature))
            throw new InvalidDataException($"Image '{name}' does not have a valid PNG signature.");

        var width = 0;
        var height = 0;
        byte bitDepth = 0;
        byte colorType = 0;
        byte interlace = 0;
        var hasHeader = false;
        byte[]? palette = null;
        byte[]? paletteAlpha = null;
        using var idat = new MemoryStream();

        var offset = 8;
        while (offset + 12 <= pngBytes.Length)
        {
            var chunkLength = BinaryPrimitives.ReadUInt32BigEndian(pngBytes[offset..]);
            var chunkType = BinaryPrimitives.ReadUInt32BigEndian(pngBytes[(offset + 4)..]);
            offset += 8;
            if (chunkLength > (uint)(pngBytes.Length - offset - 4))
                throw new InvalidDataException($"PNG '{name}' contains a truncated chunk.");
            var data = pngBytes.Slice(offset, (int)chunkLength);
            offset += (int)chunkLength + 4; // skip CRC

            switch (chunkType)
            {
                case 0x49484452u: // IHDR
                    if (hasHeader || data.Length != 13)
                        throw new InvalidDataException($"PNG '{name}' has an invalid IHDR chunk.");
                    width = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data));
                    height = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data[4..]));
                    bitDepth = data[8];
                    colorType = data[9];
                    if (data[10] != 0 || data[11] != 0)
                        throw new NotSupportedException($"PNG '{name}' uses unsupported compression or filter method.");
                    interlace = data[12];
                    // The pixel budget is what bounds memory: a 4096 × 4096 image, or a tall strip of terrain layer tiles
                    // (for example 1024 × 8192) with the same number of pixels.
                    if (!IsSupportedSize(width, height))
                        throw CreateSizeException($"PNG '{name}'", width, height);
                    if (bitDepth != 8)
                        throw new NotSupportedException($"PNG '{name}' uses {bitDepth}-bit channels; only 8-bit PNG is supported.");
                    if (interlace != 0)
                        throw new NotSupportedException($"Interlaced PNG '{name}' is not supported.");
                    hasHeader = true;
                    break;
                case 0x504C5445u: // PLTE
                    if (data.Length == 0 || data.Length % 3 != 0 || data.Length > 256 * 3)
                        throw new InvalidDataException($"PNG '{name}' has an invalid PLTE chunk.");
                    palette = data.ToArray();
                    break;
                case 0x74524E53u: // tRNS
                    paletteAlpha = data.ToArray();
                    break;
                case 0x49444154u: // IDAT
                    idat.Write(data);
                    break;
                case 0x49454E44u: // IEND
                    offset = pngBytes.Length;
                    break;
            }
        }

        if (!hasHeader || idat.Length == 0)
            throw new InvalidDataException($"PNG '{name}' is missing IHDR or IDAT data.");

        var bytesPerPixel = colorType switch
        {
            0 => 1, // Grayscale
            2 => 3, // RGB
            3 => 1, // Indexed palette
            4 => 2, // Grayscale + Alpha
            6 => 4, // RGBA
            _ => throw new NotSupportedException($"PNG '{name}' uses unsupported color type {colorType}.")
        };
        if (colorType == 3 && palette is null)
            throw new InvalidDataException($"Indexed PNG '{name}' is missing a PLTE chunk.");

        var outputBytes = (long)width * height * 4;
        if (outputBytes > MaximumDecodedBytes)
            throw new NotSupportedException($"PNG '{name}' exceeds the {MaximumDecodedBytes / (1024 * 1024)} MiB decoded budget.");

        var stride = checked(width * bytesPerPixel);
        var expectedRaw = checked((stride + 1) * height);
        var raw = GC.AllocateUninitializedArray<byte>(expectedRaw);
        idat.Position = 0;
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true))
        {
            zlib.ReadExactly(raw);
        }

        // Unfilter scanlines in place per PNG specification.
        var previousRow = new byte[stride];
        var currentRow = new byte[stride];
        var rgba = GC.AllocateUninitializedArray<byte>((int)outputBytes);

        for (var y = 0; y < height; y++)
        {
            var srcOffset = y * (stride + 1);
            var filter = raw[srcOffset];
            var scanline = raw.AsSpan(srcOffset + 1, stride);
            UnfilterRow(filter, scanline, previousRow, currentRow, bytesPerPixel, name);

            var dstRow = rgba.AsSpan(y * width * 4, width * 4);
            ExpandRowToRgba(colorType, currentRow, dstRow, width, palette, paletteAlpha);
            (previousRow, currentRow) = (currentRow, previousRow);
        }

        return new RgbaTextureImage(width, height, rgba, colorSpace);
    }

    private static void UnfilterRow(byte filter, ReadOnlySpan<byte> scanline, ReadOnlySpan<byte> previous,
        Span<byte> current, int bpp, string name)
    {
        switch (filter)
        {
            case 0: // None
                scanline.CopyTo(current);
                break;
            case 1: // Sub
                for (var i = 0; i < scanline.Length; i++)
                {
                    var left = i >= bpp ? current[i - bpp] : (byte)0;
                    current[i] = unchecked((byte)(scanline[i] + left));
                }
                break;
            case 2: // Up
                for (var i = 0; i < scanline.Length; i++)
                    current[i] = unchecked((byte)(scanline[i] + previous[i]));
                break;
            case 3: // Average
                for (var i = 0; i < scanline.Length; i++)
                {
                    var left = i >= bpp ? current[i - bpp] : 0;
                    var up = previous[i];
                    current[i] = unchecked((byte)(scanline[i] + ((left + up) >> 1)));
                }
                break;
            case 4: // Paeth
                for (var i = 0; i < scanline.Length; i++)
                {
                    var a = i >= bpp ? current[i - bpp] : 0;
                    var b = previous[i];
                    var c = i >= bpp ? previous[i - bpp] : 0;
                    current[i] = unchecked((byte)(scanline[i] + PaethPredictor(a, b, c)));
                }
                break;
            default:
                throw new InvalidDataException($"PNG '{name}' uses invalid scanline filter {filter}.");
        }
    }

    private static int PaethPredictor(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static void ExpandRowToRgba(byte colorType, ReadOnlySpan<byte> row, Span<byte> dst, int width,
        byte[]? palette, byte[]? paletteAlpha)
    {
        switch (colorType)
        {
            case 6: // RGBA
                row.CopyTo(dst);
                break;
            case 2: // RGB
                for (var x = 0; x < width; x++)
                {
                    var s = x * 3;
                    var d = x * 4;
                    dst[d] = row[s];
                    dst[d + 1] = row[s + 1];
                    dst[d + 2] = row[s + 2];
                    dst[d + 3] = 255;
                }
                break;
            case 0: // Grayscale
                for (var x = 0; x < width; x++)
                {
                    var g = row[x];
                    var d = x * 4;
                    dst[d] = g;
                    dst[d + 1] = g;
                    dst[d + 2] = g;
                    dst[d + 3] = 255;
                }
                break;
            case 4: // Grayscale + Alpha
                for (var x = 0; x < width; x++)
                {
                    var s = x * 2;
                    var g = row[s];
                    var d = x * 4;
                    dst[d] = g;
                    dst[d + 1] = g;
                    dst[d + 2] = g;
                    dst[d + 3] = row[s + 1];
                }
                break;
            case 3: // Palette
                var pal = palette!;
                var palCount = pal.Length / 3;
                for (var x = 0; x < width; x++)
                {
                    var index = row[x];
                    if (index >= palCount)
                        throw new InvalidDataException($"PNG palette index {index} is out of range.");
                    var d = x * 4;
                    dst[d] = pal[index * 3];
                    dst[d + 1] = pal[index * 3 + 1];
                    dst[d + 2] = pal[index * 3 + 2];
                    dst[d + 3] = paletteAlpha is not null && index < paletteAlpha.Length ? paletteAlpha[index] : (byte)255;
                }
                break;
        }
    }
}
