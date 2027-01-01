using Smoke.Core;
using System.IO.Compression;
using System.Text;

namespace Smoke.Persistence;

/// <summary>
/// A gameplay subsystem or service that owns one independently versioned section inside a <see cref="SaveArchiveBase"/>.
/// </summary>
public interface ISaveParticipant
{
    /// <summary>Stable identifier used to match this section on load (e.g., "player.inventory", "world.chunks").</summary>
    string SectionId { get; }

    /// <summary>Schema version of this section's binary payload.</summary>
    uint SchemaVersion { get; }

    void WriteState(BinaryWriter writer);
    void ReadState(BinaryReader reader, uint schemaVersion);
}

/// <summary>Opaque, immutable after publication. Safe to carry across archive instances.</summary>
public sealed class RetainedSaveSections
{
    internal readonly Dictionary<string, (uint Version, byte[] Payload)> Entries = new(StringComparer.Ordinal);
    internal RetainedSaveSections() { }
}

/// <summary>
/// Extensible, section-framed binary save archive (EF Core provider style).
/// Each <see cref="ISaveParticipant"/> writes and reads its own length-prefixed, versioned section so
/// adding, removing, or replacing subsystems never corrupts unrelated save data.
/// Archive v2 compresses the payload stream with .NET 11 native Zstandard (<see cref="ZstandardStream"/>);
/// v1 uncompressed archives remain supported on load.
/// </summary>
public class SaveArchiveBase
{
    private const uint ArchiveMagic = 0x414B4D53; // "SMKA"
    public const uint UncompressedArchiveVersion = 1;
    public const uint CompressedArchiveVersion = 2;

    private const int MaxUnknownBytes = 16 * 1024 * 1024;
    public RetainedSaveSections? RetainedSections { get; private set; }

    public void RestoreRetainedSections(RetainedSaveSections? sections) => RetainedSections = sections;
    private readonly List<ISaveParticipant> _participants = [];
    private readonly Dictionary<string, ISaveParticipant> _byId = new(StringComparer.Ordinal);

    /// <summary>
    /// When <see langword="true"/> (default), <see cref="Save"/> writes archive v2 with .NET 11 native
    /// Zstandard compression and a frame checksum. Set to <see langword="false"/> to emit legacy v1 uncompressed archives.
    /// </summary>
    public bool CompressWithZstandard { get; init; } = true;

    protected virtual uint ArchiveVersion =>
        CompressWithZstandard ? CompressedArchiveVersion : UncompressedArchiveVersion;

    protected virtual bool IsCompressedArchiveVersion(uint version) =>
        version == CompressedArchiveVersion;

    public int ParticipantCount => _participants.Count;

    /// <summary>Registers a save participant. Throws if another participant already owns the same <see cref="ISaveParticipant.SectionId"/>.</summary>
    public void RegisterParticipant(ISaveParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        ArgumentException.ThrowIfNullOrWhiteSpace(participant.SectionId);

        if (_byId.ContainsKey(participant.SectionId))
            throw new InvalidOperationException($"A save participant with section ID '{participant.SectionId}' is already registered.");

        _participants.Add(participant);
        _byId.Add(participant.SectionId, participant);
    }

    /// <summary>Replaces an existing participant with the same <see cref="ISaveParticipant.SectionId"/>, or registers it if absent.</summary>
    public void ReplaceParticipant(ISaveParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        ArgumentException.ThrowIfNullOrWhiteSpace(participant.SectionId);

        if (_byId.ContainsKey(participant.SectionId))
        {
            for (var i = 0; i < _participants.Count; i++)
            {
                if (string.Equals(_participants[i].SectionId, participant.SectionId, StringComparison.Ordinal))
                {
                    _participants[i] = participant;
                    break;
                }
            }
            _byId[participant.SectionId] = participant;
            return;
        }

        _participants.Add(participant);
        _byId.Add(participant.SectionId, participant);
    }

    /// <summary>Detach live participants for a write-only archive before queuing background work.</summary>
    protected void CaptureParticipantsExcept(ISaveParticipant snapshot)
    {
        for (var i = 0; i < _participants.Count; i++)
        {
            var live = _participants[i];
            if (ReferenceEquals(live, snapshot))
                continue;
            using var buffer = new MemoryStream();
            using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
                live.WriteState(writer);
            var captured = new CapturedSection(live.SectionId, live.SchemaVersion, buffer.ToArray());
            _participants[i] = captured;
            _byId[captured.SectionId] = captured;
        }
    }

    private sealed record CapturedSection(string SectionId, uint SchemaVersion, byte[] Data) : ISaveParticipant
    {
        public void WriteState(BinaryWriter writer) => writer.Write(Data);
        public void ReadState(BinaryReader reader, uint schemaVersion) => throw new NotSupportedException();
    }

    public byte[] SaveToBytes()
    {
        using var stream = new MemoryStream(4096);
        Save(stream);
        return stream.ToArray();
    }

    public void Save(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var version = ArchiveVersion;
        using (var headerWriter = new BinaryWriter(destination, Encoding.UTF8, leaveOpen: true))
        {
            headerWriter.Write(ArchiveMagic);
            headerWriter.Write(version);
            headerWriter.Flush();
        }

        if (IsCompressedArchiveVersion(version))
        {
            using var zstd = new ZstandardStream(
                destination,
                new ZstandardCompressionOptions { Quality = 3, AppendChecksum = true },
                leaveOpen: true);
            WriteArchiveBody(zstd);
        }
        else
        {
            WriteArchiveBody(destination);
        }

        OnAfterSave();
    }

