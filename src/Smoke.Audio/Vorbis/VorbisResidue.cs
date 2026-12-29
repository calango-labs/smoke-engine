namespace Smoke.Audio.Vorbis;

/// <summary>
/// Vorbis I Residue Types 0, 1, and 2 configuration and zero-allocation packet decoding (Section 8).
/// </summary>
internal sealed class VorbisResidue
{
    public int ResidueType { get; }
    public int Begin { get; }
    public int End { get; }
    public int PartitionSize { get; }
    public int Classifications { get; }
    public int Classbook { get; }

    private readonly byte[] _cascade;
    private readonly short[,] _books; // [classifications, 8]

    private VorbisResidue(
        int residueType,
        int begin,
        int end,
        int partitionSize,
        int classifications,
        int classbook,
        byte[] cascade,
        short[,] books)
    {
        ResidueType = residueType;
        Begin = begin;
        End = end;
        PartitionSize = partitionSize;
        Classifications = classifications;
        Classbook = classbook;
        _cascade = cascade;
        _books = books;
    }

    public static VorbisResidue Parse(ref VorbisBitReader reader, int codebookCount)
    {
        var residueType = (int)reader.ReadBits(16);
        if (residueType is < 0 or > 2)
            throw new InvalidDataException($"Unsupported Vorbis residue type {residueType}.");

        var begin = (int)reader.ReadBits(24);
        var end = (int)reader.ReadBits(24);
        var partitionSize = (int)reader.ReadBits(24) + 1;
        var classifications = (int)reader.ReadBits(6) + 1;
        var classbook = (int)reader.ReadBits(8);

        if (classbook >= codebookCount || begin < 0 || end < begin || partitionSize <= 0)
            throw new InvalidDataException("Invalid Vorbis residue header parameters.");

        var cascade = new byte[classifications];
        for (var i = 0; i < classifications; i++)
        {
            var lowBits = (int)reader.ReadBits(3);
            var highBits = reader.ReadBit() != 0 ? (int)reader.ReadBits(5) : 0;
            cascade[i] = (byte)((highBits << 3) | lowBits);
        }

        var books = new short[classifications, 8];
        for (var i = 0; i < classifications; i++)
        {
            for (var j = 0; j < 8; j++)
            {
                if ((cascade[i] & (1 << j)) != 0)
                {
                    var book = (short)reader.ReadBits(8);
                    if (book >= codebookCount)
                        throw new InvalidDataException("Vorbis residue book index out of range.");
                    books[i, j] = book;
                }
                else
                {
                    books[i, j] = -1;
                }
            }
        }

        return new VorbisResidue(residueType, begin, end, partitionSize, classifications, classbook, cascade, books);
    }

    /// <summary>
    /// Decodes residue vectors into <paramref name="submapChannels"/> (each length <paramref name="n"/>).
    /// Zero allocations: uses pre-allocated <paramref name="classificationsScratch"/>.
    /// </summary>
    public void Decode(
        ref VorbisBitReader reader,
        VorbisCodebook[] codebooks,
        float[][] submapChannels,
        bool[] doNotDecode,
        int channelCount,
        int n,
        int[][] classificationsScratch)
    {
        for (var ch = 0; ch < channelCount; ch++)
            submapChannels[ch].AsSpan(0, n).Clear();

        if (ResidueType == 2)
        {
            var anyActive = false;
            for (var ch = 0; ch < channelCount; ch++)
            {
                if (!doNotDecode[ch])
                {
                    anyActive = true;
                    break;
                }
            }

            if (!anyActive)
                return;

            DecodeType2(ref reader, codebooks, submapChannels, channelCount, n, classificationsScratch[0]);
            return;
        }

        DecodeType0Or1(ref reader, codebooks, submapChannels, doNotDecode, channelCount, n, classificationsScratch);
    }

