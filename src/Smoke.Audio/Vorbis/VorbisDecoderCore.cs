using System.Buffers.Binary;

namespace Smoke.Audio.Vorbis;

/// <summary>
/// Core Vorbis I packet decoder with pre-allocated scratch buffers for zero-allocation streaming playback.
/// Supports mono and stereo streams, Floor 0 &amp; Floor 1, Residue 0/1/2, polar channel coupling,
/// short/long block transitions, overlap-add, and granule-accurate end-of-stream trimming.
/// </summary>
internal sealed class VorbisDecoderCore
{
    private sealed class Mapping
    {
        public readonly int Submaps;
        public readonly int CouplingSteps;
        public readonly byte[] Magnitude;
        public readonly byte[] Angle;
        public readonly byte[] Mux;
        public readonly byte[] SubmapFloor;
        public readonly byte[] SubmapResidue;

        public Mapping(
            int submaps,
            int couplingSteps,
            byte[] magnitude,
            byte[] angle,
            byte[] mux,
            byte[] submapFloor,
            byte[] submapResidue)
        {
            Submaps = submaps;
            CouplingSteps = couplingSteps;
            Magnitude = magnitude;
            Angle = angle;
            Mux = mux;
            SubmapFloor = submapFloor;
            SubmapResidue = submapResidue;
        }
    }

    private readonly record struct Mode(bool BlockFlag, byte Mapping);

    private readonly OggPageReader _ogg;

    // Stream parameters from Identification header.
    public int SampleRate { get; }
    public int Channels { get; }
    public int BlockSize0 { get; }
    public int BlockSize1 { get; }

    // Setup header tables.
    private readonly VorbisCodebook[] _codebooks;
    private readonly VorbisFloor[] _floors;
    private readonly VorbisResidue[] _residues;
    private readonly Mapping[] _mappings;
    private readonly Mode[] _modes;
    private readonly int _modeBits;

    // IMDCT + window engines for short and long blocks.
    private readonly VorbisImdct _imdct0;
    private readonly VorbisImdct _imdct1;

    // Pre-allocated per-channel decode and overlap-add buffers.
    private readonly float[][] _channelBuffers;
    private readonly float[][] _prevRightHalf;
    private readonly float[][] _submapChannelRefs;
    private readonly float[] _interleavedPcm;

    // Pre-allocated floor & residue scratch buffers.
    private readonly int[][] _floorY;
    private readonly int[] _floorFinalY;
    private readonly bool[] _floorStep2Flag;
    private readonly float[][] _floor0Lsp;
    private readonly float[] _floor0Amp;
    private readonly bool[] _noResidue;
    private readonly bool[] _doNotDecode;
    private readonly int[][] _classificationsScratch;

    // Overlap-add & streaming cursor state.
    private bool _hasPrevBlock;
    private int _prevBlockSize;
    private int _prevRightWindowStart;
    private int _prevRightWindowEnd;

    private int _pcmFrameCount;
    private int _pcmFrameCursor;
    private long _totalDecodedFrames;
    private bool _streamEnded;