    private void WriteArchiveBody(Stream bodyDestination)
    {
        using var writer = new BinaryWriter(bodyDestination, Encoding.UTF8, leaveOpen: true);
        OnBeforeSave(writer);

        var sectionCount = _participants.Count;
        if (RetainedSections is { } retained)
            foreach (var key in retained.Entries.Keys)
                if (!_byId.ContainsKey(key))
                    sectionCount++;
        writer.Write(sectionCount);
        using var sectionBuffer = new MemoryStream(1024);
        for (var i = 0; i < _participants.Count; i++)
        {
            var participant = _participants[i];
            sectionBuffer.SetLength(0);
            using (var sectionWriter = new BinaryWriter(sectionBuffer, Encoding.UTF8, leaveOpen: true))
                participant.WriteState(sectionWriter);

            var payloadLength = checked((int)sectionBuffer.Length);
            writer.Write(participant.SectionId);
            writer.Write(participant.SchemaVersion);
            writer.Write(payloadLength);
            writer.Write(sectionBuffer.GetBuffer(), 0, payloadLength);
        }

        if (RetainedSections is null)
            return;
        foreach (var (key, section) in RetainedSections.Entries)
        {
            if (_byId.ContainsKey(key))
                continue;
            writer.Write(key);
            writer.Write(section.Version);
            writer.Write(section.Payload.Length);
            writer.Write(section.Payload);
        }
        writer.Flush();
    }

    public Task SaveAtomicAsync(string path, CancellationToken cancellationToken = default)
    {
        var bytes = SaveToBytes();
        return AtomicFile.ReplaceAsync(
            path,
            (stream, ct) => stream.WriteAsync(bytes, ct).AsTask(),
            cancellationToken: cancellationToken);
    }

    public void LoadFromBytes(ReadOnlySpan<byte> data)
    {
        using var stream = new MemoryStream(data.ToArray(), writable: false);
        Load(stream);
    }

    public void Load(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        uint magic;
        uint version;
        using (var headerReader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true))
        {
            magic = headerReader.ReadUInt32();
            if (magic != ArchiveMagic)
                throw new InvalidDataException($"Invalid save archive magic 0x{magic:X8} (expected 0x{ArchiveMagic:X8}).");

            version = headerReader.ReadUInt32();
        }

        if (IsCompressedArchiveVersion(version))
        {
            using var zstd = new ZstandardStream(source, CompressionMode.Decompress, leaveOpen: true);
            ReadArchiveBody(zstd, version);
        }
        else
        {
            ReadArchiveBody(source, version);
        }

        OnAfterLoad();
    }

    private void ReadArchiveBody(Stream bodySource, uint version)
    {
        using var reader = new BinaryReader(bodySource, Encoding.UTF8, leaveOpen: true);
        OnBeforeLoad(reader, version);
        var remaining = MaxUnknownBytes;
        var retained = new RetainedSaveSections();
        var sections = new Dictionary<string, (uint Version, byte[] Payload)>(StringComparer.Ordinal);

        var sectionCount = reader.ReadInt32();
        if (sectionCount < 0)
            throw new InvalidDataException($"Invalid section count {sectionCount}.");

        for (var i = 0; i < sectionCount; i++)
        {
            var sectionId = reader.ReadString();
            var sectionVersion = reader.ReadUInt32();
            var byteLength = reader.ReadInt32();
            if (byteLength < 0)
                throw new InvalidDataException($"Invalid section payload length {byteLength} for '{sectionId}'.");

            if (!_byId.ContainsKey(sectionId))
            {
                if (byteLength > remaining || retained.Entries.Count >= 1024)
                    throw new InvalidDataException("Unknown save sections exceed retention limits.");
                remaining -= byteLength;
            }
            var payload = reader.ReadBytes(byteLength);
            if (payload.Length != byteLength)
                throw new EndOfStreamException($"Unexpected end of stream reading section '{sectionId}'.");

            if (!sections.TryAdd(sectionId, (sectionVersion, payload)))
                throw new InvalidDataException($"Duplicate section '{sectionId}'.");
            if (!_byId.ContainsKey(sectionId))
                retained.Entries.Add(sectionId, (sectionVersion, payload));
        }

        // Finish decompression (including the checksum) before invoking any participant.
        if (IsCompressedArchiveVersion(version) && bodySource.ReadByte() != -1)
            throw new InvalidDataException("Unexpected trailing archive data.");

        foreach (var (id, section) in sections)
        {
            if (_byId.TryGetValue(id, out var participant))
            {
                using var stream = new MemoryStream(section.Payload, writable: false);
                using var sectionReader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
                participant.ReadState(sectionReader, section.Version);
            }
            else
                OnUnknownSection(id, section.Version, section.Payload);
        }
        RetainedSections = retained.Entries.Count == 0 ? null : retained;
    }

    protected virtual void OnBeforeSave(BinaryWriter writer) { }
    protected virtual void OnAfterSave() { }
    protected virtual void OnBeforeLoad(BinaryReader reader, uint archiveVersion) { }
    protected virtual void OnUnknownSection(string sectionId, uint sectionVersion, ReadOnlySpan<byte> payload) { }
    protected virtual void OnAfterLoad() { }
}
