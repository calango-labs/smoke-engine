using System.Buffers.Binary;

namespace Smoke.Persistence;

public sealed partial class PoseTrack
{
    // Header: magic, version, channel count, step seconds, sample count, payload length. A checksum follows the payload.
    private const uint Magic = 0x4B545053; // "SPTK"
    private const byte Version = 1;
    private const int HeaderSize = 18;
    private const int RotationSize = 6;
    private const int MaxMillimetres = (int)(MaxCoordinate * 1000f);

    // A varint step delta with its discontinuity bit and three zigzag varint position deltas.
    private const int MinSampleSize = 1 + 3 + RotationSize;
    private const int MaxSampleSize = 5 + 3 * 5 + RotationSize;

    /// <summary>Writes the track in its versioned binary form.</summary>
    public void Save(BinaryWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var payload = new byte[_keys.Length * (MaxSampleSize + ChannelCount * sizeof(float))];
        var offset = 0;
        var previous = default(Key);
        Span<byte> packed = stackalloc byte[sizeof(ulong)];
        for (var i = 0; i < _keys.Length; i++)
        {
            var key = _keys[i];
            WriteVarint(payload, ref offset, (ulong)(key.Step - previous.Step) << 1 | (key.Cut ? 1UL : 0UL));
            WriteSigned(payload, ref offset, (long)key.X - previous.X);
            WriteSigned(payload, ref offset, (long)key.Y - previous.Y);
            WriteSigned(payload, ref offset, (long)key.Z - previous.Z);
            BinaryPrimitives.WriteUInt64LittleEndian(packed, key.Rotation);
            packed[..RotationSize].CopyTo(payload.AsSpan(offset));
            offset += RotationSize;
            for (var channel = 0; channel < ChannelCount; channel++, offset += sizeof(float))
                BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(offset), _channels[i * ChannelCount + channel]);
            previous = key;
        }

