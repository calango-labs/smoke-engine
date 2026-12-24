using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;

namespace Smoke.Assets;

/// <summary>Reads and writes the <c>.smcloud</c> pack: the seven volumetric cloud noise textures behind one Zstandard stream.</summary>
public static class VolumetricCloudNoiseFile
{
    private const uint Magic = 0x4C434D53; // "SMCL"
    private const int Version = 1;
    private const int TextureCount = VolumetricCloudNoise.TextureCount;
    private const int EntryBytes = 4 * sizeof(int);
    private const int HeaderBytes = 2 * sizeof(int) + TextureCount * EntryBytes;

    public static VolumetricCloudNoise Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Decode(File.ReadAllBytes(path));
    }

    public static VolumetricCloudNoise Decode(ReadOnlySpan<byte> file)
    {
        if (file.Length < HeaderBytes || BinaryPrimitives.ReadUInt32LittleEndian(file) != Magic)
            throw new InvalidDataException("This is not a cloud noise pack.");
        var version = BinaryPrimitives.ReadInt32LittleEndian(file[4..]);
        if (version != Version)
            throw new InvalidDataException($"Cloud noise pack version {version} is not supported (expected {Version}).");

        Span<int> sizes = stackalloc int[TextureCount * 4];
        long total = 0;
        for (var i = 0; i < TextureCount; i++)
        {
            long bytes = 1;
            for (var k = 0; k < 4; k++)
            {
                var value = BinaryPrimitives.ReadInt32LittleEndian(file[(8 + (i * 4 + k) * sizeof(int))..]);
                if (value is <= 0 or > CloudNoiseTexture.MaximumSize)
                    throw new InvalidDataException($"Cloud noise texture {i} has an invalid size.");
                sizes[i * 4 + k] = value;
                bytes *= value;
            }
            total += bytes;
        }
        if (total > 256L * 1024 * 1024)
            throw new InvalidDataException("The cloud noise pack is larger than 256 MiB.");

        var texels = new byte[total];
        if (!CookedAssetCompression.TryDecompress(file[HeaderBytes..], texels, out var written) || written != total)
            throw new InvalidDataException("The cloud noise payload is damaged.");

        var textures = new CloudNoiseTexture[TextureCount];
        var offset = 0;
        for (var i = 0; i < TextureCount; i++)
        {
            var size = sizes.Slice(i * 4, 4);
            var bytes = checked(size[0] * size[1] * size[2] * size[3]);
            textures[i] = new CloudNoiseTexture(size[0], size[1], size[2], size[3], texels.AsMemory(offset, bytes));
            offset += bytes;
        }
        return new VolumetricCloudNoise(textures[0], textures[1], textures[2], textures[3], textures[4], textures[5], textures[6]);
    }

    public static byte[] Encode(VolumetricCloudNoise noise)
    {
        ArgumentNullException.ThrowIfNull(noise);
        var total = 0;
        for (var i = 0; i < TextureCount; i++)
            total += noise[i].Texels.Length;
        var texels = new byte[total];
        var header = new byte[HeaderBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), Version);
        var offset = 0;
        for (var i = 0; i < TextureCount; i++)
        {
            var texture = noise[i];
            var entry = header.AsSpan(8 + i * EntryBytes);
            BinaryPrimitives.WriteInt32LittleEndian(entry, texture.Width);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], texture.Height);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], texture.Depth);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..], texture.Channels);
            texture.Texels.Span.CopyTo(texels.AsSpan(offset));
            offset += texture.Texels.Length;
        }
        return [.. header, .. CookedAssetCompression.Compress(texels, quality: 19)];
    }
}