    public VorbisDecoderCore(ReadOnlyMemory<byte> oggData)
    {
        if (oggData.Length < 58)
            throw new InvalidDataException("Ogg Vorbis stream is too short.");

        _ogg = new OggPageReader(oggData);

        // 1. Identification header packet.
        if (!_ogg.TryReadNextPacket(out var idPacket, out _, out _, out _))
            throw new InvalidDataException("Missing Vorbis identification header packet.");

        ParseIdentificationHeader(idPacket, out var channels, out var sampleRate, out var blockSize0, out var blockSize1);
        Channels = channels;
        SampleRate = sampleRate;
        BlockSize0 = blockSize0;
        BlockSize1 = blockSize1;

        // 2. Comment header packet.
        if (!_ogg.TryReadNextPacket(out var commentPacket, out _, out _, out _))
            throw new InvalidDataException("Missing Vorbis comment header packet.");

        ValidateCommentHeader(commentPacket);

        // 3. Setup header packet.
        if (!_ogg.TryReadNextPacket(out var setupPacket, out _, out _, out _))
            throw new InvalidDataException("Missing Vorbis setup header packet.");

        ParseSetupHeader(
            setupPacket,
            Channels,
            out _codebooks,
            out _floors,
            out _residues,
            out _mappings,
            out _modes);

        _modeBits = VorbisBitReader.ILog(_modes.Length - 1);
        _ogg.MarkAudioStart();

        _imdct0 = new VorbisImdct(BlockSize0);
        _imdct1 = BlockSize1 == BlockSize0 ? _imdct0 : new VorbisImdct(BlockSize1);

        _channelBuffers = new float[Channels][];
        _prevRightHalf = new float[Channels][];
        _submapChannelRefs = new float[Channels][];
        _floorY = new int[Channels][];
        _floor0Lsp = new float[Channels][];
        _classificationsScratch = new int[Channels][];

        var maxPartitions = BlockSize1 * Channels;
        for (var ch = 0; ch < Channels; ch++)
        {
            _channelBuffers[ch] = new float[BlockSize1];
            _prevRightHalf[ch] = new float[BlockSize1 >> 1];
            _floorY[ch] = new int[VorbisFloor.MaxFloor1Values];
            _floor0Lsp[ch] = new float[256];
            _classificationsScratch[ch] = new int[maxPartitions];
        }

        _floorFinalY = new int[VorbisFloor.MaxFloor1Values];
        _floorStep2Flag = new bool[VorbisFloor.MaxFloor1Values];
        _floor0Amp = new float[Channels];
        _noResidue = new bool[Channels];
        _doNotDecode = new bool[Channels];
        _interleavedPcm = new float[BlockSize1 * Channels];
    }

    public void Reset()
    {
        _ogg.ResetToAudioStart();
        _hasPrevBlock = false;
        _prevBlockSize = 0;
        _prevRightWindowStart = 0;
        _prevRightWindowEnd = 0;
        _pcmFrameCount = 0;
        _pcmFrameCursor = 0;
        _totalDecodedFrames = 0;
        _streamEnded = false;
    }

    public int ReadFrames(Span<float> interleavedOutput, bool loop)
    {
        var channels = Channels;
        var frameCapacity = interleavedOutput.Length / channels;
        if (frameCapacity <= 0)
            return 0;

        var framesWritten = 0;
        var loopResets = 0;

        while (framesWritten < frameCapacity)
        {
            if (_pcmFrameCursor < _pcmFrameCount)
            {
                var available = _pcmFrameCount - _pcmFrameCursor;
                var toCopy = Math.Min(available, frameCapacity - framesWritten);
                _interleavedPcm
                    .AsSpan(_pcmFrameCursor * channels, toCopy * channels)
                    .CopyTo(interleavedOutput.Slice(framesWritten * channels, toCopy * channels));

                _pcmFrameCursor += toCopy;
                framesWritten += toCopy;
                continue;
            }

            if (_streamEnded)
            {
                if (!loop)
                    break;

                // Guard against empty/0-frame Vorbis streams looping infinitely.
                if (framesWritten == 0 && ++loopResets > 1)
                    break;

                Reset();
            }

            if (!DecodeNextAudioPacket())
            {
                _streamEnded = true;
                if (!loop)
                    break;

                if (framesWritten == 0 && ++loopResets > 1)
                    break;

                Reset();
            }
        }

        return framesWritten;
    }

