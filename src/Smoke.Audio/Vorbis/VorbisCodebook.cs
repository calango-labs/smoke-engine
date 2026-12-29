using System.Runtime.CompilerServices;

namespace Smoke.Audio.Vorbis;

/// <summary>
/// Vorbis I Huffman + VQ codebook (Section 3.2). Uses a fast LSB-first lookup table for short codewords
/// and a compact flat binary tree for longer codewords with zero allocations during decoding.
/// </summary>
internal sealed class VorbisCodebook
{
    private const uint SyncPattern = 0x564342u; // "BCV"
    private const int FastBits = 10;
    private const int FastSize = 1 << FastBits;
    private const int FastMask = FastSize - 1;
    private const int MaxEntries = 1 << 20;
    private const int MaxPrecomputedVqFloats = 65536;

    // Fast lookup table: entry >= 0 encodes (symbol | (bitLength << 24)); -1 means consult tree.
    private readonly int[] _fastTable;
    // Flat binary tree for codewords longer than FastBits:
    // Positive values are child node indices; negative values are ~(symbol).
    private readonly int[] _treeLeft;
    private readonly int[] _treeRight;
    private readonly int _singleEntry;
    private readonly bool _isSingleEntry;

    // VQ lookup state.
    private readonly int _lookupType;
    private readonly float[]? _vqTable;
    private readonly ushort[]? _multiplicands;
    private readonly int _lookupValues;
    private readonly float _minValue;
    private readonly float _deltaValue;
    private readonly bool _sequenceP;

    public int Dimensions { get; }
    public int Entries { get; }

    private VorbisCodebook(
        int dimensions,
        int entries,
        int[] fastTable,
        int[] treeLeft,
        int[] treeRight,
        bool isSingleEntry,
        int singleEntry,
        int lookupType,
        float[]? vqTable,
        ushort[]? multiplicands,
        int lookupValues,
        float minValue,
        float deltaValue,
        bool sequenceP)
    {
        Dimensions = dimensions;
        Entries = entries;
        _fastTable = fastTable;
        _treeLeft = treeLeft;
        _treeRight = treeRight;
        _isSingleEntry = isSingleEntry;
        _singleEntry = singleEntry;
        _lookupType = lookupType;
        _vqTable = vqTable;
        _multiplicands = multiplicands;
        _lookupValues = lookupValues;
        _minValue = minValue;
        _deltaValue = deltaValue;
        _sequenceP = sequenceP;
    }

