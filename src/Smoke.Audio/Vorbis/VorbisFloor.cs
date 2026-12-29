namespace Smoke.Audio.Vorbis;

/// <summary>
/// Vorbis I Floor 0 and Floor 1 configuration and zero-allocation packet synthesis (Sections 6 &amp; 7).
/// </summary>
internal sealed class VorbisFloor
{
    public const int MaxFloor1Values = 65;

    // Exact 256-entry FLOOR1_fromdB_LOOKUP table from the Vorbis I specification (Section 7.2.4).
    private static readonly float[] InverseDbTable =
    [
        1.0649863e-07f, 1.1341951e-07f, 1.2079015e-07f, 1.2863978e-07f,
        1.3699951e-07f, 1.4590251e-07f, 1.5538408e-07f, 1.6548181e-07f,
        1.7623575e-07f, 1.8768855e-07f, 1.9988561e-07f, 2.1287530e-07f,
        2.2670913e-07f, 2.4144197e-07f, 2.5713223e-07f, 2.7384213e-07f,
        2.9163793e-07f, 3.1059021e-07f, 3.3077411e-07f, 3.5226968e-07f,
        3.7516214e-07f, 3.9954229e-07f, 4.2550680e-07f, 4.5315863e-07f,
        4.8260743e-07f, 5.1396998e-07f, 5.4737065e-07f, 5.8294187e-07f,
        6.2082472e-07f, 6.6116941e-07f, 7.0413592e-07f, 7.4989464e-07f,
        7.9862701e-07f, 8.5052630e-07f, 9.0579828e-07f, 9.6466216e-07f,
        1.0273513e-06f, 1.0941144e-06f, 1.1652161e-06f, 1.2409384e-06f,
        1.3215816e-06f, 1.4074654e-06f, 1.4989305e-06f, 1.5963394e-06f,
        1.7000785e-06f, 1.8105592e-06f, 1.9282195e-06f, 2.0535261e-06f,
        2.1869758e-06f, 2.3290978e-06f, 2.4804557e-06f, 2.6416497e-06f,
        2.8133190e-06f, 2.9961443e-06f, 3.1908506e-06f, 3.3982101e-06f,
        3.6190449e-06f, 3.8542308e-06f, 4.1047004e-06f, 4.3714470e-06f,
        4.6555282e-06f, 4.9580707e-06f, 5.2802740e-06f, 5.6234160e-06f,
        5.9888572e-06f, 6.3780469e-06f, 6.7925283e-06f, 7.2339451e-06f,
        7.7040476e-06f, 8.2047000e-06f, 8.7378876e-06f, 9.3057248e-06f,
        9.9104632e-06f, 1.0554501e-05f, 1.1240392e-05f, 1.1970856e-05f,
        1.2748789e-05f, 1.3577278e-05f, 1.4459606e-05f, 1.5399272e-05f,
        1.6400004e-05f, 1.7465768e-05f, 1.8600792e-05f, 1.9809576e-05f,
        2.1096914e-05f, 2.2467911e-05f, 2.3928002e-05f, 2.5482978e-05f,
        2.7139006e-05f, 2.8902651e-05f, 3.0780908e-05f, 3.2781225e-05f,
        3.4911534e-05f, 3.7180282e-05f, 3.9596466e-05f, 4.2169667e-05f,
        4.4910090e-05f, 4.7828601e-05f, 5.0936773e-05f, 5.4246931e-05f,
        5.7772202e-05f, 6.1526565e-05f, 6.5524908e-05f, 6.9783085e-05f,
        7.4317983e-05f, 7.9147585e-05f, 8.4291040e-05f, 8.9768747e-05f,
        9.5602426e-05f, 0.00010181521f, 0.00010843174f, 0.00011547824f,
        0.00012298267f, 0.00013097477f, 0.00013948625f, 0.00014855085f,
        0.00015820453f, 0.00016848555f, 0.00017943469f, 0.00019109536f,
        0.00020351382f, 0.00021673929f, 0.00023082423f, 0.00024582449f,
        0.00026179955f, 0.00027881276f, 0.00029693158f, 0.00031622787f,
        0.00033677814f, 0.00035866388f, 0.00038197188f, 0.00040679456f,
        0.00043323036f, 0.00046138411f, 0.00049136745f, 0.00052329927f,
        0.00055730621f, 0.00059352311f, 0.00063209358f, 0.00067317058f,
        0.00071691700f, 0.00076350630f, 0.00081312324f, 0.00086596457f,
        0.00092223983f, 0.00098217216f, 0.0010459992f, 0.0011139742f,
        0.0011863665f, 0.0012634633f, 0.0013455702f, 0.0014330129f,
        0.0015261382f, 0.0016253153f, 0.0017309374f, 0.0018434235f,
        0.0019632195f, 0.0020908006f, 0.0022266726f, 0.0023713743f,
        0.0025254795f, 0.0026895994f, 0.0028643847f, 0.0030505286f,
        0.0032487691f, 0.0034598925f, 0.0036847358f, 0.0039241906f,
        0.0041792066f, 0.0044507950f, 0.0047400328f, 0.0050480668f,
        0.0053761186f, 0.0057254891f, 0.0060975636f, 0.0064938176f,
        0.0069158225f, 0.0073652516f, 0.0078438871f, 0.0083536271f,
        0.0088964928f, 0.009474637f, 0.010090352f, 0.010746080f,
        0.011444421f, 0.012188144f, 0.012980198f, 0.013823725f,
        0.014722068f, 0.015678791f, 0.016697687f, 0.017782797f,
        0.018938423f, 0.020169149f, 0.021479854f, 0.022875735f,
        0.024362330f, 0.025945531f, 0.027631618f, 0.029427276f,
        0.031339626f, 0.033376252f, 0.035545228f, 0.037855157f,
        0.040315199f, 0.042935108f, 0.045725273f, 0.048696758f,
        0.051861348f, 0.055231591f, 0.058820850f, 0.062643361f,
        0.066714279f, 0.071049749f, 0.075666962f, 0.080584227f,
        0.085821044f, 0.091398179f, 0.097337747f, 0.10366330f,
        0.11039993f, 0.11757434f, 0.12521498f, 0.13335215f,
        0.14201813f, 0.15124727f, 0.16107617f, 0.17154380f,
        0.18269168f, 0.19456402f, 0.20720788f, 0.22067342f,
        0.23501402f, 0.25028656f, 0.26655159f, 0.28387361f,
        0.30232132f, 0.32196786f, 0.34289114f, 0.36517414f,
        0.38890521f, 0.41417847f, 0.44109412f, 0.46975890f,
        0.50028648f, 0.53279791f, 0.56742212f, 0.60429640f,
        0.64356699f, 0.68538959f, 0.72993007f, 0.77736504f,
        0.82788260f, 0.88168307f, 0.9389798f, 1.0f
    ];

