using Smoke.Graphics.Abstractions;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>
/// AOT-friendly cooked binary texture asset (.smkt) holding pre-decoded RGBA8 pixels and optional pre-generated mip levels.
/// Eliminates runtime PNG/JPEG CPU decoding when loading cooked outdoor assets.
/// Format v2 compresses the mip payload with .NET 11 native Zstandard (<see cref="ZstandardEncoder"/> / <see cref="ZstandardDecoder"/>);
/// v1 raw payloads remain supported on read.
/// </summary>
public sealed partial class CookedTexture
{
    public const uint Magic = 0x544B4D53u; // "SMKT"
    public const ushort UncompressedVersion = 1;
    public const ushort CurrentVersion = 2;
    private const int HeaderSize = 20;

    private readonly byte[] _data;
    private readonly int[] _mipOffsets;
    private readonly int[] _mipSizes;

    private CookedTexture(int width, int height, TextureColorSpace colorSpace, TexturePixelFormat format,
        int mipCount, byte[] data, int[] mipOffsets, int[] mipSizes)
    {
        Width = width;
        Height = height;
        ColorSpace = colorSpace;
        Format = format;
        MipCount = mipCount;
        _data = data;
        _mipOffsets = mipOffsets;
        _mipSizes = mipSizes;
    }

    public int Width { get; }
    public int Height { get; }
    public TextureColorSpace ColorSpace { get; }
    public TexturePixelFormat Format { get; }
    public int MipCount { get; }
    public int TotalPayloadBytes => _data.Length;

    public ReadOnlyMemory<byte> GetMipPixels(int mipLevel)
    {
        if ((uint)mipLevel >= (uint)MipCount)
            throw new ArgumentOutOfRangeException(nameof(mipLevel));
        return _data.AsMemory(_mipOffsets[mipLevel], _mipSizes[mipLevel]);
    }

    public RgbaTextureImage ToBaseImage()
    {
        if (Format == TexturePixelFormat.Rgba8)
            return new(Width, Height, GetMipPixels(0), ColorSpace);
        if (Format == TexturePixelFormat.Bc1Rgba)
            return new(Width, Height, DecompressBc1(GetMipPixels(0).Span, Width, Height), ColorSpace);
        if (Format == TexturePixelFormat.Bc4R)
            return new(Width, Height, DecompressBc4(GetMipPixels(0).Span, Width, Height), ColorSpace);
        if (Format == TexturePixelFormat.Bc5Rg)
            return new(Width, Height, DecompressBc5(GetMipPixels(0).Span, Width, Height), ColorSpace);
        if (Format == TexturePixelFormat.Bc7Rgba)
            return new(Width, Height, DecompressBc7(GetMipPixels(0).Span, Width, Height), ColorSpace);
        throw new NotSupportedException($"CPU decompression is not implemented for {Format}; upload compressed blocks directly to GPU.");
    }

    /// <summary>Exposes the cooked mip chain and block format directly for GPU texture upload without CPU decompression.</summary>
    public RgbaTextureImage ToGpuImage() => new(Width, Height, _data, ColorSpace)
    {
        PixelFormat = Format,
        MipCount = MipCount
    };

    /// <summary>Wraps an already-cooked single-layer GPU image (with its mip chain and block format) for serialization without re-compressing.</summary>
    public static CookedTexture FromGpuImage(in RgbaTextureImage image)
    {
        if (image.LayerCount != 1)
            throw new ArgumentException("CookedTexture only stores single-layer images.", nameof(image));
        if (image.Width <= 0 || image.Height <= 0 || image.MipCount <= 0 || image.MipCount > 16)
            throw new ArgumentException("Invalid GPU image dimensions or mip count.", nameof(image));
        if (!PngImageDecoder.IsSupportedSize(image.Width, image.Height))
            throw PngImageDecoder.CreateSizeException("The texture", image.Width, image.Height);

        var offsets = new int[image.MipCount];
        var sizes = new int[image.MipCount];
        var totalBytes = 0;
        var mipW = image.Width;
        var mipH = image.Height;
        for (var level = 0; level < image.MipCount; level++)
        {
            offsets[level] = totalBytes;
            sizes[level] = GetMipByteSize(mipW, mipH, image.PixelFormat);
            totalBytes = checked(totalBytes + sizes[level]);
            mipW = Math.Max(1, mipW >> 1);
            mipH = Math.Max(1, mipH >> 1);
        }

        if (image.Pixels.Length != totalBytes)
            throw new ArgumentException($"Expected {totalBytes} bytes for {image.Width}x{image.Height} {image.PixelFormat} ({image.MipCount} mips), got {image.Pixels.Length}.", nameof(image));

        var data = image.Pixels.ToArray();
        return new CookedTexture(image.Width, image.Height, image.ColorSpace, image.PixelFormat, image.MipCount, data, offsets, sizes);
    }

