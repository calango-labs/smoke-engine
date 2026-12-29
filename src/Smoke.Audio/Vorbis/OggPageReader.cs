using System.Buffers.Binary;

namespace Smoke.Audio.Vorbis;

/// <summary>
/// RFC 3533 Ogg container page/packet reader over <see cref="ReadOnlyMemory{T}"/> with zero steady-state allocations.
/// </summary>
internal sealed class OggPageReader
{
    private const uint CapturePattern = 0x5367674Fu; // "OggS" little-endian
    private const int MinPageHeaderSize = 27;
    private const int MaxPacketSize = 4 * 1024 * 1024;

    private static readonly uint[] CrcTable = BuildCrcTable();

    private readonly ReadOnlyMemory<byte> _data;
    private byte[] _packetBuffer;

    // Current Ogg page state.
    private int _nextPageOffset;
    private int _pageBodyOffset;
    private int _segmentTableOffset;
    private int _segmentCount;
    private int _segmentIndex;
    private int _bodyCursor;
    private byte _pageHeaderType;
    private long _pageGranulePosition;
    private uint _pageSerialNumber;
    private bool _hasPage;

    // Logical bitstream tracking.
    private bool _hasTargetSerial;
    private uint _targetSerial;
    private int _audioStartPageOffset;

    public OggPageReader(ReadOnlyMemory<byte> data)
    {
        _data = data;
        _packetBuffer = [];
        _nextPageOffset = 0;
        _audioStartPageOffset = 0;
    }

    public long CurrentPageGranulePosition => _pageGranulePosition;
    public bool IsCurrentPageEos => (_pageHeaderType & 0x04) != 0;
    public bool IsLastPacketOnPage => !_hasPage || _segmentIndex >= _segmentCount;
    public bool EndOfStream { get; private set; }

    /// <summary>Marks the current position as the start of audio packets (after the 3 Vorbis headers).</summary>
    public void MarkAudioStart()
    {
        if (_segmentIndex != _segmentCount)
            throw new InvalidDataException("Vorbis setup must end its page.");

        _audioStartPageOffset = _nextPageOffset;
        // Validate pages and grow continuation storage before the mixer reads its first block.
        while (TryReadNextPacket(out _, out _, out _, out _))
        {
            if (IsCurrentPageEos && IsLastPacketOnPage)
            {
                ResetToAudioStart();
                return;
            }
        }

        throw new InvalidDataException("Missing complete final Vorbis audio page.");
    }

    /// <summary>Resets reading back to the first audio page with zero allocations.</summary>
    public void ResetToAudioStart()
    {
        _nextPageOffset = _audioStartPageOffset;
        _hasPage = false;
        _segmentIndex = 0;
        _segmentCount = 0;
        _bodyCursor = 0;
        _pageHeaderType = 0;
        _pageGranulePosition = -1;
        EndOfStream = false;
    }

    /// <summary>
    /// Reads the next complete logical packet belonging to the Vorbis bitstream.
    /// Single-page packets return a direct zero-copy slice; multi-page packets assemble into a pre-allocated buffer.
    /// </summary>
    public bool TryReadNextPacket(out ReadOnlySpan<byte> packet, out bool packetEndsPage, out long pageGranulePosition, out bool isEosPage)
    {
        packet = default;
        packetEndsPage = false;
        pageGranulePosition = -1;
        isEosPage = false;

        if (EndOfStream)
            return false;

        var span = _data.Span;

        // Advance to next page if needed.
        while (!_hasPage || _segmentIndex >= _segmentCount)
        {
            if (!TryReadNextPage(span))
            {
                EndOfStream = true;
                return false;
            }

            // Skip continuation fragments if we're starting a fresh packet after a reset/seek.
            if ((_pageHeaderType & 0x01) != 0)
            {
                while (_segmentIndex < _segmentCount)
                {
                    var segLen = span[_segmentTableOffset + _segmentIndex++];
                    _bodyCursor += segLen;
                    if (segLen < 255)
                        break;
                }
            }
        }

        // Fast path: check if packet completes within the current page.
        var startBodyCursor = _bodyCursor;
        var packetLength = 0;
        var continued = false;

        while (_segmentIndex < _segmentCount)
        {
            var segLen = span[_segmentTableOffset + _segmentIndex++];
            packetLength += segLen;
            _bodyCursor += segLen;
            if (segLen < 255)
            {
                continued = false;
                break;
            }
            continued = true;
        }

        if (!continued)
        {
            packet = span.Slice(_pageBodyOffset + startBodyCursor, packetLength);
            packetEndsPage = _segmentIndex >= _segmentCount;
            pageGranulePosition = _pageGranulePosition;
            isEosPage = (_pageHeaderType & 0x04) != 0;
            if (packetEndsPage && isEosPage)
                EndOfStream = true;
            return true;
        }

        // Multi-page packet: copy first fragment into reusable scratch buffer.
        EnsurePacketBufferCapacity(packetLength);
        span.Slice(_pageBodyOffset + startBodyCursor, packetLength).CopyTo(_packetBuffer);
        var totalLength = packetLength;

        while (continued)
        {
            if (!TryReadNextPage(span))
            {
                EndOfStream = true;
                return false;
            }

            if ((_pageHeaderType & 0x01) == 0)
                throw new InvalidDataException("Expected Ogg continuation page flag for multi-page packet.");

            var fragStart = _bodyCursor;
            var fragLen = 0;
            continued = false;
            while (_segmentIndex < _segmentCount)
            {
                var segLen = span[_segmentTableOffset + _segmentIndex++];
                fragLen += segLen;
                _bodyCursor += segLen;
                if (segLen < 255)
                {
                    continued = false;
                    break;
                }
                continued = true;
            }

            if (totalLength + fragLen > MaxPacketSize)
                throw new InvalidDataException("Ogg packet exceeds maximum supported size.");

            EnsurePacketBufferCapacity(totalLength + fragLen);
            span.Slice(_pageBodyOffset + fragStart, fragLen).CopyTo(_packetBuffer.AsSpan(totalLength));
            totalLength += fragLen;
        }

        packet = _packetBuffer.AsSpan(0, totalLength);
        packetEndsPage = _segmentIndex >= _segmentCount;
        pageGranulePosition = _pageGranulePosition;
        isEosPage = (_pageHeaderType & 0x04) != 0;
        if (packetEndsPage && isEosPage)
            EndOfStream = true;
        return true;
    }

