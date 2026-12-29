namespace Smoke.Persistence;

/// <summary>
/// AOT-friendly binary serializer for caller-defined keys and payloads in portable persistence.
/// </summary>
public interface IBinaryCodec<T>
{
    void Write(BinaryWriter writer, T value);
    T Read(BinaryReader reader);
}

/// <summary>Factory and built-in codecs for <see cref="IBinaryCodec{T}"/>.</summary>
public static class BinaryCodec
{
    public static IBinaryCodec<string> String { get; } = new StringCodec();
    public static IBinaryCodec<int> Int32 { get; } = new Int32Codec();
    public static IBinaryCodec<long> Int64 { get; } = new Int64Codec();
    public static IBinaryCodec<byte[]> ByteArray { get; } = new ByteArrayCodec();

    public static IBinaryCodec<T> Create<T>(Action<BinaryWriter, T> write, Func<BinaryReader, T> read)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(read);
        return new DelegateCodec<T>(write, read);
    }

    private sealed class DelegateCodec<T>(Action<BinaryWriter, T> write, Func<BinaryReader, T> read) : IBinaryCodec<T>
    {
        public void Write(BinaryWriter writer, T value) => write(writer, value);
        public T Read(BinaryReader reader) => read(reader);
    }

    private sealed class StringCodec : IBinaryCodec<string>
    {
        public void Write(BinaryWriter writer, string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            writer.Write(value);
        }

        public string Read(BinaryReader reader) => reader.ReadString();
    }

    private sealed class Int32Codec : IBinaryCodec<int>
    {
        public void Write(BinaryWriter writer, int value) => writer.Write(value);
        public int Read(BinaryReader reader) => reader.ReadInt32();
    }

    private sealed class Int64Codec : IBinaryCodec<long>
    {
        public void Write(BinaryWriter writer, long value) => writer.Write(value);
        public long Read(BinaryReader reader) => reader.ReadInt64();
    }

    private sealed class ByteArrayCodec : IBinaryCodec<byte[]>
    {
        private const int MaxByteArrayLength = 16 * 1024 * 1024;

        public void Write(BinaryWriter writer, byte[] value)
        {
            ArgumentNullException.ThrowIfNull(value);
            writer.Write(value.Length);
            writer.Write(value);
        }

        public byte[] Read(BinaryReader reader)
        {
            var length = reader.ReadBoundedCount(MaxByteArrayLength, "byte array");
            var data = reader.ReadBytes(length);
            if (data.Length != length)
                throw new EndOfStreamException("Unexpected end of stream reading byte array payload.");
            return data;
        }
    }
}