    /// <summary>Computes the byte size of one mip level for the given dimensions and pixel/block format.</summary>
    public static int GetMipByteSize(int width, int height, TexturePixelFormat format) =>
        RgbaTextureImage.GetMipByteSize(width, height, format);

    /// <summary>Cooks an RGBA8 image into a contiguous mip-chain texture (RGBA8, 4:1 BC1, 2:1 BC4, or 4:1 BC5RG).</summary>
    /// <param name="alphaCoverageCutoff">
    /// Alpha-test cutoff of the material that samples this image. When set, each mip's alpha is rescaled so the
    /// fraction of texels passing the cutoff matches the full-resolution image. Averaged alpha otherwise thins out
    /// in smaller mips and cut-out foliage or fences dissolve into sparse fragments at a distance.
    /// </param>
    public static CookedTexture CookFromRgba(RgbaTextureImage source, bool generateMipmaps = true,
        TexturePixelFormat format = TexturePixelFormat.Rgba8, float? alphaCoverageCutoff = null)
    {
        if (source.Width <= 0 || source.Height <= 0 || source.Pixels.Length != (long)source.Width * source.Height * 4)
            throw new ArgumentException("Source image must contain tightly packed RGBA8 pixels.", nameof(source));
        if (!PngImageDecoder.IsSupportedSize(source.Width, source.Height))
            throw PngImageDecoder.CreateSizeException("The texture", source.Width, source.Height);
        if (format is not (TexturePixelFormat.Rgba8 or TexturePixelFormat.Bc1Rgba or TexturePixelFormat.Bc3Rgba or TexturePixelFormat.Bc4R or TexturePixelFormat.Bc5Rg or TexturePixelFormat.Bc7Rgba))
            throw new NotSupportedException($"Built-in CPU cooking supports Rgba8, Bc1Rgba, Bc3Rgba, Bc4R, Bc5Rg, and Bc7Rgba; got {format}.");

        var mipCount = generateMipmaps
            ? 1 + BitOperations.Log2((uint)Math.Max(source.Width, source.Height))
            : 1;
        var rgbaOffsets = new int[mipCount];
        var rgbaSizes = new int[mipCount];
        var totalRgbaBytes = 0;
        var mipW = source.Width;
        var mipH = source.Height;
        for (var level = 0; level < mipCount; level++)
        {
            rgbaOffsets[level] = totalRgbaBytes;
            rgbaSizes[level] = checked(mipW * mipH * 4);
            totalRgbaBytes = checked(totalRgbaBytes + rgbaSizes[level]);
            mipW = Math.Max(1, mipW >> 1);
            mipH = Math.Max(1, mipH >> 1);
        }

        // Colour textures are stored sRGB-encoded, so their mips are averaged in linear light like the GPU's sRGB blit.
        // Block formats that are always linear (BC4, BC5) and linear-flagged sources keep plain byte averaging.
        var filterInLinearLight = source.ColorSpace == TextureColorSpace.Srgb &&
            format is TexturePixelFormat.Rgba8 or TexturePixelFormat.Bc1Rgba or TexturePixelFormat.Bc3Rgba or TexturePixelFormat.Bc7Rgba;
        var rgbaData = GC.AllocateUninitializedArray<byte>(totalRgbaBytes);
        source.Pixels.Span.CopyTo(rgbaData.AsSpan(0, rgbaSizes[0]));

        mipW = source.Width;
        mipH = source.Height;
        for (var level = 1; level < mipCount; level++)
        {
            var nextW = Math.Max(1, mipW >> 1);
            var nextH = Math.Max(1, mipH >> 1);
            DownsampleBox2x2(
                rgbaData.AsSpan(rgbaOffsets[level - 1], rgbaSizes[level - 1]), mipW, mipH,
                rgbaData.AsSpan(rgbaOffsets[level], rgbaSizes[level]), nextW, nextH, filterInLinearLight);
            mipW = nextW;
            mipH = nextH;
        }

        if (alphaCoverageCutoff is float cutoff && mipCount > 1)
            PreserveAlphaCoverage(rgbaData, rgbaOffsets, rgbaSizes, cutoff);

        if (format == TexturePixelFormat.Rgba8)
            return new CookedTexture(source.Width, source.Height, source.ColorSpace, format, mipCount, rgbaData, rgbaOffsets, rgbaSizes);

        var bcOffsets = new int[mipCount];
        var bcSizes = new int[mipCount];
        var totalBcBytes = 0;
        mipW = source.Width;
        mipH = source.Height;
        for (var level = 0; level < mipCount; level++)
        {
            bcOffsets[level] = totalBcBytes;
            bcSizes[level] = GetMipByteSize(mipW, mipH, format);
            totalBcBytes = checked(totalBcBytes + bcSizes[level]);
            mipW = Math.Max(1, mipW >> 1);
            mipH = Math.Max(1, mipH >> 1);
        }

        var bcData = GC.AllocateUninitializedArray<byte>(totalBcBytes);
        mipW = source.Width;
        mipH = source.Height;
        for (var level = 0; level < mipCount; level++)
        {
            var srcMip = rgbaData.AsSpan(rgbaOffsets[level], rgbaSizes[level]);
            var dstMip = bcData.AsSpan(bcOffsets[level], bcSizes[level]);
            switch (format)
            {
                case TexturePixelFormat.Bc1Rgba:
                    CompressBc1(srcMip, mipW, mipH, dstMip);
                    break;
                case TexturePixelFormat.Bc3Rgba:
                    CompressBc3(srcMip, mipW, mipH, dstMip);
                    break;
                case TexturePixelFormat.Bc4R:
                    CompressBc4(srcMip, mipW, mipH, dstMip);
                    break;
                case TexturePixelFormat.Bc5Rg:
                    CompressBc5(srcMip, mipW, mipH, dstMip);
                    break;
                case TexturePixelFormat.Bc7Rgba:
                    CompressBc7(srcMip, mipW, mipH, dstMip);
                    break;
            }
            mipW = Math.Max(1, mipW >> 1);
            mipH = Math.Max(1, mipH >> 1);
        }

        return new CookedTexture(source.Width, source.Height, source.ColorSpace, format, mipCount, bcData, bcOffsets, bcSizes);
    }