    private void EnsurePacketBufferCapacity(int required)
    {
        if (required <= _packetBuffer.Length)
            return;

        var newSize = Math.Max(256, _packetBuffer.Length);
        while (newSize < required)
            newSize = Math.Min(MaxPacketSize, newSize * 2);

        Array.Resize(ref _packetBuffer, newSize);
    }

    private bool TryReadNextPage(ReadOnlySpan<byte> span)
    {
        while (_nextPageOffset < span.Length)
        {
            if (span.Length - _nextPageOffset < MinPageHeaderSize)
                return false;

            var header = span.Slice(_nextPageOffset, MinPageHeaderSize);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != CapturePattern)
                throw new InvalidDataException("Invalid Ogg page capture pattern (expected 'OggS').");

            var version = header[4];
            if (version != 0)
                throw new InvalidDataException($"Unsupported Ogg page version {version}.");

            var headerType = header[5];
            var granule = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(6, 8));
            var serial = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(14, 4));
            var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(22, 4));
            var segmentCount = header[26];

            var segTableOffset = _nextPageOffset + MinPageHeaderSize;
            var bodyOffset = segTableOffset + segmentCount;
            if (bodyOffset > span.Length)
                throw new InvalidDataException("Ogg page segment table is truncated.");

            var bodyLength = 0;
            for (var i = 0; i < segmentCount; i++)
                bodyLength += span[segTableOffset + i];

            var pageEnd = bodyOffset + bodyLength;
            if (pageEnd > span.Length)
                throw new InvalidDataException("Ogg page payload is truncated.");

            var pageSpan = span.Slice(_nextPageOffset, pageEnd - _nextPageOffset);
            var actualCrc = ComputeOggCrc32(pageSpan);
            if (actualCrc != expectedCrc)
                throw new InvalidDataException($"Ogg page CRC32 mismatch (expected 0x{expectedCrc:X8}, got 0x{actualCrc:X8}).");

            _nextPageOffset = pageEnd;

            if (!_hasTargetSerial)
            {
                _targetSerial = serial;
                _hasTargetSerial = true;
            }
            else if (serial != _targetSerial)
            {
                // Ignore interleaved pages belonging to other logical bitstreams.
                continue;
            }

            _pageHeaderType = headerType;
            _pageGranulePosition = granule;
            _pageSerialNumber = serial;
            _segmentTableOffset = segTableOffset;
            _segmentCount = segmentCount;
            _segmentIndex = 0;
            _pageBodyOffset = bodyOffset;
            _bodyCursor = 0;
            _hasPage = true;
            return true;
        }

        _hasPage = false;
        return false;
    }

    internal static uint ComputeOggCrc32(ReadOnlySpan<byte> page)
    {
        var crc = 0u;
        for (var i = 0; i < page.Length; i++)
        {
            // CRC field at bytes 22..25 is treated as zero during calculation.
            var b = (uint)(i is >= 22 and < 26 ? 0 : page[i]);
            crc = (crc << 8) ^ CrcTable[((crc >> 24) & 0xFFu) ^ b];
        }
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        const uint polynomial = 0x04C11DB7u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var r = i << 24;
            for (var bit = 0; bit < 8; bit++)
                r = (r & 0x80000000u) != 0 ? (r << 1) ^ polynomial : r << 1;
            table[i] = r;
        }
        return table;
    }
}