    private static readonly int[] Floor1Ranges = [256, 128, 86, 64];

    public int FloorType { get; }

    // Floor 1 fields.
    private readonly int _partitions;
    private readonly byte[] _partitionClassList = [];
    private readonly byte[] _classDimensions = [];
    private readonly byte[] _classSubclasses = [];
    private readonly byte[] _classMasterbooks = [];
    private readonly short[,] _subclassBooks = new short[0, 0];
    private readonly int _multiplier;
    private readonly int _range;
    private readonly int _rangeBits;
    private readonly int _values;
    private readonly int[] _xList = [];
    private readonly int[] _sortOrder = [];
    private readonly int[] _lowNeighbor = [];
    private readonly int[] _highNeighbor = [];

    // Floor 0 fields.
    private readonly int _order;
    private readonly int _rate;
    private readonly int _barkMapSize;
    private readonly int _ampBits;
    private readonly int _ampOffset;
    private readonly byte[] _bookList = [];

    private VorbisFloor(
        int partitions,
        byte[] partitionClassList,
        byte[] classDimensions,
        byte[] classSubclasses,
        byte[] classMasterbooks,
        short[,] subclassBooks,
        int multiplier,
        int range,
        int rangeBits,
        int values,
        int[] xList,
        int[] sortOrder,
        int[] lowNeighbor,
        int[] highNeighbor)
    {
        FloorType = 1;
        _partitions = partitions;
        _partitionClassList = partitionClassList;
        _classDimensions = classDimensions;
        _classSubclasses = classSubclasses;
        _classMasterbooks = classMasterbooks;
        _subclassBooks = subclassBooks;
        _multiplier = multiplier;
        _range = range;
        _rangeBits = rangeBits;
        _values = values;
        _xList = xList;
        _sortOrder = sortOrder;
        _lowNeighbor = lowNeighbor;
        _highNeighbor = highNeighbor;
    }