        Span<byte> header = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        header[4] = Version;
        header[5] = (byte)ChannelCount;
        BinaryPrimitives.WriteSingleLittleEndian(header[6..], _stepSeconds);
        BinaryPrimitives.WriteInt32LittleEndian(header[10..], _keys.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[14..], offset);
        writer.Write(header);
        writer.Write(payload.AsSpan(0, offset));
        writer.Write(Checksum(header, payload.AsSpan(0, offset)));
    }

    /// <summary>
    /// Reads a track written by <see cref="Save"/>, leaving the reader after it. The input is untrusted: memory grows
    /// with the data actually present, and every value is checked.
    /// </summary>
    /// <exception cref="InvalidDataException">The data is truncated, corrupt or of an unknown version.</exception>
    public static PoseTrack Load(BinaryReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var header = ReadExactly(reader, HeaderSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic)
            throw Invalid("it is not a pose track");
        if (header[4] != Version)
            throw Invalid($"version {header[4]} is not supported");

        var channelCount = header[5];
        var stepSeconds = BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(6));
        var count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(10));
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(14));
        var channelBytes = channelCount * sizeof(float);
        if (channelCount > MaxChannels || !(stepSeconds > 0f && stepSeconds <= 1f) || count < 1 || count > MaxSamples ||
            length < (long)count * (MinSampleSize + channelBytes) || length > (long)count * (MaxSampleSize + channelBytes))
            throw Invalid("its header is out of range");

        var payload = ReadExactly(reader, length);
        if (BinaryPrimitives.ReadUInt32LittleEndian(ReadExactly(reader, sizeof(uint))) != Checksum(header, payload))
            throw Invalid("the checksum does not match");

        var keys = new Key[count];
        var channels = new float[count * channelCount];
        var offset = 0;
        var previous = default(Key);
        Span<byte> packed = stackalloc byte[sizeof(ulong)];
        for (var i = 0; i < count; i++)
        {
            var marked = ReadVarint(payload, ref offset);
            var delta = marked >> 1;
            var cut = (marked & 1) != 0;
            if (i == 0 ? marked != 0 : delta == 0 || delta > (ulong)(int.MaxValue - previous.Step))
                throw Invalid("sample times do not increase");

            var x = ReadCoordinate(payload, ref offset, previous.X);
            var y = ReadCoordinate(payload, ref offset, previous.Y);
            var z = ReadCoordinate(payload, ref offset, previous.Z);
            if (payload.Length - offset < RotationSize + channelBytes)
                throw Invalid("a sample is incomplete");

            packed.Clear();
            payload.AsSpan(offset, RotationSize).CopyTo(packed);
            var rotation = BinaryPrimitives.ReadUInt64LittleEndian(packed);
            offset += RotationSize;
            if (!IsRotation(rotation))
                throw Invalid("an orientation is out of range");

            for (var channel = 0; channel < channelCount; channel++, offset += sizeof(float))
            {
                var value = BinaryPrimitives.ReadSingleLittleEndian(payload.AsSpan(offset));
                if (!float.IsFinite(value))
                    throw Invalid("a channel is not finite");
                channels[i * channelCount + channel] = value;
            }

            previous = keys[i] = new Key(previous.Step + (int)delta, x, y, z, rotation, cut);
        }

        if (offset != payload.Length)
            throw Invalid("it has data after the last sample");
        return new PoseTrack(stepSeconds, channelCount, keys, channels);
    }

    private static bool IsRotation(ulong packed)
    {
        if (packed >> 47 != 0)
            return false;
        var sum = 0L;
        for (var shift = 2; shift < 47; shift += 15)
        {
            var component = (long)((packed >> shift) & 0x7FFF) - ComponentZero;
            if (component > ComponentZero)
                return false;
            sum += component * component;
        }

        // The three stored components of a unit quaternion cannot exceed a length of one, plus rounding.
        return sum <= 2L * ComponentZero * ComponentZero + 4L * ComponentZero;
    }

    private static int ReadCoordinate(byte[] payload, ref int offset, int previous)
    {
        var encoded = ReadVarint(payload, ref offset);
        var delta = (long)(encoded >> 1) ^ -(long)(encoded & 1);
        if (delta < -2L * MaxMillimetres || delta > 2L * MaxMillimetres ||
            previous + delta < -MaxMillimetres || previous + delta > MaxMillimetres)
            throw Invalid("a position is out of range");
        return (int)(previous + delta);
    }

    private static void WriteSigned(byte[] destination, ref int offset, long value) =>
        WriteVarint(destination, ref offset, (ulong)((value << 1) ^ (value >> 63)));

    private static void WriteVarint(byte[] destination, ref int offset, ulong value)
    {
        for (; value >= 0x80; value >>= 7)
            destination[offset++] = (byte)(value | 0x80);
        destination[offset++] = (byte)value;
    }

    // Every value in the format fits in five bytes.
    private static ulong ReadVarint(byte[] source, ref int offset)
    {
        ulong value = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            if (offset >= source.Length)
                break;
            var next = source[offset++];
            value |= (ulong)(next & 0x7F) << shift;
            if (next < 0x80)
                return value;
        }

        throw Invalid("a number is incomplete or too long");
    }

    // Grows with what the stream really holds, so a false length cannot reserve memory.
    private static byte[] ReadExactly(BinaryReader reader, int length)
    {
        var buffer = new byte[Math.Min(length, 64 * 1024)];
        var read = 0;
        while (read < length)
        {
            if (read == buffer.Length)
                Array.Resize(ref buffer, (int)Math.Min(length, buffer.Length * 2L));
            var received = reader.Read(buffer, read, buffer.Length - read);
            if (received == 0)
                throw Invalid("it is truncated");
            read += received;
        }

        return buffer;
    }

    // FNV-1a, which changes for any single altered byte.
    private static uint Checksum(ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload)
    {
        var hash = 2166136261u;
        foreach (var value in header)
            hash = (hash ^ value) * 16777619u;
        foreach (var value in payload)
            hash = (hash ^ value) * 16777619u;
        return hash;
    }

    private static InvalidDataException Invalid(string reason) => new($"Cannot load the pose track: {reason}.");
}
