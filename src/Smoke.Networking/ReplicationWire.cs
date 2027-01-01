using System.Numerics;

namespace Smoke.Networking;

/// <summary>
/// Layouts of replication data. A reliable message is a tick (u32) and operations. A snapshot datagram is a sequence
/// (u32), a tick (u32) and records. A record is an identifier (u32), flags (u8) and the fields the flags name. An
/// acknowledgement is the newest sequence (u32) and 256 bits for that sequence and the ones before it.
/// </summary>
internal static class ReplicationWire
{
    public const byte Spawn = 1;   // id u32, type u16, position, orientation u32, length u8, data
    public const byte Despawn = 2; // id u32

    public const byte Position = 1;
    public const byte Orientation = 2;
    public const byte Data = 4;
    public const byte Teleported = 8; // age in ticks u8
    public const byte Held = 16;      // age in ticks u8
    public const byte AllFlags = 31;

    public const int SnapshotHeaderSize = 8;
    public const int RecordHeaderSize = 5;
    public const int PositionSize = 9;
    public const int OrientationSize = 4;
    public const int SpawnSize = 1 + 4 + 2 + PositionSize + OrientationSize + 1;
    public const int DespawnSize = 5;
    public const int AckWords = 4;
    public const int AckSize = 4 + AckWords * 8;

    private const int MaxCoordinate = (1 << 23) - 1;
    private const float ComponentLimit = 0.70710678f; // The largest value of any but the largest component.

    public static int Quantize(float value, float precision)
    {
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(value), "Positions must be finite.");
        return (int)Math.Clamp(MathF.Round(value / precision), -MaxCoordinate, MaxCoordinate);
    }

    public static void WriteCoordinate(Span<byte> data, int value)
    {
        data[0] = (byte)value;
        data[1] = (byte)(value >> 8);
        data[2] = (byte)(value >> 16);
    }

    public static Vector3 ReadPosition(ReadOnlySpan<byte> data, float precision) => new(
        ReadCoordinate(data) * precision, ReadCoordinate(data[3..]) * precision, ReadCoordinate(data[6..]) * precision);

    private static int ReadCoordinate(ReadOnlySpan<byte> data) => (data[0] | data[1] << 8 | data[2] << 16) << 8 >> 8;

    /// <summary>Stores the index of the largest component and the other three in 10 bits each.</summary>
    public static uint Pack(Quaternion value)
    {
        var length = value.Length();
        value = length > 1e-6f && float.IsFinite(length) ? value * (1 / length) : Quaternion.Identity;
        var largest = 0;
        for (var i = 1; i < 4; i++)
            if (MathF.Abs(value[i]) > MathF.Abs(value[largest]))
                largest = i;
        var sign = value[largest] < 0 ? -1f : 1f; // q and -q turn the same way.
        var packed = (uint)largest;
        for (int i = 0, shift = 2; i < 4; i++)
        {
            if (i == largest)
                continue;
            // 1022 steps rather than 1023, so that zero and with it the identity survive exactly.
            var step = MathF.Round((Math.Clamp(value[i] * sign / ComponentLimit, -1, 1) + 1) * 511);
            packed |= (uint)step << shift;
            shift += 10;
        }
        return packed;
    }

    public static Quaternion Unpack(uint packed)
    {
        var largest = (int)(packed & 3);
        Quaternion value = default;
        var sum = 0f;
        for (int i = 0, shift = 2; i < 4; i++)
        {
            if (i == largest)
                continue;
            var component = (Math.Min((packed >> shift) & 1023, 1022) / 511f - 1) * ComponentLimit;
            value[i] = component;
            sum += component * component;
            shift += 10;
        }
        value[largest] = MathF.Sqrt(Math.Max(0, 1 - sum));
        return Quaternion.Normalize(value);
    }
}
