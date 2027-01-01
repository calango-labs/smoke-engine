using System.Buffers.Binary;

namespace Smoke.Networking;

/// <summary>Datagram layouts. Integers are little endian and the first byte is the packet type.</summary>
internal static class Wire
{
    public const int MaxDatagramSize = 1200;

    public const byte HandshakeVersion = 1;
    public const byte Suite = 1; // P-256, HKDF-SHA256, AES-256-GCM.

    // Handshake, in the clear. A reply is never larger than the datagram it answers.
    // Hello and Response share a layout, described by the offsets below. A Hello leaves the cookie and key zero.
    public const byte Hello = 1;
    public const byte Challenge = 2;   // salt u64, cookie 16
    public const byte Response = 3;
    public const byte ServerHello = 4; // salt u64, server key 64, tag 16
    public const byte Auth = 5;        // salt u64, length u16, sealed credential, proof tag 16
    public const byte Denied = 6;      // salt u64, reason u8
    public const byte Refused = 7;     // salt u64, reason u8, tag 16

    // Connected. A counter follows the type, then the encrypted payload and its tag.
    public const byte Accept = 8;           // empty
    public const byte Unreliable = 9;       // message
    public const byte Reliable = 10;        // sequence u16, flags u8, fragment
    public const byte Ack = 11;             // next sequence u16, received bits u64
    public const byte Ping = 12;            // time u32
    public const byte Pong = 13;            // time u32
    public const byte Disconnect = 14;      // reason u8
    public const byte Snapshot = 15;        // replication state
    public const byte SnapshotAck = 16;     // replication acknowledgement
    public const byte Input = 17;           // prediction inputs
    public const byte PredictionState = 18; // prediction state

    // Bits of the byte after a reliable sequence.
    public const byte LastFragment = 1;
    public const byte ReplicationMessage = 2;

    // The bit of the hello flags set by a client that expects the server's long-term key.
    public const byte PinnedServer = 1;

    public const int HeaderSize = 9;
    public const int Overhead = HeaderSize + KeySchedule.TagSize;
    public const int MaxPayload = MaxDatagramSize - Overhead;

    public const int ReliableHeaderSize = 3;
    public const int AckSize = 10;
    public const int PingSize = 4;
    public const int DisconnectSize = 1;

    // Offsets in a hello. The signatures are zero for an unused feature.
    public const int ProtocolOffset = 1;
    public const int HandshakeVersionOffset = 5;
    public const int SuiteOffset = 6;
    public const int FlagsOffset = 7;
    public const int GameVersionOffset = 8;
    public const int SaltOffset = 10;
    public const int ReplicationSignatureOffset = 18;
    public const int PredictionSignatureOffset = 22;
    public const int CookieOffset = 26;
    public const int ClientKeyOffset = 42;
    public const int HelloSize = ClientKeyOffset + KeySchedule.PublicKeySize;

    public const int CookieSize = 16;
    public const int ChallengeSize = 9 + CookieSize;
    public const int ServerKeyOffset = 9;
    public const int ServerHelloTagOffset = ServerKeyOffset + KeySchedule.PublicKeySize;
    public const int ServerHelloSize = ServerHelloTagOffset + KeySchedule.TagSize;
    public const int AuthHeaderSize = 11;
    public const int MinAuthSize = AuthHeaderSize + 2 * KeySchedule.TagSize;
    public const int MaxAuthSize = MinAuthSize + ConnectCredentials.MaxDataSize;
    public const int DeniedSize = 10;
    public const int RefusedSize = DeniedSize + KeySchedule.TagSize;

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
