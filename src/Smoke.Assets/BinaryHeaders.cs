namespace Smoke.Assets;

[AttributeUsage(AttributeTargets.Struct)]
internal sealed class LittleEndianHeaderAttribute : Attribute;

// Positional order is the on-disk ABI. Changes require a format version change.
[LittleEndianHeader]
internal readonly partial record struct AnimationPackHeader(
    uint Magic, ushort Version, ushort Flags, int RawLength, int PayloadLength);

[LittleEndianHeader]
internal readonly partial record struct LayeredTextureHeader(uint Magic, ushort Version, ushort Count);

[LittleEndianHeader]
internal readonly partial record struct BlobHeader(uint Magic, byte Compression, int Length);

[LittleEndianHeader]
internal readonly partial record struct LayeredImageHeader(
    int Width, int Height, int MipCount, int LayerCount,
    byte ColorSpace, byte PixelFormat, byte Compression, byte Reserved,
    int RawLength, int StoredLength);
