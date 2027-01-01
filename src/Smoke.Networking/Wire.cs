using System.Buffers.Binary;

namespace Smoke.Networking;

/// <summary>Datagram layouts. Integers are little endian and the first byte is the packet type.</summary>
internal static class Wire
{
    public const int MaxDatagramSize = 1200;

    // Handshake. Requests are padded so that a reply to an unverified address is never larger than the request.
    public const byte ConnectRequest = 1;   // protocol u32, version u16, salt u64, padding
    public const byte Challenge = 2;        // salt u64, cookie u64
    public const byte ChallengeResponse = 3;// protocol u32, version u16, salt u64, cookie u64, padding
    public const byte Accept = 4;           // token u64, salt u64
    public const byte Denied = 5;           // salt u64, reason u8

    // Connected. The token follows the type.
    public const byte Unreliable = 6;       // token u64, sequence u32, payload
    public const byte Reliable = 7;         // token u64, sequence u16, flags u8, payload
    public const byte Ack = 8;              // token u64, next sequence u16, received bits u64
    public const byte Ping = 9;             // token u64, time u32
    public const byte Pong = 10;            // token u64, time u32
    public const byte Disconnect = 11;      // token u64, reason u8
    public const byte Snapshot = 12;        // token u64, replication state
    public const byte SnapshotAck = 13;     // token u64, replication acknowledgement
    public const byte Input = 14;           // token u64, prediction inputs
    public const byte PredictionState = 15; // token u64, prediction state

    // Bits of the byte after a reliable sequence.
    public const byte LastFragment = 1;
    public const byte ReplicationMessage = 2;

    public const int TokenHeaderSize = 9;

    public const int PaddedRequestSize = 64;
    public const int ChallengeSize = 17;
    public const int ResponseSize = 23;
    public const int AcceptSize = 17;
    public const int DeniedSize = 10;
    public const int UnreliableHeaderSize = 13;
    public const int ReliableHeaderSize = 12;
    public const int AckSize = 19;
    public const int PingSize = 13;
    public const int DisconnectSize = 10;

    // Offsets in a request of the settings signatures, zero for an unused feature.
    public const int ReplicationSignatureOffset = 23;
    public const int PredictionSignatureOffset = 27;

    /// <summary>A hash of settings both sides must share. Never zero.</summary>
    public static uint Signature(long a, long b, long c, long d)
    {
        var hash = 2166136261u;
        foreach (var value in (ReadOnlySpan<long>)[a, b, c, d])
            for (var shift = 0; shift < 64; shift += 8)
                hash = unchecked((hash ^ (byte)(value >> shift)) * 16777619u);
        return hash | 1;
    }

    public static ushort ReadU16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    public static uint ReadU32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    public static ulong ReadU64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
    public static void WriteU16(Span<byte> data, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data[offset..], value);
    public static void WriteU32(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);
    public static void WriteU64(Span<byte> data, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(data[offset..], value);
}