    private void DecodeType0Or1(
        ref VorbisBitReader reader,
        VorbisCodebook[] codebooks,
        float[][] submapChannels,
        bool[] doNotDecode,
        int channelCount,
        int n,
        int[][] classificationsScratch)
    {
        var actualEnd = Math.Min(End, n);
        var actualBegin = Math.Min(Begin, actualEnd);
        var nToRead = actualEnd - actualBegin;
        var partVals = nToRead / PartitionSize;
        if (partVals <= 0)
            return;

        var classBook = codebooks[Classbook];
        var classwordsPerCodeword = classBook.Dimensions;
        if (classwordsPerCodeword <= 0)
            return;

        for (var pass = 0; pass < 8; pass++)
        {
            var partitionCount = 0;
            while (partitionCount < partVals)
            {
                if (pass == 0)
                {
                    for (var ch = 0; ch < channelCount; ch++)
                    {
                        if (doNotDecode[ch])
                            continue;

                        var temp = classBook.DecodeScalar(ref reader);
                        if (temp < 0 || reader.IsEndOfPacket)
                            return;

                        var clsBuf = classificationsScratch[ch];
                        for (var c = classwordsPerCodeword - 1; c >= 0; c--)
                        {
                            var idx = partitionCount + c;
                            if (idx < partVals)
                                clsBuf[idx] = temp % Classifications;
                            temp /= Classifications;
                        }
                    }
                }

                for (var k = 0; k < classwordsPerCodeword && partitionCount < partVals; k++, partitionCount++)
                {
                    var offset = actualBegin + partitionCount * PartitionSize;
                    for (var ch = 0; ch < channelCount; ch++)
                    {
                        if (doNotDecode[ch])
                            continue;

                        var vqClass = classificationsScratch[ch][partitionCount];
                        var vqBookIdx = _books[vqClass, pass];
                        if (vqBookIdx < 0)
                            continue;

                        var vqBook = codebooks[vqBookIdx];
                        var channelSpan = submapChannels[ch].AsSpan(0, n);

                        if (ResidueType == 0)
                        {
                            var step = PartitionSize / vqBook.Dimensions;
                            for (var s = 0; s < step; s++)
                            {
                                if (!vqBook.DecodeVqAddStrided(ref reader, channelSpan, offset + s, step))
                                    return;
                            }
                        }
                        else
                        {
                            var pos = offset;
                            var endPos = offset + PartitionSize;
                            while (pos < endPos)
                            {
                                if (!vqBook.DecodeVqAdd(ref reader, channelSpan, pos))
                                    return;
                                pos += vqBook.Dimensions;
                            }
                        }
                    }
                }
            }
        }
    }

    private void DecodeType2(
        ref VorbisBitReader reader,
        VorbisCodebook[] codebooks,
        float[][] submapChannels,
        int channelCount,
        int n,
        int[] classificationsScratch)
    {
        var actualEnd = Math.Min(End, n * channelCount);
        var actualBegin = Math.Min(Begin, actualEnd);
        var nToRead = actualEnd - actualBegin;
        var partVals = nToRead / PartitionSize;
        if (partVals <= 0)
            return;

        var classBook = codebooks[Classbook];
        var classwordsPerCodeword = classBook.Dimensions;
        if (classwordsPerCodeword <= 0)
            return;

        for (var pass = 0; pass < 8; pass++)
        {
            var partitionCount = 0;
            while (partitionCount < partVals)
            {
                if (pass == 0)
                {
                    var temp = classBook.DecodeScalar(ref reader);
                    if (temp < 0 || reader.IsEndOfPacket)
                        return;

                    for (var c = classwordsPerCodeword - 1; c >= 0; c--)
                    {
                        var idx = partitionCount + c;
                        if (idx < partVals)
                            classificationsScratch[idx] = temp % Classifications;
                        temp /= Classifications;
                    }
                }

                for (var k = 0; k < classwordsPerCodeword && partitionCount < partVals; k++, partitionCount++)
                {
                    var vqClass = classificationsScratch[partitionCount];
                    var vqBookIdx = _books[vqClass, pass];
                    if (vqBookIdx < 0)
                        continue;

                    var vqBook = codebooks[vqBookIdx];
                    var interleavedPos = actualBegin + partitionCount * PartitionSize;
                    var endPos = interleavedPos + PartitionSize;
                    var ch = interleavedPos % channelCount;
                    var sampleOffset = interleavedPos / channelCount;

                    while (interleavedPos < endPos)
                    {
                        if (!vqBook.DecodeVqAddInterleaved(ref reader, submapChannels, channelCount, ref ch, ref sampleOffset))
                            return;
                        interleavedPos += vqBook.Dimensions;
                    }
                }
            }
        }
    }
}
