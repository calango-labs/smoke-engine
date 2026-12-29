using Smoke.Assets;
using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;

namespace Smoke.Platform.Tests.VisualTesting;

/// <summary>Row ordering of pixels stored in a <see cref="VisualImageBuffer"/>.</summary>
public enum VisualImageOrientation : byte
{
    TopDown = 0,
    BottomUp = 1
}

/// <summary>
/// Strictly validated, tightly packed RGBA8 image buffer with explicit dimensions, pixel format,
/// color space, and row orientation.
/// </summary>
public sealed class VisualImageBuffer
{
    public int Width { get; }
    public int Height { get; }
    public ReadOnlyMemory<byte> Pixels { get; }
    public TexturePixelFormat PixelFormat { get; }
    public TextureColorSpace ColorSpace { get; }
    public VisualImageOrientation Orientation { get; }

    public VisualImageBuffer(
        int width,
        int height,
        ReadOnlyMemory<byte> pixels,
        TextureColorSpace colorSpace = TextureColorSpace.Srgb,
        VisualImageOrientation orientation = VisualImageOrientation.TopDown,
        TexturePixelFormat pixelFormat = TexturePixelFormat.Rgba8)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Image width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Image height must be positive.");
        if (pixelFormat != TexturePixelFormat.Rgba8)
            throw new ArgumentException($"Only {TexturePixelFormat.Rgba8} is supported for visual comparison (got {pixelFormat}).", nameof(pixelFormat));
        if (!Enum.IsDefined(colorSpace))
            throw new ArgumentOutOfRangeException(nameof(colorSpace), colorSpace, "Invalid texture color space.");
        if (!Enum.IsDefined(orientation))
            throw new ArgumentOutOfRangeException(nameof(orientation), orientation, "Invalid image orientation.");

        var pixelCount = (long)width * height;
        if (pixelCount <= 0 || pixelCount > int.MaxValue / 4L)
            throw new OverflowException($"RGBA8 buffer size for {width}x{height} overflows Int32 byte length.");

        var expectedBytes = (int)(pixelCount * 4L);
        if (pixels.Length != expectedBytes)
            throw new ArgumentException($"Expected exactly {expectedBytes} RGBA8 bytes for {width}x{height}, got {pixels.Length}.", nameof(pixels));

        Width = width;
        Height = height;
        Pixels = pixels;
        PixelFormat = pixelFormat;
        ColorSpace = colorSpace;
        Orientation = orientation;
    }

    public static VisualImageBuffer FromRgbaTextureImage(
        in RgbaTextureImage image,
        VisualImageOrientation orientation = VisualImageOrientation.TopDown)
    {
        if (image.MipCount != 1)
            throw new ArgumentException($"Expected single-mip image (got MipCount={image.MipCount}).", nameof(image));
        if (image.LayerCount != 1)
            throw new ArgumentException($"Expected single-layer image (got LayerCount={image.LayerCount}).", nameof(image));

        return new VisualImageBuffer(
            image.Width,
            image.Height,
            image.Pixels,
            image.ColorSpace,
            orientation,
            image.PixelFormat);
    }

    /// <summary>Returns a new buffer with scanlines reversed vertically and the matching orientation flag.</summary>
    public VisualImageBuffer FlipVertical()
    {
        var source = Pixels.Span;
        var rowBytes = checked(Width * 4);
        var flipped = new byte[source.Length];
        for (var y = 0; y < Height; y++)
        {
            var srcRow = source.Slice(y * rowBytes, rowBytes);
            var dstRow = flipped.AsSpan((Height - 1 - y) * rowBytes, rowBytes);
            srcRow.CopyTo(dstRow);
        }

        var nextOrientation = Orientation == VisualImageOrientation.TopDown
            ? VisualImageOrientation.BottomUp
            : VisualImageOrientation.TopDown;
        return new VisualImageBuffer(Width, Height, flipped, ColorSpace, nextOrientation, PixelFormat);
    }

    /// <summary>Returns a new buffer with the red and blue channels swapped on every pixel.</summary>
    public VisualImageBuffer SwapRedBlue()
    {
        var swapped = Pixels.ToArray();
        for (var offset = 0; offset < swapped.Length; offset += 4)
            (swapped[offset], swapped[offset + 2]) = (swapped[offset + 2], swapped[offset]);

        return new VisualImageBuffer(Width, Height, swapped, ColorSpace, Orientation, PixelFormat);
    }
}

