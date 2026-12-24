using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Smoke.Audio;

/// <summary>Audio payload storage format inside a cooked <c>SMAB</c> bank.</summary>
public enum AudioBankEntryFormat : byte
{
    PcmFloat32 = 1,
    ImaAdpcm = 2
}

/// <summary>Packs named <see cref="AudioClip"/> or <c>SMKA</c> IMA-ADPCM cues into a <c>SMAB</c> v1 binary bank.</summary>
public sealed class AudioBankWriter
{
    internal const uint Magic = 0x42414D53; // "SMAB"
    internal const uint FormatVersion = 1;
    public const int HeaderSize = 20; // Magic(4) + Version(4) + EntryCount(4) + TableOffset(8)

    private readonly record struct Entry(
        string CueName,
        AudioBankEntryFormat Format,
        int SampleRate,
        int Channels,
        byte[] Payload,
        ulong Checksum);

    private readonly List<Entry> _entries = [];
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    public int EntryCount => _entries.Count;

    /// <summary>Adds an <see cref="AudioClip"/> to the bank, optionally compressing to <c>SMKA</c> IMA-ADPCM.</summary>
    public void AddClip(string cueName, AudioClip clip, bool compressToImaAdpcm = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cueName);
        ArgumentNullException.ThrowIfNull(clip);

        if (compressToImaAdpcm && clip.Channels is 1 or 2)
        {
            var encoded = clip.Channels == 1
                ? ImaAdpcmCodec.EncodeMono(clip.Samples.Span, clip.SampleRate)
                : ImaAdpcmCodec.EncodeStereo(clip.Samples.Span, clip.SampleRate);
            AddRawEntry(cueName, AudioBankEntryFormat.ImaAdpcm, clip.SampleRate, clip.Channels, encoded);
            return;
        }

        var rawBytes = MemoryMarshal.AsBytes(clip.Samples.Span);
        AddRawEntry(cueName, AudioBankEntryFormat.PcmFloat32, clip.SampleRate, clip.Channels, rawBytes);
    }

    /// <summary>Adds a pre-encoded payload to the bank.</summary>
    public void AddRawEntry(
        string cueName,
        AudioBankEntryFormat format,
        int sampleRate,
        int channels,
        ReadOnlySpan<byte> payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cueName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (channels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(channels));
        if (payload.IsEmpty)
            throw new ArgumentException("Audio bank entry payload must not be empty.", nameof(payload));

        var trimmed = cueName.Trim();
        if (!_names.Add(trimmed))
            throw new ArgumentException($"Duplicate audio cue '{trimmed}'.", nameof(cueName));

        var copy = payload.ToArray();
        var checksum = ComputeFnv1a64(copy);
        _entries.Add(new Entry(trimmed, format, sampleRate, channels, copy, checksum));
    }

    public void WriteToFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var full = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var stream = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None);
        WriteToStream(stream);
    }

    public void WriteToStream(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanSeek)
            throw new ArgumentException("Audio bank output stream must be seekable.", nameof(output));

        var startPos = output.Position;
        Span<byte> header = stackalloc byte[HeaderSize];
        header.Clear();
        output.Write(header);

        var offsets = new long[_entries.Count];
        for (var i = 0; i < _entries.Count; i++)
        {
            offsets[i] = output.Position - startPos;
            output.Write(_entries[i].Payload);
        }

        var tableOffset = output.Position - startPos;
        using (var tableWriter = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true))
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                var nameBytes = Encoding.UTF8.GetBytes(entry.CueName);
                tableWriter.Write((ushort)nameBytes.Length);
                tableWriter.Write(nameBytes);
                tableWriter.Write((byte)entry.Format);
                tableWriter.Write(entry.SampleRate);
                tableWriter.Write(entry.Channels);
                tableWriter.Write(offsets[i]);
                tableWriter.Write(entry.Payload.Length);
                tableWriter.Write(entry.Checksum);
            }
        }

        var endPos = output.Position;
        output.Position = startPos;
        BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..12], _entries.Count);
        BinaryPrimitives.WriteInt64LittleEndian(header[12..20], tableOffset);
        output.Write(header);
        output.Position = endPos;
    }

    internal static ulong ComputeFnv1a64(ReadOnlySpan<byte> data)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis;
        for (var i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= prime;
        }
        return hash;
    }
}

/// <summary>Loads cooked <c>SMAB</c> v1 audio banks and exposes zero-copy stream slices and clip decoding.</summary>
public sealed class AudioBankReader
{
    private readonly record struct BankEntry(
        AudioBankEntryFormat Format,
        int SampleRate,
        int Channels,
        int DataOffset,
        int DataLength,
        ulong Checksum);

    private readonly ReadOnlyMemory<byte> _data;
    private readonly Dictionary<string, BankEntry> _entries;

    private AudioBankReader(ReadOnlyMemory<byte> data, Dictionary<string, BankEntry> entries)
    {
        _data = data;
        _entries = entries;
    }

    public int EntryCount => _entries.Count;