    private VorbisFloor(int order, int rate, int barkMapSize, int ampBits, int ampOffset, byte[] bookList)
    {
        FloorType = 0;
        _order = order;
        _rate = rate;
        _barkMapSize = barkMapSize;
        _ampBits = ampBits;
        _ampOffset = ampOffset;
        _bookList = bookList;
    }

    public static VorbisFloor Parse(ref VorbisBitReader reader, int codebookCount)
    {
        var floorType = (int)reader.ReadBits(16);
        return floorType switch
        {
            0 => ParseFloor0(ref reader, codebookCount),
            1 => ParseFloor1(ref reader, codebookCount),
            _ => throw new InvalidDataException($"Unsupported Vorbis floor type {floorType}.")
        };
    }

    private static VorbisFloor ParseFloor0(ref VorbisBitReader reader, int codebookCount)
    {
        var order = (int)reader.ReadBits(8);
        var rate = (int)reader.ReadBits(16);
        var barkMapSize = (int)reader.ReadBits(16);
        var ampBits = (int)reader.ReadBits(6);
        var ampOffset = (int)reader.ReadBits(8);
        var numBooks = (int)reader.ReadBits(4) + 1;

        var bookList = new byte[numBooks];
        for (var i = 0; i < numBooks; i++)
        {
            var book = (int)reader.ReadBits(8);
            if (book >= codebookCount)
                throw new InvalidDataException("Vorbis Floor 0 book index out of range.");
            bookList[i] = (byte)book;
        }

        return new VorbisFloor(order, rate, barkMapSize, ampBits, ampOffset, bookList);
    }

    private static VorbisFloor ParseFloor1(ref VorbisBitReader reader, int codebookCount)
    {
        var partitions = (int)reader.ReadBits(5);
        var partitionClassList = new byte[partitions];
        var maxClass = -1;
        for (var i = 0; i < partitions; i++)
        {
            var cls = (byte)reader.ReadBits(4);
            partitionClassList[i] = cls;
            if (cls > maxClass)
                maxClass = cls;
        }

        var classCount = maxClass + 1;
        var classDimensions = new byte[classCount];
        var classSubclasses = new byte[classCount];
        var classMasterbooks = new byte[classCount];
        var subclassBooks = new short[classCount, 8];

        for (var i = 0; i < classCount; i++)
        {
            classDimensions[i] = (byte)(reader.ReadBits(3) + 1);
            var subclasses = (byte)reader.ReadBits(2);
            classSubclasses[i] = subclasses;

            if (subclasses != 0)
            {
                var master = (int)reader.ReadBits(8);
                if (master >= codebookCount)
                    throw new InvalidDataException("Vorbis Floor 1 masterbook index out of range.");
                classMasterbooks[i] = (byte)master;
            }

            var subCount = 1 << subclasses;
            for (var j = 0; j < subCount; j++)
            {
                var book = (short)((int)reader.ReadBits(8) - 1);
                if (book >= codebookCount)
                    throw new InvalidDataException("Vorbis Floor 1 subclass book index out of range.");
                subclassBooks[i, j] = book;
            }
        }

        var multiplier = (int)reader.ReadBits(2) + 1;
        var rangeBits = (int)reader.ReadBits(4);

        var values = 2;
        for (var i = 0; i < partitions; i++)
            values += classDimensions[partitionClassList[i]];

        if (values > MaxFloor1Values)
            throw new InvalidDataException($"Vorbis Floor 1 value count {values} exceeds spec limit {MaxFloor1Values}.");

        var xList = new int[values];
        xList[0] = 0;
        xList[1] = 1 << rangeBits;
        var pos = 2;
        for (var i = 0; i < partitions; i++)
        {
            var dim = classDimensions[partitionClassList[i]];
            for (var j = 0; j < dim; j++)
                xList[pos++] = (int)reader.ReadBits(rangeBits);
        }

        // Precompute sort order (ascending xList) and low/high neighbors.
        var sortOrder = new int[values];
        for (var i = 0; i < values; i++)
            sortOrder[i] = i;

        for (var i = 1; i < values; i++)
        {
            var key = sortOrder[i];
            var keyX = xList[key];
            var j = i - 1;
            while (j >= 0 && xList[sortOrder[j]] > keyX)
            {
                sortOrder[j + 1] = sortOrder[j];
                j--;
            }
            sortOrder[j + 1] = key;
        }

        var lowNeighbor = new int[values];
        var highNeighbor = new int[values];
        for (var i = 2; i < values; i++)
        {
            var xi = xList[i];
            var bestLow = -1;
            var bestLowX = -1;
            var bestHigh = -1;
            var bestHighX = int.MaxValue;

            for (var j = 0; j < i; j++)
            {
                var xj = xList[j];
                if (xj < xi && xj > bestLowX)
                {
                    bestLowX = xj;
                    bestLow = j;
                }
                else if (xj > xi && xj < bestHighX)
                {
                    bestHighX = xj;
                    bestHigh = j;
                }
            }

            if (bestLow < 0 || bestHigh < 0)
                throw new InvalidDataException("Invalid Vorbis Floor 1 X-list neighbor geometry.");

            lowNeighbor[i] = bestLow;
            highNeighbor[i] = bestHigh;
        }

        var range = Floor1Ranges[multiplier - 1];
        var yRangeBits = VorbisBitReader.ILog(range - 1);

        return new VorbisFloor(
            partitions,
            partitionClassList,
            classDimensions,
            classSubclasses,
            classMasterbooks,
            subclassBooks,
            multiplier,
            range,
            yRangeBits,
            values,
            xList,
            sortOrder,
            lowNeighbor,
            highNeighbor);
    }