/// <summary>
/// Portable, BCL-only PNG codec reusing <see cref="PngImageWriter"/> and <see cref="PngImageDecoder"/>
/// with strict structural, CRC-32, IEND, and trailing-byte validation.
/// </summary>
public static class VisualPngCodec
{
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] CrcTable = InitializeCrcTable();

    private static uint[] InitializeCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    public static VisualImageBuffer Decode(
        ReadOnlySpan<byte> pngBytes,
        string name = "PNG",
        TextureColorSpace colorSpace = TextureColorSpace.Srgb)
    {
        ValidateStructure(pngBytes, name);
        var decoded = PngImageDecoder.Decode(pngBytes, name, colorSpace);
        return VisualImageBuffer.FromRgbaTextureImage(in decoded, VisualImageOrientation.TopDown);
    }

    public static VisualImageBuffer LoadFromFile(string filePath, TextureColorSpace colorSpace = TextureColorSpace.Srgb)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var bytes = File.ReadAllBytes(filePath);
        return Decode(bytes, Path.GetFileName(filePath), colorSpace);
    }

    public static byte[] Encode(VisualImageBuffer image)
    {
        ArgumentNullException.ThrowIfNull(image);
        EnsureTopDown(image);
        return PngImageWriter.Encode(image.Pixels.Span, image.Width, image.Height);
    }

    public static void SaveToFileAtomic(string filePath, VisualImageBuffer image)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(image);
        EnsureTopDown(image);

        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = $"{fullPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                PngImageWriter.Write(stream, image.Pixels.Span, image.Width, image.Height);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    internal static void ValidateStructure(ReadOnlySpan<byte> pngBytes, string name)
    {
        if (pngBytes.Length < 33 || !pngBytes[..8].SequenceEqual(PngSignature))
            throw new InvalidDataException($"Image '{name}' does not have a valid PNG signature.");

        var offset = 8;
        var chunkIndex = 0;
        var hasHeader = false;
        var hasIdat = false;
        var hasIend = false;

        while (offset + 12 <= pngBytes.Length)
        {
            var chunkLength = BinaryPrimitives.ReadUInt32BigEndian(pngBytes[offset..]);
            var chunkType = BinaryPrimitives.ReadUInt32BigEndian(pngBytes[(offset + 4)..]);
            var remainingAfterHeader = (ulong)(pngBytes.Length - offset - 12);
            if (chunkLength > remainingAfterHeader)
                throw new InvalidDataException($"PNG '{name}' contains a truncated chunk at offset {offset}.");

            var typeAndDataLength = checked(4 + (int)chunkLength);
            var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(pngBytes[(offset + 8 + (int)chunkLength)..]);
            var actualCrc = ComputeCrc(pngBytes.Slice(offset + 4, typeAndDataLength));
            if (actualCrc != expectedCrc)
                throw new InvalidDataException($"PNG '{name}' has a CRC-32 mismatch in chunk index {chunkIndex} (expected 0x{expectedCrc:X8}, got 0x{actualCrc:X8}).");

            var data = pngBytes.Slice(offset + 8, (int)chunkLength);
            offset += 12 + (int)chunkLength;

            if (chunkIndex == 0 && chunkType != 0x49484452u)
                throw new InvalidDataException($"PNG '{name}' must start with an IHDR chunk.");

            switch (chunkType)
            {
                case 0x49484452u: // IHDR
                    if (hasHeader || data.Length != 13)
                        throw new InvalidDataException($"PNG '{name}' has an invalid or duplicate IHDR chunk.");
                    var width = BinaryPrimitives.ReadUInt32BigEndian(data);
                    var height = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
                    if (width == 0 || height == 0 || (ulong)width * height > int.MaxValue / 4UL)
                        throw new InvalidDataException($"PNG '{name}' has invalid or overflowing dimensions {width}x{height}.");
                    hasHeader = true;
                    break;
                case 0x49444154u: // IDAT
                    if (data.Length > 0)
                        hasIdat = true;
                    break;
                case 0x49454E44u: // IEND
                    if (data.Length != 0)
                        throw new InvalidDataException($"PNG '{name}' has a non-empty IEND chunk.");
                    hasIend = true;
                    if (offset != pngBytes.Length)
                        throw new InvalidDataException($"PNG '{name}' contains {pngBytes.Length - offset} trailing byte(s) after IEND.");
                    break;
            }

            chunkIndex++;
            if (hasIend)
                break;
        }

        if (!hasHeader || !hasIdat || !hasIend)
            throw new InvalidDataException($"PNG '{name}' is incomplete (IHDR={hasHeader}, IDAT={hasIdat}, IEND={hasIend}).");
    }

    private static void EnsureTopDown(VisualImageBuffer image)
    {
        if (image.Orientation != VisualImageOrientation.TopDown)
            throw new ArgumentException($"PNG encoding requires {VisualImageOrientation.TopDown} orientation (got {image.Orientation}).", nameof(image));
    }

    private static uint ComputeCrc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
