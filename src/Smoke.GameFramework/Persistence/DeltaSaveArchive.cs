using System.IO.Compression;
using System.Text;

namespace Smoke.Persistence;

/// <summary>
/// A save participant capable of emitting and applying incremental delta payloads between full archive checkpoints.
/// </summary>
public interface IDeltaSaveParticipant : ISaveParticipant
{
    /// <summary>True when state owned by this participant changed since the last base or delta commit.</summary>
    bool HasChangesSinceLastSave { get; }

    /// <summary>Clears dirty tracking after a successful base or delta commit.</summary>
    void MarkSaved();

    /// <summary>Serializes only incremental changes since the last saved checkpoint.</summary>
    void WriteDeltaState(BinaryWriter writer);

    /// <summary>Applies incremental changes emitted by <see cref="WriteDeltaState"/>.</summary>
    void ReadDeltaState(BinaryReader reader, uint schemaVersion);
}

/// <summary>
/// Zstandard-compressed incremental save frame (<c>SMKD</c> v1) writing only dirty
/// <see cref="IDeltaSaveParticipant"/> sections while safely skipping unknown sections on load.
/// </summary>
public sealed class DeltaSaveArchive
{
    private const uint DeltaMagic = 0x444B4D53; // "SMKD"
    private const uint FormatVersion = 1;

    private readonly List<IDeltaSaveParticipant> _participants = [];
    private readonly Dictionary<string, IDeltaSaveParticipant> _byId = new(StringComparer.Ordinal);

    public int ParticipantCount => _participants.Count;

    /// <summary>Registers a delta-capable save participant. Throws on duplicate <see cref="ISaveParticipant.SectionId"/>.</summary>
    public void RegisterParticipant(IDeltaSaveParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        ArgumentException.ThrowIfNullOrWhiteSpace(participant.SectionId);

        if (!_byId.TryAdd(participant.SectionId, participant))
            throw new InvalidOperationException($"A delta save participant with section ID '{participant.SectionId}' is already registered.");

        _participants.Add(participant);
    }

    /// <summary>Marks every registered participant clean.</summary>
    public void MarkAllSaved()
    {
        for (var i = 0; i < _participants.Count; i++)
            _participants[i].MarkSaved();
    }

    /// <summary>
    /// Writes a compressed <c>SMKD</c> v1 frame containing only participants with
    /// <see cref="IDeltaSaveParticipant.HasChangesSinceLastSave"/> set.
    /// </summary>
    public int SaveDelta(Stream output, long baseSequence, long deltaSequence, bool markSavedOnSuccess = true)
    {
        ArgumentNullException.ThrowIfNull(output);

        using var framePayload = new MemoryStream();
        int dirtyCount;
        using (var payloadWriter = new BinaryWriter(framePayload, Encoding.UTF8, leaveOpen: true))
        {
            var dirtyList = new List<IDeltaSaveParticipant>(_participants.Count);
            for (var i = 0; i < _participants.Count; i++)
            {
                if (_participants[i].HasChangesSinceLastSave)
                    dirtyList.Add(_participants[i]);
            }

            dirtyCount = dirtyList.Count;
            payloadWriter.Write(dirtyCount);

            using var sectionBuffer = new MemoryStream();
            for (var i = 0; i < dirtyList.Count; i++)
            {
                var participant = dirtyList[i];
                sectionBuffer.SetLength(0);
                using (var sectionWriter = new BinaryWriter(sectionBuffer, Encoding.UTF8, leaveOpen: true))
                {
                    participant.WriteDeltaState(sectionWriter);
                }

                var idBytes = Encoding.UTF8.GetBytes(participant.SectionId);
                var payloadLen = checked((int)sectionBuffer.Length);
                payloadWriter.Write(idBytes.Length);
                payloadWriter.Write(idBytes);
                payloadWriter.Write(participant.SchemaVersion);
                payloadWriter.Write(payloadLen);
                payloadWriter.Write(sectionBuffer.GetBuffer(), 0, payloadLen);
            }
        }

        using var outerWriter = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        outerWriter.Write(DeltaMagic);
        outerWriter.Write(FormatVersion);
        outerWriter.Write(baseSequence);
        outerWriter.Write(deltaSequence);
        outerWriter.Flush();

        using (var zstd = new ZstandardStream(output, CompressionMode.Compress, leaveOpen: true))
        {
            var bytes = framePayload.GetBuffer();
            zstd.Write(bytes, 0, (int)framePayload.Length);
        }

        if (markSavedOnSuccess)
        {
            for (var i = 0; i < _participants.Count; i++)
            {
                if (_participants[i].HasChangesSinceLastSave)
                    _participants[i].MarkSaved();
            }
        }

        return dirtyCount;
    }

    /// <summary>
    /// Reads and applies a compressed <c>SMKD</c> v1 delta frame, returning the count of matched sections applied.
    /// Unknown section IDs are skipped deterministically by length prefix.
    /// </summary>
    public int ApplyDelta(Stream input, out long baseSequence, out long deltaSequence)
    {
        ArgumentNullException.ThrowIfNull(input);

        using var outerReader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        var magic = outerReader.ReadUInt32();
        if (magic != DeltaMagic)
            throw new InvalidDataException($"Invalid delta save magic 0x{magic:X8}.");

        var version = outerReader.ReadUInt32();
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported delta save version {version}.");

        baseSequence = outerReader.ReadInt64();
        deltaSequence = outerReader.ReadInt64();

        using var decompressed = new MemoryStream();
        using (var zstd = new ZstandardStream(input, CompressionMode.Decompress, leaveOpen: true))
        {
            zstd.CopyTo(decompressed);
        }

        decompressed.Position = 0;
        using var payloadReader = new BinaryReader(decompressed, Encoding.UTF8, leaveOpen: true);
        var sectionCount = payloadReader.ReadInt32();
        if (sectionCount < 0)
            throw new InvalidDataException("Negative delta section count.");

        var applied = 0;
        for (var i = 0; i < sectionCount; i++)
        {
            var idByteLength = payloadReader.ReadInt32();
            if (idByteLength < 0 || idByteLength > 4096)
                throw new InvalidDataException($"Invalid delta section ID length {idByteLength}.");
            var sectionId = Encoding.UTF8.GetString(payloadReader.ReadBytes(idByteLength));
            var schemaVersion = payloadReader.ReadUInt32();
            var payloadLength = payloadReader.ReadInt32();
            if (payloadLength < 0 || decompressed.Position + payloadLength > decompressed.Length)
                throw new InvalidDataException($"Corrupt delta section payload length {payloadLength}.");

            var endOffset = decompressed.Position + payloadLength;
            if (_byId.TryGetValue(sectionId, out var participant))
            {
                using var sliceStream = new MemoryStream(decompressed.GetBuffer(), (int)decompressed.Position, payloadLength, writable: false);
                using var sectionReader = new BinaryReader(sliceStream, Encoding.UTF8, leaveOpen: true);
                participant.ReadDeltaState(sectionReader, schemaVersion);
                applied++;
            }

            decompressed.Position = endOffset;
        }

        return applied;
    }
}