    private bool DecodeNextAudioPacket()
    {
        while (_ogg.TryReadNextPacket(out var packet, out var packetEndsPage, out var pageGranule, out var isEosPage))
        {
            if (packet.IsEmpty)
                continue;

            var reader = new VorbisBitReader(packet);
            // Audio packets always start with packet type bit 0.
            if (reader.ReadBit() != 0)
                continue;

            var modeNumber = (int)reader.ReadBits(_modeBits);
            if ((uint)modeNumber >= (uint)_modes.Length || reader.IsEndOfPacket)
                continue;

            var mode = _modes[modeNumber];
            var blockSize = mode.BlockFlag ? BlockSize1 : BlockSize0;
            var n2 = blockSize >> 1;

            var prevWindowFlag = false;
            var nextWindowFlag = false;
            if (mode.BlockFlag)
            {
                prevWindowFlag = reader.ReadBit() != 0;
                nextWindowFlag = reader.ReadBit() != 0;
            }

            var mapping = _mappings[mode.Mapping];
            var channels = Channels;

            // 1. Floor curve decode.
            for (var ch = 0; ch < channels; ch++)
            {
                var submapIdx = mapping.Mux[ch];
                var floor = _floors[mapping.SubmapFloor[submapIdx]];
                if (floor.FloorType == 1)
                {
                    var nonzero = floor.DecodeFloor1Packet(ref reader, _codebooks, _floorY[ch]);
                    _noResidue[ch] = !nonzero;
                }
                else
                {
                    var nonzero = floor.DecodeFloor0Packet(ref reader, _codebooks, _floor0Lsp[ch], out var amp);
                    _floor0Amp[ch] = amp;
                    _noResidue[ch] = !nonzero;
                }
            }

            // 2. Nonzero vector propagate across coupled channels.
            for (var i = 0; i < mapping.CouplingSteps; i++)
            {
                var magCh = mapping.Magnitude[i];
                var angCh = mapping.Angle[i];
                if (!_noResidue[magCh] || !_noResidue[angCh])
                {
                    _noResidue[magCh] = false;
                    _noResidue[angCh] = false;
                }
            }

            // 3. Residue decode per submap.
            for (var s = 0; s < mapping.Submaps; s++)
            {
                var chInSubmap = 0;
                for (var ch = 0; ch < channels; ch++)
                {
                    if (mapping.Mux[ch] == s)
                    {
                        _doNotDecode[chInSubmap] = _noResidue[ch];
                        _submapChannelRefs[chInSubmap] = _channelBuffers[ch];
                        chInSubmap++;
                    }
                }

                if (chInSubmap > 0)
                {
                    var residue = _residues[mapping.SubmapResidue[s]];
                    residue.Decode(
                        ref reader,
                        _codebooks,
                        _submapChannelRefs,
                        _doNotDecode,
                        chInSubmap,
                        n2,
                        _classificationsScratch);
                }
            }

            // 4. Inverse polar channel coupling (reverse order).
            for (var i = mapping.CouplingSteps - 1; i >= 0; i--)
            {
                var magBuf = _channelBuffers[mapping.Magnitude[i]];
                var angBuf = _channelBuffers[mapping.Angle[i]];
                for (var k = 0; k < n2; k++)
                {
                    var m = magBuf[k];
                    var a = angBuf[k];
                    float newM, newA;
                    if (m > 0f)
                    {
                        if (a > 0f)
                        {
                            newM = m;
                            newA = m - a;
                        }
                        else
                        {
                            newA = m;
                            newM = m + a;
                        }
                    }
                    else
                    {
                        if (a > 0f)
                        {
                            newM = m;
                            newA = m + a;
                        }
                        else
                        {
                            newA = m;
                            newM = m - a;
                        }
                    }

                    magBuf[k] = newM;
                    angBuf[k] = newA;
                }
            }

            // 5. Dot product (floor * residue) + Inverse MDCT + windowing.
            var imdct = mode.BlockFlag ? _imdct1 : _imdct0;
            ComputeWindowBounds(
                blockSize,
                mode.BlockFlag,
                prevWindowFlag,
                nextWindowFlag,
                out var leftStart,
                out var leftEnd,
                out var rightStart,
                out var rightEnd,
                out var leftSlope,
                out var rightSlope);

            for (var ch = 0; ch < channels; ch++)
            {
                var buf = _channelBuffers[ch].AsSpan(0, blockSize);
                if (_noResidue[ch])
                {
                    buf.Clear();
                }
                else
                {
                    var submapIdx = mapping.Mux[ch];
                    var floor = _floors[mapping.SubmapFloor[submapIdx]];
                    if (floor.FloorType == 1)
                        floor.SynthesizeFloor1(_floorY[ch], _floorFinalY, _floorStep2Flag, buf.Slice(0, n2));
                    else
                        floor.SynthesizeFloor0(_floor0Lsp[ch], _floor0Amp[ch], buf.Slice(0, n2));

                    imdct.Transform(buf);
                    ApplyWindow(buf, leftStart, leftEnd, rightStart, rightEnd, leftSlope, rightSlope);
                }
            }

            // 6. Overlap-add with previous block.
            var producedFrames = 0;
            if (_hasPrevBlock)
            {
                var prevCenter = _prevBlockSize >> 1;
                var prevPreOverlap = _prevRightWindowStart - prevCenter;
                var overlapLen = leftEnd - leftStart;
                var curPostOverlap = n2 - leftEnd;
                producedFrames = prevPreOverlap + overlapLen + curPostOverlap;

                if (channels == 1)
                {
                    var prev = _prevRightHalf[0];
                    var cur = _channelBuffers[0];
                    var outIdx = 0;
                    for (var i = 0; i < prevPreOverlap; i++)
                        _interleavedPcm[outIdx++] = Sanitize(prev[i]);
                    for (var i = 0; i < overlapLen; i++)
                        _interleavedPcm[outIdx++] = Sanitize(prev[prevPreOverlap + i] + cur[leftStart + i]);
                    for (var i = 0; i < curPostOverlap; i++)
                        _interleavedPcm[outIdx++] = Sanitize(cur[leftEnd + i]);
                }
                else
                {
                    var prevL = _prevRightHalf[0];
                    var prevR = _prevRightHalf[1];
                    var curL = _channelBuffers[0];
                    var curR = _channelBuffers[1];
                    var outIdx = 0;
                    for (var i = 0; i < prevPreOverlap; i++)
                    {
                        _interleavedPcm[outIdx++] = Sanitize(prevL[i]);
                        _interleavedPcm[outIdx++] = Sanitize(prevR[i]);
                    }
                    for (var i = 0; i < overlapLen; i++)
                    {
                        _interleavedPcm[outIdx++] = Sanitize(prevL[prevPreOverlap + i] + curL[leftStart + i]);
                        _interleavedPcm[outIdx++] = Sanitize(prevR[prevPreOverlap + i] + curR[leftStart + i]);
                    }
                    for (var i = 0; i < curPostOverlap; i++)
                    {
                        _interleavedPcm[outIdx++] = Sanitize(curL[leftEnd + i]);
                        _interleavedPcm[outIdx++] = Sanitize(curR[leftEnd + i]);
                    }
                }
            }

            // Save current block's right half for overlap with the next block.
            for (var ch = 0; ch < channels; ch++)
                _channelBuffers[ch].AsSpan(n2, n2).CopyTo(_prevRightHalf[ch]);

            _hasPrevBlock = true;
            _prevBlockSize = blockSize;
            _prevRightWindowStart = rightStart;
            _prevRightWindowEnd = rightEnd;

            // Granule position trimming on EOS page (exact sample-accurate end of stream).
            if (producedFrames > 0)
            {
                if (packetEndsPage && isEosPage && pageGranule >= 0)
                {
                    var remainingAllowed = pageGranule - _totalDecodedFrames;
                    if (remainingAllowed < producedFrames)
                        producedFrames = (int)Math.Max(0, remainingAllowed);
                }

                _totalDecodedFrames += producedFrames;
                _pcmFrameCount = producedFrames;
                _pcmFrameCursor = 0;

                if (packetEndsPage && isEosPage)
                    _streamEnded = true;

                if (producedFrames > 0)
                    return true;
            }

            if (packetEndsPage && isEosPage)
                return false;
        }

        return false;
    }