    /// <summary>
    /// Decodes Floor 1 Y values from the packet into <paramref name="yScratch"/>.
    /// Returns <c>false</c> if the floor is unused (channel is silent).
    /// </summary>
    public bool DecodeFloor1Packet(ref VorbisBitReader reader, VorbisCodebook[] codebooks, Span<int> yScratch)
    {
        if (reader.ReadBit() == 0)
            return false;

        yScratch[0] = (int)reader.ReadBits(_rangeBits);
        yScratch[1] = (int)reader.ReadBits(_rangeBits);

        var offset = 2;
        for (var i = 0; i < _partitions; i++)
        {
            var cls = _partitionClassList[i];
            var cdim = _classDimensions[cls];
            var cbits = _classSubclasses[cls];
            var csub = (1 << cbits) - 1;
            var cval = 0;

            if (cbits > 0)
            {
                cval = codebooks[_classMasterbooks[cls]].DecodeScalar(ref reader);
                if (cval < 0 || reader.IsEndOfPacket)
                    return false;
            }

            for (var j = 0; j < cdim; j++)
            {
                var book = _subclassBooks[cls, cval & csub];
                cval >>= cbits;
                if (book >= 0)
                {
                    var val = codebooks[book].DecodeScalar(ref reader);
                    if (val < 0 || reader.IsEndOfPacket)
                        return false;
                    yScratch[offset + j] = val;
                }
                else
                {
                    yScratch[offset + j] = 0;
                }
            }

            offset += cdim;
        }

        return !reader.IsEndOfPacket;
    }

    /// <summary>
    /// Synthesizes Floor 1 curve and multiplies it directly into <paramref name="spectrum"/> (<c>N/2</c> bins).
    /// </summary>
    public void SynthesizeFloor1(ReadOnlySpan<int> yValues, Span<int> finalY, Span<bool> step2Flag, Span<float> spectrum)
    {
        var n = spectrum.Length;
        step2Flag[0] = true;
        step2Flag[1] = true;
        finalY[0] = yValues[0];
        finalY[1] = yValues[1];

        for (var i = 2; i < _values; i++)
        {
            var low = _lowNeighbor[i];
            var high = _highNeighbor[i];
            var predicted = RenderPoint(_xList[low], finalY[low], _xList[high], finalY[high], _xList[i]);
            var val = yValues[i];
            var highRoom = _range - predicted;
            var lowRoom = predicted;
            var room = (highRoom < lowRoom ? highRoom : lowRoom) * 2;

            if (val != 0)
            {
                step2Flag[low] = true;
                step2Flag[high] = true;
                step2Flag[i] = true;
                if (val >= room)
                {
                    finalY[i] = highRoom > lowRoom
                        ? val - lowRoom + predicted
                        : predicted - val + highRoom - 1;
                }
                else
                {
                    finalY[i] = (val & 1) != 0
                        ? predicted - ((val + 1) >> 1)
                        : predicted + (val >> 1);
                }
            }
            else
            {
                step2Flag[i] = false;
                finalY[i] = predicted;
            }
        }

        var hx = 0;
        var lx = 0;
        var ly = finalY[0] * _multiplier;

        for (var i = 1; i < _values; i++)
        {
            var idx = _sortOrder[i];
            if (!step2Flag[idx])
                continue;

            var hy = finalY[idx] * _multiplier;
            hx = _xList[idx];
            RenderLine(lx, ly, hx, hy, spectrum, n);
            lx = hx;
            ly = hy;
        }

        if (hx < n)
            RenderLine(hx, ly, n, ly, spectrum, n);
    }