    public void Write(Stream destination, bool compress = true)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Span<byte> header = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header[0..], Magic);
        var flags = (ushort)((ushort)ColorSpace | ((ushort)Format << 8));
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], flags);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], Width);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], Height);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], MipCount);

        if (compress && _data.Length > 0)
        {
            var maxLength = checked((int)ZstandardEncoder.GetMaxCompressedLength(_data.Length));
            var rented = ArrayPool<byte>.Shared.Rent(maxLength);
            try
            {
                if (ZstandardEncoder.TryCompress(_data, rented, out var bytesWritten) && bytesWritten < _data.Length)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(header[4..], CurrentVersion);
                    destination.Write(header);
                    destination.Write(rented.AsSpan(0, bytesWritten));
                    return;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], UncompressedVersion);
        destination.Write(header);
        destination.Write(_data);
    }

    public static CookedTexture Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize)
            throw new InvalidDataException("Cooked texture is too small to contain a header.");
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[0..]) != Magic)
            throw new InvalidDataException("Invalid cooked texture magic header.");
        var version = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
        if (version is not (UncompressedVersion or CurrentVersion))
            throw new NotSupportedException($"Unsupported cooked texture version {version}.");
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]);
        var colorSpace = (TextureColorSpace)(flags & 0xFF);
        var format = (TexturePixelFormat)(flags >> 8);
        if (!Enum.IsDefined(colorSpace) || !Enum.IsDefined(format))
            throw new InvalidDataException("Invalid cooked texture color space or pixel format.");
        var width = BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(bytes[12..]);
        var mipCount = BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]);
        if (!PngImageDecoder.IsSupportedSize(width, height) || mipCount is <= 0 or > 16)
            throw new InvalidDataException("Cooked texture dimensions or mip count are invalid.");

        var offsets = new int[mipCount];
        var sizes = new int[mipCount];
        var totalBytes = 0;
        var mipW = width;
        var mipH = height;
        for (var level = 0; level < mipCount; level++)
        {
            offsets[level] = totalBytes;
            sizes[level] = GetMipByteSize(mipW, mipH, format);
            totalBytes = checked(totalBytes + sizes[level]);
            mipW = Math.Max(1, mipW >> 1);
            mipH = Math.Max(1, mipH >> 1);
        }

        byte[] data;
        var payload = bytes[HeaderSize..];
        if (version == UncompressedVersion)
        {
            if (payload.Length != totalBytes)
                throw new InvalidDataException("Cooked texture payload size does not match header dimensions.");
            data = payload.ToArray();
        }
        else
        {
            data = GC.AllocateUninitializedArray<byte>(totalBytes);
            if (!ZstandardDecoder.TryDecompress(payload, data, out var bytesWritten) || bytesWritten != totalBytes)
                throw new InvalidDataException("Cooked texture Zstandard payload is corrupt or does not match header dimensions.");
        }

        return new CookedTexture(width, height, colorSpace, format, mipCount, data, offsets, sizes);
    }

    private static void CompressBc1(ReadOnlySpan<byte> rgba, int width, int height, Span<byte> dst)
    {
        var blocksX = Math.Max(1, (width + 3) / 4);
        var blocksY = Math.Max(1, (height + 3) / 4);
        var blockOffset = 0;
        Span<byte> blockColors = stackalloc byte[16 * 3];
        for (var by = 0; by < blocksY; by++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                byte minR = 255, minG = 255, minB = 255;
                byte maxR = 0, maxG = 0, maxB = 0;
                var minLuma = int.MaxValue;
                var maxLuma = int.MinValue;
                for (var py = 0; py < 4; py++)
                {
                    var y = Math.Min(by * 4 + py, height - 1);
                    for (var px = 0; px < 4; px++)
                    {
                        var x = Math.Min(bx * 4 + px, width - 1);
                        var src = (y * width + x) * 4;
                        var r = rgba[src];
                        var g = rgba[src + 1];
                        var b = rgba[src + 2];
                        var idx = (py * 4 + px) * 3;
                        blockColors[idx] = r;
                        blockColors[idx + 1] = g;
                        blockColors[idx + 2] = b;
                        var luma = r * 2 + g * 4 + b;
                        if (luma < minLuma) { minLuma = luma; minR = r; minG = g; minB = b; }
                        if (luma > maxLuma) { maxLuma = luma; maxR = r; maxG = g; maxB = b; }
                    }
                }

                var c0 = PackRgb565(maxR, maxG, maxB);
                var c1 = PackRgb565(minR, minG, minB);
                if (c0 < c1)
                {
                    (c0, c1) = (c1, c0);
                    (maxR, minR) = (minR, maxR);
                    (maxG, minG) = (minG, maxG);
                    (maxB, minB) = (minB, maxB);
                }
                UnpackRgb565(c0, out var r0, out var g0, out var b0);
                UnpackRgb565(c1, out var r1, out var g1, out var b1);
                var r2 = (byte)((2 * r0 + r1 + 1) / 3);
                var g2 = (byte)((2 * g0 + g1 + 1) / 3);
                var b2 = (byte)((2 * b0 + b1 + 1) / 3);
                var r3 = (byte)((r0 + 2 * r1 + 1) / 3);
                var g3 = (byte)((g0 + 2 * g1 + 1) / 3);
                var b3 = (byte)((b0 + 2 * b1 + 1) / 3);

                uint indices = 0;
                if (c0 != c1)
                {
                    for (var i = 0; i < 16; i++)
                    {
                        var r = blockColors[i * 3];
                        var g = blockColors[i * 3 + 1];
                        var b = blockColors[i * 3 + 2];
                        var d0 = DistSq(r, g, b, r0, g0, b0);
                        var d1 = DistSq(r, g, b, r1, g1, b1);
                        var d2 = DistSq(r, g, b, r2, g2, b2);
                        var d3 = DistSq(r, g, b, r3, g3, b3);
                        uint code = 0;
                        var best = d0;
                        if (d1 < best) { best = d1; code = 1; }
                        if (d2 < best) { best = d2; code = 2; }
                        if (d3 < best) { code = 3; }
                        indices |= code << (i * 2);
                    }
                }

                BinaryPrimitives.WriteUInt16LittleEndian(dst[blockOffset..], c0);
                BinaryPrimitives.WriteUInt16LittleEndian(dst[(blockOffset + 2)..], c1);
                BinaryPrimitives.WriteUInt32LittleEndian(dst[(blockOffset + 4)..], indices);
                blockOffset += 8;
            }
        }

        static ushort PackRgb565(byte r, byte g, byte b) =>
            (ushort)(((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3));

        static int DistSq(int rA, int gA, int bA, int rB, int gB, int bB)
        {
            var dr = rA - rB;
            var dg = gA - gB;
            var db = bA - bB;
            return dr * dr + dg * dg + db * db;
        }
    }

    private static byte[] DecompressBc1(ReadOnlySpan<byte> bc1, int width, int height)
    {
        var rgba = new byte[width * height * 4];
        var blocksX = Math.Max(1, (width + 3) / 4);
        var blocksY = Math.Max(1, (height + 3) / 4);
        var blockOffset = 0;
        Span<byte> palette = stackalloc byte[16];
        for (var by = 0; by < blocksY; by++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                var c0 = BinaryPrimitives.ReadUInt16LittleEndian(bc1[blockOffset..]);
                var c1 = BinaryPrimitives.ReadUInt16LittleEndian(bc1[(blockOffset + 2)..]);
                var indices = BinaryPrimitives.ReadUInt32LittleEndian(bc1[(blockOffset + 4)..]);
                blockOffset += 8;

                UnpackRgb565(c0, out palette[0], out palette[1], out palette[2]);
                palette[3] = 255;
                UnpackRgb565(c1, out palette[4], out palette[5], out palette[6]);
                palette[7] = 255;
                if (c0 > c1)
                {
                    palette[8] = (byte)((2 * palette[0] + palette[4] + 1) / 3);
                    palette[9] = (byte)((2 * palette[1] + palette[5] + 1) / 3);
                    palette[10] = (byte)((2 * palette[2] + palette[6] + 1) / 3);
                    palette[11] = 255;
                    palette[12] = (byte)((palette[0] + 2 * palette[4] + 1) / 3);
                    palette[13] = (byte)((palette[1] + 2 * palette[5] + 1) / 3);
                    palette[14] = (byte)((palette[2] + 2 * palette[6] + 1) / 3);
                    palette[15] = 255;
                }
                else
                {
                    palette[8] = (byte)((palette[0] + palette[4]) / 2);
                    palette[9] = (byte)((palette[1] + palette[5]) / 2);
                    palette[10] = (byte)((palette[2] + palette[6]) / 2);
                    palette[11] = 255;
                    palette[12] = 0;
                    palette[13] = 0;
                    palette[14] = 0;
                    palette[15] = 0;
                }

                for (var py = 0; py < 4; py++)
                {
                    var y = by * 4 + py;
                    if (y >= height) continue;
                    for (var px = 0; px < 4; px++)
                    {
                        var x = bx * 4 + px;
                        if (x >= width) continue;
                        var code = (int)((indices >> ((py * 4 + px) * 2)) & 3u) * 4;
                        var dst = (y * width + x) * 4;
                        rgba[dst] = palette[code];
                        rgba[dst + 1] = palette[code + 1];
                        rgba[dst + 2] = palette[code + 2];
                        rgba[dst + 3] = palette[code + 3];
                    }
                }
            }
        }
        return rgba;
    }

    /// <summary>
    /// BC3 (DXT5): each 16-byte block is an 8-value alpha block (the BC4 encoder on the alpha channel) followed by the BC1 colour
    /// block. The BC1 encoder writes the larger endpoint first, which is the four-colour mode BC3 always decodes with.
    /// </summary>
    private static void CompressBc3(ReadOnlySpan<byte> rgba, int width, int height, Span<byte> dst)
    {
        var blocksX = Math.Max(1, (width + 3) / 4);
        var blocksY = Math.Max(1, (height + 3) / 4);
        var colour = new byte[blocksX * blocksY * 8];
        CompressBc1(rgba, width, height, colour);
        var blockOffset = 0;
        var colourOffset = 0;
        for (var by = 0; by < blocksY; by++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                CompressBc4Block(rgba, width, height, bx, by, channelOffset: 3, dst.Slice(blockOffset, 8));
                colour.AsSpan(colourOffset, 8).CopyTo(dst.Slice(blockOffset + 8, 8));
                blockOffset += 16;
                colourOffset += 8;
            }
        }
    }

    private static void CompressBc4(ReadOnlySpan<byte> rgba, int width, int height, Span<byte> dst)
    {
        var blocksX = Math.Max(1, (width + 3) / 4);
        var blocksY = Math.Max(1, (height + 3) / 4);
        var blockOffset = 0;
        for (var by = 0; by < blocksY; by++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                CompressBc4Block(rgba, width, height, bx, by, channelOffset: 0, dst.Slice(blockOffset, 8));
                blockOffset += 8;
            }
        }
    }

    private static void CompressBc5(ReadOnlySpan<byte> rgba, int width, int height, Span<byte> dst)
    {
        var blocksX = Math.Max(1, (width + 3) / 4);
        var blocksY = Math.Max(1, (height + 3) / 4);
        var blockOffset = 0;
        for (var by = 0; by < blocksY; by++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                CompressBc4Block(rgba, width, height, bx, by, channelOffset: 0, dst.Slice(blockOffset, 8));
                CompressBc4Block(rgba, width, height, bx, by, channelOffset: 1, dst.Slice(blockOffset + 8, 8));
                blockOffset += 16;
            }
        }
    }

    private static void CompressBc4Block(ReadOnlySpan<byte> rgba, int width, int height, int bx, int by, int channelOffset, Span<byte> dst)
    {
        Span<byte> values = stackalloc byte[16];
        byte minVal = 255;
        byte maxVal = 0;
        for (var py = 0; py < 4; py++)
        {
            var y = Math.Min(by * 4 + py, height - 1);
            for (var px = 0; px < 4; px++)
            {
                var x = Math.Min(bx * 4 + px, width - 1);
                var val = rgba[(y * width + x) * 4 + channelOffset];
                values[py * 4 + px] = val;
                if (val < minVal) minVal = val;
                if (val > maxVal) maxVal = val;
            }
        }

        dst[0] = maxVal;
        dst[1] = minVal;
        if (maxVal == minVal)
        {
            dst.Slice(2, 6).Clear();
            return;
        }

        Span<int> palette = stackalloc int[8];
        palette[0] = maxVal;
        palette[1] = minVal;
        for (var k = 1; k <= 6; k++)
            palette[k + 1] = ((7 - k) * maxVal + k * minVal + 3) / 7;

        ulong packed = 0;
        for (var i = 0; i < 16; i++)
        {
            var val = values[i];
            var bestIdx = 0;
            var bestDist = Math.Abs(val - palette[0]);
            for (var k = 1; k < 8; k++)
            {
                var dist = Math.Abs(val - palette[k]);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = k;
                }
            }
            packed |= (ulong)(uint)bestIdx << (i * 3);
        }
        for (var b = 0; b < 6; b++)
            dst[2 + b] = (byte)((packed >> (b * 8)) & 0xFF);
    }

    private static byte[] DecompressBc4(ReadOnlySpan<byte> bc4, int width, int height)
    {
        var rgba = new byte[width * height * 4];
        var blocksX = Math.Max(1, (width + 3) / 4);
        var blocksY = Math.Max(1, (height + 3) / 4);
        var blockOffset = 0;
        Span<byte> values = stackalloc byte[16];
        for (var by = 0; by < blocksY; by++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                DecompressBc4Block(bc4.Slice(blockOffset, 8), values);
                blockOffset += 8;
                for (var py = 0; py < 4; py++)
                {
                    var y = by * 4 + py;
                    if (y >= height) continue;
                    for (var px = 0; px < 4; px++)
                    {
                        var x = bx * 4 + px;
                        if (x >= width) continue;
                        var v = values[py * 4 + px];
                        var dst = (y * width + x) * 4;
                        rgba[dst] = v;
                        rgba[dst + 1] = v;
                        rgba[dst + 2] = v;
                        rgba[dst + 3] = 255;
                    }
                }
            }
        }
        return rgba;
    }

    private static byte[] DecompressBc5(ReadOnlySpan<byte> bc5, int width, int height)
    {
        var rgba = new byte[width * height * 4];
        var blocksX = Math.Max(1, (width + 3) / 4);
        var blocksY = Math.Max(1, (height + 3) / 4);
        var blockOffset = 0;
        Span<byte> redValues = stackalloc byte[16];
        Span<byte> greenValues = stackalloc byte[16];
        for (var by = 0; by < blocksY; by++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                DecompressBc4Block(bc5.Slice(blockOffset, 8), redValues);
                DecompressBc4Block(bc5.Slice(blockOffset + 8, 8), greenValues);
                blockOffset += 16;
                for (var py = 0; py < 4; py++)
                {
                    var y = by * 4 + py;
                    if (y >= height) continue;
                    for (var px = 0; px < 4; px++)
                    {
                        var x = bx * 4 + px;
                        if (x >= width) continue;
                        var r = redValues[py * 4 + px];
                        var g = greenValues[py * 4 + px];
                        var nx = r / 127.5f - 1f;
                        var ny = g / 127.5f - 1f;
                        var nz = MathF.Sqrt(MathF.Max(0f, 1f - nx * nx - ny * ny));
                        var dst = (y * width + x) * 4;
                        rgba[dst] = r;
                        rgba[dst + 1] = g;
                        rgba[dst + 2] = (byte)Math.Clamp(MathF.Round((nz * 0.5f + 0.5f) * 255f), 0f, 255f);
                        rgba[dst + 3] = 255;
                    }
                }
            }
        }
        return rgba;
    }

    private static void DecompressBc4Block(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        var a0 = src[0];
        var a1 = src[1];
        Span<byte> palette = stackalloc byte[8];
        palette[0] = a0;
        palette[1] = a1;
        if (a0 > a1)
        {
            for (var k = 1; k <= 6; k++)
                palette[k + 1] = (byte)(((7 - k) * a0 + k * a1 + 3) / 7);
        }
        else
        {
            for (var k = 1; k <= 4; k++)
                palette[k + 1] = (byte)(((5 - k) * a0 + k * a1 + 2) / 5);
            palette[6] = 0;
            palette[7] = 255;
        }
        ulong packed = 0;
        for (var b = 0; b < 6; b++)
            packed |= (ulong)src[2 + b] << (b * 8);
        for (var i = 0; i < 16; i++)
            dst[i] = palette[(int)((packed >> (i * 3)) & 7u)];
    }

    private static void UnpackRgb565(ushort color, out byte r, out byte g, out byte b)
    {
        var r5 = (color >> 11) & 0x1F;
        var g6 = (color >> 5) & 0x3F;
        var b5 = color & 0x1F;
        r = (byte)((r5 << 3) | (r5 >> 2));
        g = (byte)((g6 << 2) | (g6 >> 4));
        b = (byte)((b5 << 3) | (b5 >> 2));
    }

    private static void PreserveAlphaCoverage(byte[] rgba, int[] offsets, int[] sizes, float cutoff)
    {
        var threshold = Math.Clamp(cutoff, 0f, 1f) * 255f;
        var target = AlphaCoverage(rgba.AsSpan(offsets[0], sizes[0]), threshold, 1f);
        if (target <= 0f || target >= 1f)
            return;
        for (var level = 1; level < offsets.Length; level++)
        {
            var mip = rgba.AsSpan(offsets[level], sizes[level]);
            // Coverage grows with the scale, so a bisection finds the smallest scale that reaches the top level's coverage.
            float low = 0f, high = 8f;
            for (var step = 0; step < 14; step++)
            {
                var mid = (low + high) * 0.5f;
                if (AlphaCoverage(mip, threshold, mid) < target)
                    low = mid;
                else
                    high = mid;
            }
            var scale = high;
            for (var i = 3; i < mip.Length; i += 4)
                mip[i] = (byte)Math.Clamp(MathF.Round(mip[i] * scale), 0f, 255f);
        }
    }

    private static float AlphaCoverage(ReadOnlySpan<byte> rgba, float threshold, float scale)
    {
        var passing = 0;
        var count = rgba.Length / 4;
        for (var i = 3; i < rgba.Length; i += 4)
        {
            if (rgba[i] * scale >= threshold)
                passing++;
        }
        return count == 0 ? 0f : passing / (float)count;
    }

    /// <summary>
    /// Averages 2×2 texels. With <paramref name="srgbColor"/> the RGB channels are decoded to linear light, averaged and
    /// re-encoded through lookup tables; alpha and linear data are averaged as stored.
    /// </summary>
    private static void DownsampleBox2x2(ReadOnlySpan<byte> src, int srcW, int srcH, Span<byte> dst, int dstW, int dstH,
        bool srgbColor)
    {
        ReadOnlySpan<ushort> decode = srgbColor ? SrgbTables.Decode : default;
        ReadOnlySpan<byte> encode = srgbColor ? SrgbTables.Encode : default;
        var colorChannels = srgbColor ? 3 : 0;
        for (var y = 0; y < dstH; y++)
        {
            var sy0 = Math.Min(y * 2, srcH - 1);
            var sy1 = Math.Min(sy0 + 1, srcH - 1);
            for (var x = 0; x < dstW; x++)
            {
                var sx0 = Math.Min(x * 2, srcW - 1);
                var sx1 = Math.Min(sx0 + 1, srcW - 1);
                var i00 = (sy0 * srcW + sx0) * 4;
                var i10 = (sy0 * srcW + sx1) * 4;
                var i01 = (sy1 * srcW + sx0) * 4;
                var i11 = (sy1 * srcW + sx1) * 4;
                var d = (y * dstW + x) * 4;
                for (var c = 0; c < colorChannels; c++)
                {
                    var linear = decode[src[i00 + c]] + decode[src[i10 + c]] + decode[src[i01 + c]] + decode[src[i11 + c]];
                    dst[d + c] = encode[(linear + 2) >> 2];
                }
                for (var c = colorChannels; c < 4; c++)
                    dst[d + c] = (byte)((src[i00 + c] + src[i10 + c] + src[i01 + c] + src[i11 + c] + 2) >> 2);
            }
        }
    }

    /// <summary>Lookup tables between 8-bit sRGB and 16-bit linear light, so filtering needs no per-texel pow.</summary>
    private static class SrgbTables
    {
        /// <summary>Linear light (0 to 65535) for each sRGB byte.</summary>
        public static readonly ushort[] Decode = CreateDecode();

        /// <summary>The nearest sRGB byte for each 16-bit linear value; <c>Encode[Decode[v]] == v</c> for every byte.</summary>
        public static readonly byte[] Encode = CreateEncode();

        private static ushort[] CreateDecode()
        {
            var table = new ushort[256];
            for (var value = 0; value < table.Length; value++)
            {
                var c = value / 255.0;
                var linear = c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
                table[value] = (ushort)Math.Round(linear * 65535.0);
            }
            return table;
        }

        private static byte[] CreateEncode()
        {
            var table = new byte[65536];
            for (var value = 0; value < table.Length; value++)
            {
                var linear = value / 65535.0;
                var c = linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055;
                table[value] = (byte)Math.Round(c * 255.0);
            }
            return table;
        }
    }
}