    private void ComputeWindowBounds(
        int blockSize,
        bool blockFlag,
        bool prevWindowFlag,
        bool nextWindowFlag,
        out int leftStart,
        out int leftEnd,
        out int rightStart,
        out int rightEnd,
        out float[] leftSlope,
        out float[] rightSlope)
    {
        var center = blockSize >> 1;
        if (blockFlag && !prevWindowFlag)
        {
            leftStart = (blockSize >> 2) - (BlockSize0 >> 2);
            leftEnd = (blockSize >> 2) + (BlockSize0 >> 2);
            leftSlope = _imdct0.Window;
        }
        else
        {
            leftStart = 0;
            leftEnd = center;
            leftSlope = blockFlag ? _imdct1.Window : _imdct0.Window;
        }

        if (blockFlag && !nextWindowFlag)
        {
            rightStart = (blockSize * 3 >> 2) - (BlockSize0 >> 2);
            rightEnd = (blockSize * 3 >> 2) + (BlockSize0 >> 2);
            rightSlope = _imdct0.Window;
        }
        else
        {
            rightStart = center;
            rightEnd = blockSize;
            rightSlope = blockFlag ? _imdct1.Window : _imdct0.Window;
        }
    }

    private static void ApplyWindow(
        Span<float> samples,
        int leftStart,
        int leftEnd,
        int rightStart,
        int rightEnd,
        float[] leftSlope,
        float[] rightSlope)
    {
        if (leftStart > 0)
            samples.Slice(0, leftStart).Clear();

        var leftLen = leftEnd - leftStart;
        for (var i = 0; i < leftLen; i++)
            samples[leftStart + i] *= leftSlope[i];

        var rightLen = rightEnd - rightStart;
        for (var i = 0; i < rightLen; i++)
            samples[rightStart + i] *= rightSlope[rightLen - 1 - i];

        if (rightEnd < samples.Length)
            samples.Slice(rightEnd).Clear();
    }