    public static VorbisCodebook Parse(ref VorbisBitReader reader)
    {
        if (reader.ReadBits(24) != SyncPattern)
            throw new InvalidDataException("Invalid Vorbis codebook sync pattern.");

        var dimensions = (int)reader.ReadBits(16);
        var entries = (int)reader.ReadBits(24);
        if (dimensions <= 0 || entries <= 0 || entries > MaxEntries)
            throw new InvalidDataException($"Invalid Vorbis codebook dimensions ({dimensions}) or entries ({entries}).");

        var lengths = new byte[entries];
        var ordered = reader.ReadBit() != 0;
        var usedCount = 0;
        var lastUsedEntry = -1;

        if (!ordered)
        {
            var sparse = reader.ReadBit() != 0;
            for (var i = 0; i < entries; i++)
            {
                if (sparse)
                {
                    if (reader.ReadBit() != 0)
                    {
                        var len = (byte)(reader.ReadBits(5) + 1);
                        lengths[i] = len;
                        usedCount++;
                        lastUsedEntry = i;
                    }
                }
                else
                {
                    var len = (byte)(reader.ReadBits(5) + 1);
                    lengths[i] = len;
                    usedCount++;
                    lastUsedEntry = i;
                }
            }
        }
        else
        {
            var currentEntry = 0;
            var currentLength = (int)reader.ReadBits(5) + 1;
            while (currentEntry < entries)
            {
                var bits = VorbisBitReader.ILog(entries - currentEntry);
                var count = (int)reader.ReadBits(bits);
                if (count < 0 || currentEntry + count > entries || currentLength > 32)
                    throw new InvalidDataException("Invalid ordered Vorbis codebook codeword length run.");

                for (var i = 0; i < count; i++)
                {
                    lengths[currentEntry] = (byte)currentLength;
                    usedCount++;
                    lastUsedEntry = currentEntry;
                    currentEntry++;
                }
                currentLength++;
            }
        }

        if (reader.IsEndOfPacket)
            throw new InvalidDataException("Unexpected end of Vorbis setup packet while reading codebook lengths.");

        BuildHuffmanTables(lengths, usedCount, lastUsedEntry, out var fastTable, out var treeLeft, out var treeRight, out var isSingleEntry, out var singleEntry);

        var lookupType = (int)reader.ReadBits(4);
        if (lookupType > 2)
            throw new InvalidDataException($"Unsupported Vorbis codebook lookup type {lookupType}.");

        float[]? vqTable = null;
        ushort[]? multiplicands = null;
        var lookupValues = 0;
        var minValue = 0f;
        var deltaValue = 0f;
        var sequenceP = false;

        if (lookupType is 1 or 2)
        {
            minValue = reader.ReadVorbisFloat32();
            deltaValue = reader.ReadVorbisFloat32();
            var valueBits = (int)reader.ReadBits(4) + 1;
            sequenceP = reader.ReadBit() != 0;

            lookupValues = lookupType == 1
                ? ComputeLookup1Values(entries, dimensions)
                : checked(entries * dimensions);

            if (lookupValues <= 0 || lookupValues > MaxEntries * 8)
                throw new InvalidDataException("Invalid Vorbis codebook VQ lookup value count.");

            multiplicands = new ushort[lookupValues];
            for (var i = 0; i < lookupValues; i++)
                multiplicands[i] = (ushort)reader.ReadBits(valueBits);

            if (reader.IsEndOfPacket)
                throw new InvalidDataException("Unexpected end of Vorbis setup packet while reading VQ multiplicands.");

            var totalFloats = (long)entries * dimensions;
            if (lookupType == 2 || totalFloats <= MaxPrecomputedVqFloats)
            {
                vqTable = new float[totalFloats];
                if (lookupType == 1)
                {
                    for (var e = 0; e < entries; e++)
                    {
                        if (lengths[e] == 0)
                            continue;
                        var last = 0f;
                        var indexDivisor = 1;
                        var baseIdx = e * dimensions;
                        for (var d = 0; d < dimensions; d++)
                        {
                            var offset = (e / indexDivisor) % lookupValues;
                            var val = multiplicands[offset] * deltaValue + minValue + last;
                            if (sequenceP)
                                last = val;
                            vqTable[baseIdx + d] = val;
                            indexDivisor *= lookupValues;
                        }
                    }
                }
                else
                {
                    for (var e = 0; e < entries; e++)
                    {
                        if (lengths[e] == 0)
                            continue;
                        var last = 0f;
                        var baseIdx = e * dimensions;
                        for (var d = 0; d < dimensions; d++)
                        {
                            var val = multiplicands[baseIdx + d] * deltaValue + minValue + last;
                            if (sequenceP)
                                last = val;
                            vqTable[baseIdx + d] = val;
                        }
                    }
                }

                // Release multiplicands when fully precomputed.
                multiplicands = null;
            }
        }

        return new VorbisCodebook(
            dimensions,
            entries,
            fastTable,
            treeLeft,
            treeRight,
            isSingleEntry,
            singleEntry,
            lookupType,
            vqTable,
            multiplicands,
            lookupValues,
            minValue,
            deltaValue,
            sequenceP);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int DecodeScalar(ref VorbisBitReader reader)
    {
        if (_isSingleEntry)
        {
            // Single-entry Vorbis codebooks still consume 1 bit if length == 1, or 0 if unused.
            _ = reader.ReadBit();
            return _singleEntry;
        }

        var peek = (int)(reader.PeekBits(FastBits) & FastMask);
        var fast = _fastTable[peek];
        if (fast >= 0)
        {
            var len = fast >> 24;
            reader.AdvanceBits(len);
            return fast & 0x00FFFFFF;
        }

        // Slow path: walk flat binary tree bit-by-bit.
        var node = 0;
        while (node >= 0)
        {
            if (reader.IsEndOfPacket)
                return -1;
            var bit = reader.ReadBit();
            node = bit == 0 ? _treeLeft[node] : _treeRight[node];
        }

        var symbol = ~node;
        return symbol == int.MaxValue ? -1 : symbol;
    }

    /// <summary>Decodes one VQ vector and adds it sequentially into <paramref name="dest"/> starting at <paramref name="offset"/>.</summary>
    public bool DecodeVqAdd(ref VorbisBitReader reader, Span<float> dest, int offset)
    {
        var entry = DecodeScalar(ref reader);
        if (entry < 0 || reader.IsEndOfPacket)
            return false;

        if (_vqTable is not null)
        {
            var baseIdx = entry * Dimensions;
            var count = Math.Min(Dimensions, dest.Length - offset);
            for (var d = 0; d < count; d++)
                dest[offset + d] += _vqTable[baseIdx + d];
            return true;
        }

        if (_multiplicands is not null && _lookupType == 1)
        {
            var last = 0f;
            var indexDivisor = 1;
            var count = Math.Min(Dimensions, dest.Length - offset);
            for (var d = 0; d < count; d++)
            {
                var mIdx = (entry / indexDivisor) % _lookupValues;
                var val = _multiplicands[mIdx] * _deltaValue + _minValue + last;
                if (_sequenceP)
                    last = val;
                dest[offset + d] += val;
                indexDivisor *= _lookupValues;
            }
            return true;
        }

        return false;
    }

    /// <summary>Decodes one VQ vector and adds it with stride <paramref name="step"/> (for Residue Type 0).</summary>
    public bool DecodeVqAddStrided(ref VorbisBitReader reader, Span<float> dest, int offset, int step)
    {
        var entry = DecodeScalar(ref reader);
        if (entry < 0 || reader.IsEndOfPacket)
            return false;

        if (_vqTable is not null)
        {
            var baseIdx = entry * Dimensions;
            for (var d = 0; d < Dimensions; d++)
                dest[offset + d * step] += _vqTable[baseIdx + d];
            return true;
        }

        if (_multiplicands is not null && _lookupType == 1)
        {
            var last = 0f;
            var indexDivisor = 1;
            for (var d = 0; d < Dimensions; d++)
            {
                var mIdx = (entry / indexDivisor) % _lookupValues;
                var val = _multiplicands[mIdx] * _deltaValue + _minValue + last;
                if (_sequenceP)
                    last = val;
                dest[offset + d * step] += val;
                indexDivisor *= _lookupValues;
            }
            return true;
        }

        return false;
    }

    /// <summary>Decodes one VQ vector interleaved across channels (for Residue Type 2).</summary>
    public bool DecodeVqAddInterleaved(ref VorbisBitReader reader, float[][] channels, int channelCount, ref int ch, ref int offset)
    {
        var entry = DecodeScalar(ref reader);
        if (entry < 0 || reader.IsEndOfPacket)
            return false;

        if (_vqTable is not null)
        {
            var baseIdx = entry * Dimensions;
            for (var d = 0; d < Dimensions; d++)
            {
                channels[ch][offset] += _vqTable[baseIdx + d];
                if (++ch == channelCount)
                {
                    ch = 0;
                    offset++;
                }
            }
            return true;
        }

        if (_multiplicands is not null && _lookupType == 1)
        {
            var last = 0f;
            var indexDivisor = 1;
            for (var d = 0; d < Dimensions; d++)
            {
                var mIdx = (entry / indexDivisor) % _lookupValues;
                var val = _multiplicands[mIdx] * _deltaValue + _minValue + last;
                if (_sequenceP)
                    last = val;
                channels[ch][offset] += val;
                if (++ch == channelCount)
                {
                    ch = 0;
                    offset++;
                }
                indexDivisor *= _lookupValues;
            }
            return true;
        }

        return false;
    }

    private static void BuildHuffmanTables(
        byte[] lengths,
        int usedCount,
        int lastUsedEntry,
        out int[] fastTable,
        out int[] treeLeft,
        out int[] treeRight,
        out bool isSingleEntry,
        out int singleEntry)
    {
        fastTable = new int[FastSize];
        Array.Fill(fastTable, -1);

        if (usedCount == 0)
        {
            treeLeft = [~int.MaxValue];
            treeRight = [~int.MaxValue];
            isSingleEntry = false;
            singleEntry = 0;
            return;
        }

        if (usedCount == 1)
        {
            if (lengths[lastUsedEntry] != 1)
                throw new InvalidDataException("Invalid single-entry Vorbis Huffman codebook.");

            treeLeft = [~lastUsedEntry];
            treeRight = [~lastUsedEntry];
            isSingleEntry = true;
            singleEntry = lastUsedEntry;
            return;
        }

        isSingleEntry = false;
        singleEntry = 0;

        // Standard Vorbis I canonical codeword assignment (greedy leftmost available prefix).
        Span<uint> marker = stackalloc uint[33];
        marker.Clear();

        var treeCap = Math.Max(64, usedCount * 2);
        var left = new int[treeCap];
        var right = new int[treeCap];
        left[0] = ~int.MaxValue;
        right[0] = ~int.MaxValue;
        var nodeCount = 1;

        for (var i = 0; i < lengths.Length; i++)
        {
            var len = lengths[i];
            if (len == 0)
                continue;
            if (len > 32)
                throw new InvalidDataException($"Vorbis Huffman codeword length {len} exceeds 32 bits.");

            var codeword = marker[len];
            if (len < 32 && (codeword >> len) != 0)
                throw new InvalidDataException("Overspecified Vorbis Huffman tree.");

            var entry = codeword;
            // Update markers for lengths <= len.
            for (var j = len; j > 0; j--)
            {
                if ((marker[j] & 1u) != 0)
                {
                    marker[j] = j == 1 ? marker[1] + 1u : marker[j - 1] << 1;
                    break;
                }
                marker[j]++;
            }

            // Propagate carry to longer lengths.
            for (var j = len + 1; j <= 32; j++)
            {
                if ((marker[j] >> 1) == entry)
                {
                    entry = marker[j];
                    marker[j] = marker[j - 1] << 1;
                }
                else
                {
                    break;
                }
            }

            // Reverse bits for LSB-first reading.
            var reversed = VorbisBitReader.ReverseBits(codeword, len);

            if (len <= FastBits)
            {
                var packed = i | (len << 24);
                var step = 1 << len;
                for (var idx = (int)reversed; idx < FastSize; idx += step)
                    fastTable[idx] = packed;
            }
            else
            {
                var node = 0;
                for (var b = 0; b < len - 1; b++)
                {
                    var bit = (reversed >> b) & 1u;
                    ref var child = ref (bit == 0 ? ref left[node] : ref right[node]);
                    if (child < 0)
                    {
                        if (nodeCount >= left.Length)
                        {
                            var newCap = left.Length * 2;
                            Array.Resize(ref left, newCap);
                            Array.Resize(ref right, newCap);
                        }
                        var newNode = nodeCount++;
                        left[newNode] = ~int.MaxValue;
                        right[newNode] = ~int.MaxValue;
                        child = newNode;
                    }
                    node = child;
                }

                var lastBit = (reversed >> (len - 1)) & 1u;
                if (lastBit == 0)
                    left[node] = ~i;
                else
                    right[node] = ~i;
            }
        }

        // Verify tree is not underpopulated (all markers must have reached 2^len).
        for (var j = 1; j <= 32; j++)
        {
            if ((marker[j] & (0xFFFFFFFFu >> (32 - j))) != 0)
                throw new InvalidDataException("Underpopulated Vorbis Huffman tree.");
        }

        Array.Resize(ref left, nodeCount);
        Array.Resize(ref right, nodeCount);
        treeLeft = left;
        treeRight = right;
    }

    private static int ComputeLookup1Values(int entries, int dimensions)
    {
        var r = (int)Math.Floor(Math.Pow(entries, 1.0 / dimensions));
        while (PowChecked(r + 1, dimensions) <= entries)
            r++;
        while (PowChecked(r, dimensions) > entries && r > 0)
            r--;
        return r;
    }

    private static long PowChecked(int b, int exp)
    {
        long result = 1;
        for (var i = 0; i < exp; i++)
        {
            result *= b;
            if (result > int.MaxValue)
                return long.MaxValue;
        }
        return result;
    }
}
