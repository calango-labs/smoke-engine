using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Audio.Vorbis;

/// <summary>
/// LSB-first bitstream reader for Vorbis I packets. Value-type (<c>ref struct</c>) with zero heap allocations.
/// </summary>
internal ref struct VorbisBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _bytePos;
    private ulong _bitBuffer;
    private int _bitsInBuffer;
    private bool _endOfPacket;

    public VorbisBitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _bytePos = 0;
        _bitBuffer = 0;
        _bitsInBuffer = 0;
        _endOfPacket = false;
    }

    public readonly bool IsEndOfPacket => _endOfPacket;

    public readonly int BytesRemaining => _data.Length - _bytePos + (_bitsInBuffer >> 3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        while (_bitsInBuffer <= 56 && _bytePos < _data.Length)
        {
            _bitBuffer |= (ulong)_data[_bytePos++] << _bitsInBuffer;
            _bitsInBuffer += 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint PeekBits(int count)
    {
        if (_bitsInBuffer < count)
            Refill();
        if (count == 32)
            return (uint)_bitBuffer;
        return (uint)(_bitBuffer & ((1UL << count) - 1UL));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AdvanceBits(int count)
    {
        if (count > _bitsInBuffer)
        {
            _bitBuffer = 0;
            _bitsInBuffer = 0;
            _endOfPacket = true;
            return;
        }

        _bitBuffer >>= count;
        _bitsInBuffer -= count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadBits(int count)
    {
        if (count == 0)
            return 0;

        if (_bitsInBuffer < count)
            Refill();

        if (_bitsInBuffer < count)
        {
            _endOfPacket = true;
            var partial = count == 32 ? (uint)_bitBuffer : (uint)(_bitBuffer & ((1UL << count) - 1UL));
            _bitBuffer = 0;
            _bitsInBuffer = 0;
            return partial;
        }

        var result = count == 32 ? (uint)_bitBuffer : (uint)(_bitBuffer & ((1UL << count) - 1UL));
        _bitBuffer >>= count;
        _bitsInBuffer -= count;
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBit()
    {
        if (_bitsInBuffer == 0)
            Refill();

        if (_bitsInBuffer == 0)
        {
            _endOfPacket = true;
            return 0;
        }

        var bit = (int)(_bitBuffer & 1UL);
        _bitBuffer >>= 1;
        _bitsInBuffer--;
        return bit;
    }

    public bool TryReadBits(int count, out uint value)
    {
        if (count == 0)
        {
            value = 0;
            return true;
        }

        if (_bitsInBuffer < count)
            Refill();

        if (_bitsInBuffer < count)
        {
            _endOfPacket = true;
            value = 0;
            return false;
        }

        value = count == 32 ? (uint)_bitBuffer : (uint)(_bitBuffer & ((1UL << count) - 1UL));
        _bitBuffer >>= count;
        _bitsInBuffer -= count;
        return true;
    }

    public void SkipBytes(int count)
    {
        if (count <= 0)
            return;

        // Drain whole bytes from the bit buffer first if aligned.
        if ((_bitsInBuffer & 7) == 0)
        {
            var bufferedBytes = _bitsInBuffer >> 3;
            if (count <= bufferedBytes)
            {
                _bitBuffer >>= count * 8;
                _bitsInBuffer -= count * 8;
                return;
            }

            count -= bufferedBytes;
            _bitBuffer = 0;
            _bitsInBuffer = 0;

            if (count > _data.Length - _bytePos)
            {
                _bytePos = _data.Length;
                _endOfPacket = true;
                return;
            }

            _bytePos += count;
            return;
        }

        for (var i = 0; i < count; i++)
            _ = ReadBits(8);
    }

    /// <summary>Reads a Vorbis 32-bit custom float (Section 9.2.2 <c>float32_unpack</c>).</summary>
    public float ReadVorbisFloat32()
    {
        var raw = ReadBits(32);
        var mantissa = (int)(raw & 0x1FFFFFu);
        var sign = raw & 0x80000000u;
        var exponent = (int)((raw & 0x7FE00000u) >> 21);
        if (sign != 0)
            mantissa = -mantissa;
        return MathF.ScaleB(mantissa, exponent - 788);
    }

    /// <summary>Vorbis I <c>ilog(x)</c>: number of bits required to represent positive integer <paramref name="value"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ILog(int value)
    {
        if (value <= 0)
            return 0;
        return 32 - BitOperations.LeadingZeroCount((uint)value);
    }

    /// <summary>Reverses the lowest <paramref name="bitCount"/> bits of <paramref name="value"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ReverseBits(uint value, int bitCount)
    {
        var reversed = 0u;
        for (var i = 0; i < bitCount; i++)
        {
            reversed = (reversed << 1) | (value & 1u);
            value >>= 1;
        }
        return reversed;
    }
}
