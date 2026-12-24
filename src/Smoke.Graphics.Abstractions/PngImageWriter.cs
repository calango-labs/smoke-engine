using System.Buffers;
using System.Buffers.Binary;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Native AOT-compatible, BCL-only PNG encoder writing valid non-interlaced 8-bit RGBA images
/// using uncompressed DEFLATE / Zlib blocks and CRC-32 / Adler-32 checksums.
/// </summary>
public static class PngImageWriter
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] CrcTable = InitializeCrcTable();
    private const uint ModAdler = 65521;
    private const int MaxDeflateBlockSize = 65535;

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

    public static void Write(string filePath, in RgbaTextureImage image)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        Write(filePath, image.Pixels.Span, image.Width, image.Height);
    }

    public static void Write(string filePath, ReadOnlySpan<byte> rgbaPixels, int width, int height)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (directory is { Length: > 0 } && !Directory.Exists(directory))
            Directory.CreateDirectory(directory);

        using var fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        Write(fileStream, rgbaPixels, width, height);
    }

    public static byte[] Encode(ReadOnlySpan<byte> rgbaPixels, int width, int height)
    {
        using var memoryStream = new MemoryStream();
        Write(memoryStream, rgbaPixels, width, height);
        return memoryStream.ToArray();
    }

    public static void Write(Stream stream, ReadOnlySpan<byte> rgbaPixels, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), "Height must be positive.");

        var expectedPixelsLength = checked((long)width * height * 4);
        if (rgbaPixels.Length < expectedPixelsLength)
            throw new ArgumentException($"Pixel span is too short. Expected at least {expectedPixelsLength} bytes, but got {rgbaPixels.Length}.", nameof(rgbaPixels));

        // 1. Signature
        stream.Write(PngSignature);

        // 2. IHDR Chunk (Length: 13)
        // Data: Width(4), Height(4), BitDepth(1=8), ColorType(1=6: RGBA), Compression(1=0), Filter(1=0), Interlace(1=0)
        Span<byte> ihdrChunk = stackalloc byte[25]; // 4 (len) + 4 (type) + 13 (data) + 4 (crc)
        BinaryPrimitives.WriteUInt32BigEndian(ihdrChunk[..4], 13);
        ihdrChunk[4] = (byte)'I';
        ihdrChunk[5] = (byte)'H';
        ihdrChunk[6] = (byte)'D';
        ihdrChunk[7] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(ihdrChunk.Slice(8, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdrChunk.Slice(12, 4), height);
        ihdrChunk[16] = 8; // 8 bits per channel
        ihdrChunk[17] = 6; // RGBA
        ihdrChunk[18] = 0; // Deflate compression
        ihdrChunk[19] = 0; // Standard filter
        ihdrChunk[20] = 0; // No interlace
        var ihdrCrc = ComputeCrc(ihdrChunk.Slice(4, 17));
        BinaryPrimitives.WriteUInt32BigEndian(ihdrChunk.Slice(21, 4), ihdrCrc);
        stream.Write(ihdrChunk);

        // 3. IDAT Chunk
        // The uncompressed stream has (1 + width * 4) bytes per scanline (filter byte 0 + RGBA).
        var bytesPerRow = checked(width * 4);
        var rawRowBytes = checked(1 + bytesPerRow);
        var totalRawBytes = checked((long)height * rawRowBytes);
        var blockCount = Math.Max(1, (int)((totalRawBytes + MaxDeflateBlockSize - 1) / MaxDeflateBlockSize));
        var idatDataLength = checked((long)2 + totalRawBytes + ((long)blockCount * 5) + 4);
        if (idatDataLength > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(height), "Image is too large for a single PNG IDAT chunk.");

        Span<byte> idatHeader = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(idatHeader[..4], (uint)idatDataLength);
        idatHeader[4] = (byte)'I';
        idatHeader[5] = (byte)'D';
        idatHeader[6] = (byte)'A';
        idatHeader[7] = (byte)'T';
        stream.Write(idatHeader);

        uint idatCrc = 0xFFFFFFFFu;
        UpdateCrc(ref idatCrc, idatHeader.Slice(4, 4)); // CRC covers chunk type 'IDAT'

        // Zlib header (CMF=0x78, FLG=0x01)
        Span<byte> zlibHeader = [0x78, 0x01];
        stream.Write(zlibHeader);
        UpdateCrc(ref idatCrc, zlibHeader);

        // State for Adler-32 checksum (calculated over uncompressed filtered data)
        uint s1 = 1;
        uint s2 = 0;

        // Rent an I/O buffer from ArrayPool for writing stored Deflate blocks
        var poolBuffer = ArrayPool<byte>.Shared.Rent(MaxDeflateBlockSize + 5);
        try
        {
            var remainingRaw = totalRawBytes;
            var currentRow = 0;
            var currentByteInRow = 0; // 0 is filter byte, 1..bytesPerRow are pixel bytes

            while (remainingRaw > 0)
            {
                var currentBlockSize = (int)Math.Min(remainingRaw, MaxDeflateBlockSize);
                var isLastBlock = (remainingRaw == currentBlockSize);

                // Block header (5 bytes)
                poolBuffer[0] = (byte)(isLastBlock ? 0x01 : 0x00);
                BinaryPrimitives.WriteUInt16LittleEndian(poolBuffer.AsSpan(1, 2), (ushort)currentBlockSize);
                BinaryPrimitives.WriteUInt16LittleEndian(poolBuffer.AsSpan(3, 2), (ushort)~currentBlockSize);

                var outOffset = 5;
                var bytesFilled = 0;

                while (bytesFilled < currentBlockSize)
                {
                    var needed = currentBlockSize - bytesFilled;
                    if (currentByteInRow == 0)
                    {
                        // Filter byte: 0
                        poolBuffer[outOffset++] = 0;
                        s1 = (s1 + 0) % ModAdler;
                        s2 = (s2 + s1) % ModAdler;
                        currentByteInRow = 1;
                        bytesFilled++;
                    }
                    else
                    {
                        var pixelOffsetInRow = currentByteInRow - 1;
                        var rowPixelsRemaining = bytesPerRow - pixelOffsetInRow;
                        var toCopy = Math.Min(needed, rowPixelsRemaining);
                        var srcOffset = checked(currentRow * bytesPerRow + pixelOffsetInRow);

                        rgbaPixels.Slice(srcOffset, toCopy).CopyTo(poolBuffer.AsSpan(outOffset, toCopy));

                        // Update Adler-32
                        for (var i = 0; i < toCopy; i++)
                        {
                            s1 += poolBuffer[outOffset + i];
                            s2 += s1;
                            if ((i + 1) % 5552 == 0)
                            {
                                s1 %= ModAdler;
                                s2 %= ModAdler;
                            }
                        }
                        s1 %= ModAdler;
                        s2 %= ModAdler;

                        outOffset += toCopy;
                        bytesFilled += toCopy;
                        currentByteInRow += toCopy;

                        if (currentByteInRow > bytesPerRow)
                        {
                            currentRow++;
                            currentByteInRow = 0;
                        }
                    }
                }

                var totalWrittenInBlock = 5 + currentBlockSize;
                stream.Write(poolBuffer, 0, totalWrittenInBlock);
                UpdateCrc(ref idatCrc, poolBuffer.AsSpan(0, totalWrittenInBlock));

                remainingRaw -= currentBlockSize;
            }

            // Adler-32 trailer (4 bytes, big endian)
            Span<byte> adlerBytes = stackalloc byte[4];
            var adlerValue = (s2 << 16) | s1;
            BinaryPrimitives.WriteUInt32BigEndian(adlerBytes, adlerValue);
            stream.Write(adlerBytes);
            UpdateCrc(ref idatCrc, adlerBytes);

            // Finalize IDAT CRC
            Span<byte> idatCrcBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(idatCrcBytes, idatCrc ^ 0xFFFFFFFFu);
            stream.Write(idatCrcBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(poolBuffer);
        }

        // 4. IEND Chunk
        Span<byte> iendChunk = [
            0x00, 0x00, 0x00, 0x00, // Length: 0
            (byte)'I', (byte)'E', (byte)'N', (byte)'D',
            0xAE, 0x42, 0x60, 0x82  // CRC-32
        ];
        stream.Write(iendChunk);
    }

    private static uint ComputeCrc(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        UpdateCrc(ref crc, data);
        return crc ^ 0xFFFFFFFFu;
    }

    private static void UpdateCrc(ref uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
    }
}