    /// <summary>Decodes Floor 0 LSP coefficients into <paramref name="lspScratch"/> and returns amplitude (0 if unused).</summary>
    public bool DecodeFloor0Packet(ref VorbisBitReader reader, VorbisCodebook[] codebooks, Span<float> lspScratch, out float amplitude)
    {
        amplitude = 0f;
        var rawAmp = (int)reader.ReadBits(_ampBits);
        if (rawAmp <= 0 || reader.IsEndOfPacket)
            return false;

        var bookNumber = (int)reader.ReadBits(VorbisBitReader.ILog(_bookList.Length));
        if (bookNumber >= _bookList.Length || reader.IsEndOfPacket)
            return false;

        var book = codebooks[_bookList[bookNumber]];
        var last = 0f;
        var i = 0;
        while (i < _order)
        {
            var count = Math.Min(book.Dimensions, _order - i);
            lspScratch.Slice(i, count).Clear();
            if (!book.DecodeVqAdd(ref reader, lspScratch, i))
                return false;

            for (var j = 0; j < count; j++)
                lspScratch[i + j] += last;

            i += book.Dimensions;
            if (i > 0 && i <= _order)
                last = lspScratch[i - 1];
        }

        amplitude = rawAmp * _ampOffset / (float)((1 << _ampBits) - 1);
        return true;
    }

    public void SynthesizeFloor0(ReadOnlySpan<float> lsp, float amplitude, Span<float> spectrum)
    {
        var n = spectrum.Length;
        var barkScale = Bark(0.5f * _rate) / _barkMapSize;
        for (var i = 0; i < n; i++)
        {
            var bark = (int)MathF.Floor(Bark(0.5f * _rate * i / n) / barkScale);
            if (bark >= _barkMapSize)
                bark = _barkMapSize - 1;
            var w = MathF.PI * bark / _barkMapSize;
            var cosW = MathF.Cos(w);

            var p = 0.5f;
            var q = 0.5f;
            for (var j = 0; j + 1 < _order; j += 2)
            {
                q *= 2f * (MathF.Cos(lsp[j]) - cosW);
                p *= 2f * (MathF.Cos(lsp[j + 1]) - cosW);
            }

            if ((_order & 1) != 0)
            {
                q *= 2f * (MathF.Cos(lsp[_order - 1]) - cosW);
                q *= q;
                p *= p * (1f - cosW * cosW);
            }
            else
            {
                q *= q * (1f + cosW);
                p *= p * (1f - cosW);
            }

            var linearFloor = MathF.Exp(0.11512925f * (amplitude / MathF.Sqrt(p + q) - _ampOffset));
            spectrum[i] *= linearFloor;
        }
    }

    private static float Bark(float f) =>
        13.1f * MathF.Atan(0.00074f * f) + 2.24f * MathF.Atan(f * f * 1.85e-8f) + 1e-4f * f;

    private static int RenderPoint(int x0, int y0, int x1, int y1, int x)
    {
        var dy = y1 - y0;
        var adx = x1 - x0;
        var ady = Math.Abs(dy);
        var err = ady * (x - x0);
        var off = err / adx;
        return dy < 0 ? y0 - off : y0 + off;
    }

    private static void RenderLine(int x0, int y0, int x1, int y1, Span<float> spectrum, int n)
    {
        var dy = y1 - y0;
        var adx = x1 - x0;
        if (adx <= 0)
            return;

        var ady = Math.Abs(dy);
        var @base = dy / adx;
        var sy = dy < 0 ? @base - 1 : @base + 1;
        ady -= Math.Abs(@base) * adx;

        var x = x0;
        var y = y0;
        var err = 0;

        if (x < n)
            spectrum[x] *= InverseDbTable[Math.Clamp(y, 0, 255)];

        var end = Math.Min(x1, n);
        while (++x < end)
        {
            err += ady;
            if (err >= adx)
            {
                err -= adx;
                y += sy;
            }
            else
            {
                y += @base;
            }

            spectrum[x] *= InverseDbTable[Math.Clamp(y, 0, 255)];
        }
    }
}