    private static float Sanitize(float value) => float.IsFinite(value) ? value : 0f;

    private static void ParseIdentificationHeader(
        ReadOnlySpan<byte> packet,
        out int channels,
        out int sampleRate,
        out int blockSize0,
        out int blockSize1)
    {
        if (packet.Length < 30 || !IsVorbisHeader(packet, 1))
            throw new InvalidDataException("Invalid Vorbis identification header.");

        var version = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(7, 4));
        if (version != 0)
            throw new InvalidDataException($"Unsupported Vorbis version {version}.");

        channels = packet[11];
        if (channels is not (1 or 2))
            throw new InvalidDataException($"Unsupported Vorbis channel count {channels}; only mono and stereo are supported.");

        var rawRate = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(12, 4));
        if (rawRate is < 8000 or > 192000)
            throw new InvalidDataException($"Unsupported Vorbis sample rate {rawRate}.");
        sampleRate = (int)rawRate;

        var blockByte = packet[28];
        var exp0 = blockByte & 0x0F;
        var exp1 = (blockByte >> 4) & 0x0F;
        if (exp0 < 6 || exp0 > 13 || exp1 < 6 || exp1 > 13 || exp0 > exp1)
            throw new InvalidDataException("Invalid Vorbis blocksize exponents in identification header.");

        blockSize0 = 1 << exp0;
        blockSize1 = 1 << exp1;

        if ((packet[29] & 1) == 0)
            throw new InvalidDataException("Vorbis identification header framing bit is not set.");
    }

    private static void ValidateCommentHeader(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 16 || !IsVorbisHeader(packet, 3))
            throw new InvalidDataException("Invalid Vorbis comment header.");

        var cursor = 7;
        var vendorLen = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(cursor, 4));
        cursor += 4;
        if (vendorLen > (uint)(packet.Length - cursor))
            throw new InvalidDataException("Truncated Vorbis vendor string.");
        cursor += (int)vendorLen;

        if (cursor + 4 > packet.Length)
            throw new InvalidDataException("Truncated Vorbis user comment count.");
        var commentCount = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(cursor, 4));
        cursor += 4;

        for (uint i = 0; i < commentCount; i++)
        {
            if (cursor + 4 > packet.Length)
                throw new InvalidDataException("Truncated Vorbis user comment length.");
            var len = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(cursor, 4));
            cursor += 4;
            if (len > (uint)(packet.Length - cursor))
                throw new InvalidDataException("Truncated Vorbis user comment string.");
            cursor += (int)len;
        }

        if (cursor >= packet.Length || (packet[cursor] & 1) == 0)
            throw new InvalidDataException("Vorbis comment header framing bit is not set.");
    }

    private static void ParseSetupHeader(
        ReadOnlySpan<byte> packet,
        int channels,
        out VorbisCodebook[] codebooks,
        out VorbisFloor[] floors,
        out VorbisResidue[] residues,
        out Mapping[] mappings,
        out Mode[] modes)
    {
        if (packet.Length < 8 || !IsVorbisHeader(packet, 5))
            throw new InvalidDataException("Invalid Vorbis setup header.");

        var reader = new VorbisBitReader(packet.Slice(7));

        // 1. Codebooks.
        var codebookCount = (int)reader.ReadBits(8) + 1;
        codebooks = new VorbisCodebook[codebookCount];
        for (var i = 0; i < codebookCount; i++)
            codebooks[i] = VorbisCodebook.Parse(ref reader);

        // 2. Time domain transforms (placeholder, must be 0).
        var timeCount = (int)reader.ReadBits(6) + 1;
        for (var i = 0; i < timeCount; i++)
        {
            if (reader.ReadBits(16) != 0)
                throw new InvalidDataException("Non-zero Vorbis time domain transform.");
        }

        // 3. Floors.
        var floorCount = (int)reader.ReadBits(6) + 1;
        floors = new VorbisFloor[floorCount];
        for (var i = 0; i < floorCount; i++)
            floors[i] = VorbisFloor.Parse(ref reader, codebookCount);

        // 4. Residues.
        var residueCount = (int)reader.ReadBits(6) + 1;
        residues = new VorbisResidue[residueCount];
        for (var i = 0; i < residueCount; i++)
            residues[i] = VorbisResidue.Parse(ref reader, codebookCount);

        // 5. Mappings.
        var mappingCount = (int)reader.ReadBits(6) + 1;
        mappings = new Mapping[mappingCount];
        var chBits = VorbisBitReader.ILog(channels - 1);
        for (var i = 0; i < mappingCount; i++)
        {
            var mappingType = (int)reader.ReadBits(16);
            if (mappingType != 0)
                throw new InvalidDataException($"Unsupported Vorbis mapping type {mappingType}.");

            var submaps = reader.ReadBit() != 0 ? (int)reader.ReadBits(4) + 1 : 1;
            var couplingSteps = reader.ReadBit() != 0 ? (int)reader.ReadBits(8) + 1 : 0;
            var magnitude = new byte[couplingSteps];
            var angle = new byte[couplingSteps];
            for (var j = 0; j < couplingSteps; j++)
            {
                var mag = (int)reader.ReadBits(chBits);
                var ang = (int)reader.ReadBits(chBits);
                if (mag == ang || mag >= channels || ang >= channels)
                    throw new InvalidDataException("Invalid Vorbis channel coupling indices.");
                magnitude[j] = (byte)mag;
                angle[j] = (byte)ang;
            }

            if (reader.ReadBits(2) != 0)
                throw new InvalidDataException("Non-zero Vorbis mapping reserved field.");

            var mux = new byte[channels];
            if (submaps > 1)
            {
                for (var ch = 0; ch < channels; ch++)
                {
                    var m = (int)reader.ReadBits(4);
                    if (m >= submaps)
                        throw new InvalidDataException("Vorbis mapping mux index out of range.");
                    mux[ch] = (byte)m;
                }
            }

            var submapFloor = new byte[submaps];
            var submapResidue = new byte[submaps];
            for (var s = 0; s < submaps; s++)
            {
                _ = reader.ReadBits(8); // unused time configuration
                var floorIdx = (int)reader.ReadBits(8);
                var resIdx = (int)reader.ReadBits(8);
                if (floorIdx >= floorCount || resIdx >= residueCount)
                    throw new InvalidDataException("Vorbis mapping submap floor or residue index out of range.");
                submapFloor[s] = (byte)floorIdx;
                submapResidue[s] = (byte)resIdx;
            }

            mappings[i] = new Mapping(submaps, couplingSteps, magnitude, angle, mux, submapFloor, submapResidue);
        }

        // 6. Modes.
        var modeCount = (int)reader.ReadBits(6) + 1;
        modes = new Mode[modeCount];
        for (var i = 0; i < modeCount; i++)
        {
            var blockFlag = reader.ReadBit() != 0;
            var windowType = (int)reader.ReadBits(16);
            var transformType = (int)reader.ReadBits(16);
            var mappingIdx = (int)reader.ReadBits(8);
            if (windowType != 0 || transformType != 0 || mappingIdx >= mappingCount)
                throw new InvalidDataException("Invalid Vorbis mode configuration.");
            modes[i] = new Mode(blockFlag, (byte)mappingIdx);
        }

        if (reader.ReadBit() == 0 || reader.IsEndOfPacket)
            throw new InvalidDataException("Vorbis setup header framing bit is missing.");
    }

    private static bool IsVorbisHeader(ReadOnlySpan<byte> packet, byte packetType) =>
        packet.Length >= 7 &&
        packet[0] == packetType &&
        packet[1] == (byte)'v' &&
        packet[2] == (byte)'o' &&
        packet[3] == (byte)'r' &&
        packet[4] == (byte)'b' &&
        packet[5] == (byte)'i' &&
        packet[6] == (byte)'s';
}