    public static AudioBankReader LoadFromFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return Load(File.ReadAllBytes(filePath));
    }

    public static AudioBankReader Load(ReadOnlyMemory<byte> data)
    {
        var span = data.Span;
        if (span.Length < AudioBankWriter.HeaderSize)
            throw new InvalidDataException("Audio bank is smaller than minimum header.");

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(span[0..4]);
        if (magic != AudioBankWriter.Magic)
            throw new InvalidDataException($"Invalid audio bank magic 0x{magic:X8}.");

        var version = BinaryPrimitives.ReadUInt32LittleEndian(span[4..8]);
        if (version != AudioBankWriter.FormatVersion)
            throw new InvalidDataException($"Unsupported audio bank version {version}.");

        var entryCount = BinaryPrimitives.ReadInt32LittleEndian(span[8..12]);
        var tableOffset = checked((int)BinaryPrimitives.ReadInt64LittleEndian(span[12..20]));
        if (entryCount < 0 || tableOffset < AudioBankWriter.HeaderSize || tableOffset > span.Length)
            throw new InvalidDataException("Corrupt audio bank header.");

        var entries = new Dictionary<string, BankEntry>(entryCount, StringComparer.OrdinalIgnoreCase);
        var cursor = tableOffset;
        for (var i = 0; i < entryCount; i++)
        {
            if (cursor + 2 > span.Length)
                throw new InvalidDataException("Truncated audio bank table.");
            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(cursor, 2));
            cursor += 2;

            const int metaSize = 1 + 4 + 4 + 8 + 4 + 8;
            if (cursor + nameLen + metaSize > span.Length)
                throw new InvalidDataException("Truncated audio bank metadata.");

            var name = Encoding.UTF8.GetString(span.Slice(cursor, nameLen));
            cursor += nameLen;

            var format = (AudioBankEntryFormat)span[cursor++];
            var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor, 4));
            cursor += 4;
            var channels = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor, 4));
            cursor += 4;
            var offset = checked((int)BinaryPrimitives.ReadInt64LittleEndian(span.Slice(cursor, 8)));
            cursor += 8;
            var length = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(cursor, 4));
            cursor += 4;
            var checksum = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(cursor, 8));
            cursor += 8;

            if (offset < AudioBankWriter.HeaderSize || length <= 0 || offset + length > tableOffset)
                throw new InvalidDataException($"Corrupt entry bounds for audio cue '{name}'.");

            entries[name] = new BankEntry(format, sampleRate, channels, offset, length, checksum);
        }

        return new AudioBankReader(data, entries);
    }

    public bool Contains(string cueName) =>
        !string.IsNullOrWhiteSpace(cueName) && _entries.ContainsKey(cueName.Trim());

    /// <summary>Creates a zero-copy <see cref="ImaAdpcmStreamSource"/> over an <c>ImaAdpcm</c> entry.</summary>
    public bool TryCreateStream(string cueName, out ImaAdpcmStreamSource? stream)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cueName);
        if (!_entries.TryGetValue(cueName.Trim(), out var entry) || entry.Format != AudioBankEntryFormat.ImaAdpcm)
        {
            stream = null;
            return false;
        }

        var slice = _data.Slice(entry.DataOffset, entry.DataLength);
        VerifyChecksum(cueName, slice.Span, entry.Checksum);
        stream = new ImaAdpcmStreamSource(slice);
        return true;
    }

    /// <summary>Decodes either a raw PCM or IMA-ADPCM bank entry into an <see cref="AudioClip"/>.</summary>
    public AudioClip DecodeClip(string cueName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cueName);
        var trimmed = cueName.Trim();
        if (!_entries.TryGetValue(trimmed, out var entry))
            throw new KeyNotFoundException($"Audio cue '{trimmed}' not found in bank.");

        var slice = _data.Slice(entry.DataOffset, entry.DataLength);
        VerifyChecksum(trimmed, slice.Span, entry.Checksum);

        if (entry.Format == AudioBankEntryFormat.PcmFloat32)
        {
            if (entry.DataLength % sizeof(float) != 0)
                throw new InvalidDataException($"PCM payload length for '{trimmed}' is not float32-aligned.");
            var samples = MemoryMarshal.Cast<byte, float>(slice.Span);
            return new AudioClip(trimmed, entry.SampleRate, entry.Channels, samples);
        }

        if (entry.Format == AudioBankEntryFormat.ImaAdpcm)
        {
            using var stream = new ImaAdpcmStreamSource(slice);
            var samples = new float[stream.TotalFrames * stream.Channels];
            var framesRead = stream.ReadFrames(samples, loop: false);
            return new AudioClip(trimmed, stream.SampleRate, stream.Channels, samples.AsSpan(0, framesRead * stream.Channels));
        }

        throw new InvalidDataException($"Unsupported audio bank format {entry.Format}.");
    }

    private static void VerifyChecksum(string cueName, ReadOnlySpan<byte> payload, ulong expected)
    {
        if (AudioBankWriter.ComputeFnv1a64(payload) != expected)
            throw new InvalidDataException($"Checksum mismatch for audio cue '{cueName}'.");
    }
}
