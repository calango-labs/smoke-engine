using Smoke.Hosting;
using System.Text;

namespace Smoke.Persistence;

/// <summary>Policy when a checkpoint capture is requested while a stage transition is in progress.</summary>
public enum CheckpointTransitionPolicy : byte
{
    /// <summary>Reject capture until the transition completes or is cancelled.</summary>
    RejectDuringTransition = 0,

    /// <summary>Capture the stable active stage and ignore the in-progress transition.</summary>
    CaptureStableActive = 1
}

/// <summary>Header metadata captured inside a checkpoint archive.</summary>
public readonly record struct CheckpointHeader(
    uint CheckpointFormatVersion,
    ulong RequiredCapabilities,
    string StageId,
    string EntryId,
    long SimulationStep);

/// <summary>
/// Composes <see cref="SaveArchiveBase"/> and <see cref="ISaveParticipant"/> for transactional,
/// version-validated checkpoints in memory or through <see cref="SaveSession{TSnapshot}"/>.
/// Validates format version, integrity, capability bits, and stage/entry IDs before mutating live state,
/// and rolls back all participants if any late participant fails during restore.
/// </summary>
public sealed class CheckpointCoordinator
{
    public const uint CurrentCheckpointFormatVersion = 1;
    private const string CoreSectionId = "smoke.checkpoint.core";

    private readonly StageCatalog _catalog;
    private readonly ulong _supportedCapabilities;
    private readonly List<ISaveParticipant> _participants = [];
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _progress = new(StringComparer.Ordinal);

    private string _stageId;
    private string _entryId;
    private long _simulationStep;

    public CheckpointCoordinator(
        StageCatalog catalog,
        string initialStageId,
        string initialEntryId,
        ulong supportedCapabilities = 0)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (!catalog.TryGetEntry(initialStageId, initialEntryId, out _))
            throw new ArgumentException($"Initial stage '{initialStageId}' / entry '{initialEntryId}' does not exist in catalog.");

        _catalog = catalog;
        _stageId = initialStageId;
        _entryId = initialEntryId;
        _supportedCapabilities = supportedCapabilities;
    }

    public string StageId => _stageId;
    public string EntryId => _entryId;
    public long SimulationStep => _simulationStep;
    public ulong SupportedCapabilities => _supportedCapabilities;
    public IReadOnlyCollection<string> Flags => _flags;
    public IReadOnlyDictionary<string, int> Progress => _progress;

    public void RegisterParticipant(ISaveParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        if (string.Equals(participant.SectionId, CoreSectionId, StringComparison.Ordinal))
            throw new ArgumentException($"Section ID '{CoreSectionId}' is reserved.", nameof(participant));
        for (int i = 0; i < _participants.Count; i++)
        {
            if (string.Equals(_participants[i].SectionId, participant.SectionId, StringComparison.Ordinal))
                throw new InvalidOperationException($"Participant '{participant.SectionId}' is already registered.");
        }
        _participants.Add(participant);
    }

    public void SetLocation(string stageId, string entryId, long simulationStep)
    {
        if (!_catalog.TryGetEntry(stageId, entryId, out _))
            throw new ArgumentException($"Stage '{stageId}' / entry '{entryId}' does not exist in catalog.");
        _stageId = stageId;
        _entryId = entryId;
        _simulationStep = simulationStep;
    }

    public bool HasFlag(string flag) => _flags.Contains(flag);
    public void SetFlag(string flag) { ArgumentException.ThrowIfNullOrWhiteSpace(flag); _flags.Add(flag); }
    public bool ClearFlag(string flag) => _flags.Remove(flag);

    public int GetProgress(string key) => _progress.TryGetValue(key, out int v) ? v : 0;
    public void SetProgress(string key, int value) { ArgumentException.ThrowIfNullOrWhiteSpace(key); _progress[key] = value; }

    /// <summary>Captures an immutable in-memory checkpoint archive (Zstandard-compressed with checksum).</summary>
    public byte[] CaptureBytes(
        StageTransitionCoordinator? transitionCoordinator = null,
        CheckpointTransitionPolicy transitionPolicy = CheckpointTransitionPolicy.RejectDuringTransition,
        ulong requiredCapabilities = 0)
    {
        if (transitionCoordinator is { IsTransitionInProgress: true } &&
            transitionPolicy == CheckpointTransitionPolicy.RejectDuringTransition)
        {
            throw new InvalidOperationException("Cannot capture checkpoint while a stage transition is in progress.");
        }

        if ((requiredCapabilities & ~_supportedCapabilities) != 0)
            throw new InvalidOperationException("Required capabilities exceed coordinator supported capabilities.");

        var archive = BuildArchive(new CoreSectionParticipant(this, CurrentCheckpointFormatVersion, requiredCapabilities));
        return archive.SaveToBytes();
    }

    /// <summary>
    /// Validates and restores a checkpoint atomically. If archive integrity, version, capabilities,
    /// stage/entry catalog validation, or any participant fails, all state is rolled back to the
    /// exact pre-restore snapshot.
    /// </summary>
    public CheckpointHeader RestoreBytes(ReadOnlySpan<byte> checkpointBytes)
    {
        if (checkpointBytes.IsEmpty)
            throw new InvalidDataException("Checkpoint payload is empty.");

        // 1. Validate core section into a staged probe WITHOUT touching live state.
        var stagedCore = new StagedCoreReader();
        var probeArchive = new SaveArchiveBase();
        probeArchive.RegisterParticipant(stagedCore);
        using (var probeStream = new MemoryStream(checkpointBytes.ToArray(), writable: false))
        {
            probeArchive.Load(probeStream);
        }

        if (!stagedCore.WasRead)
            throw new InvalidDataException("Checkpoint archive is missing core section.");
        if (stagedCore.Header.CheckpointFormatVersion != CurrentCheckpointFormatVersion)
            throw new NotSupportedException($"Unsupported checkpoint format version {stagedCore.Header.CheckpointFormatVersion}.");
        if ((stagedCore.Header.RequiredCapabilities & ~_supportedCapabilities) != 0)
            throw new NotSupportedException($"Checkpoint requires unsupported capabilities 0x{stagedCore.Header.RequiredCapabilities:X}.");
        if (!_catalog.TryGetEntry(stagedCore.Header.StageId, stagedCore.Header.EntryId, out _))
            throw new InvalidDataException($"Checkpoint references unknown stage '{stagedCore.Header.StageId}' or entry '{stagedCore.Header.EntryId}'.");

        // 2. Capture full rollback snapshot of current valid state before mutating any participant.
        byte[] rollbackSnapshot = CaptureBytes();

        // 3. Apply incoming checkpoint to core + all registered participants.
        try
        {
            var restoreArchive = BuildArchive(new CoreSectionParticipant(this, CurrentCheckpointFormatVersion, 0));
            using var restoreStream = new MemoryStream(checkpointBytes.ToArray(), writable: false);
            restoreArchive.Load(restoreStream);
            return stagedCore.Header;
        }
        catch
        {
            // Roll back all participants and core state to the exact pre-restore state.
            var rollbackArchive = BuildArchive(new CoreSectionParticipant(this, CurrentCheckpointFormatVersion, 0));
            using var rollbackStream = new MemoryStream(rollbackSnapshot, writable: false);
            rollbackArchive.Load(rollbackStream);
            throw;
        }
    }

    private SaveArchiveBase BuildArchive(ISaveParticipant coreParticipant)
    {
        var archive = new SaveArchiveBase { CompressWithZstandard = true };
        archive.RegisterParticipant(coreParticipant);
        for (int i = 0; i < _participants.Count; i++)
            archive.RegisterParticipant(_participants[i]);
        return archive;
    }

    private sealed class CoreSectionParticipant(CheckpointCoordinator owner, uint formatVersion, ulong requiredCapabilities) : ISaveParticipant
    {
        public string SectionId => CoreSectionId;
        public uint SchemaVersion => 1;

        public void WriteState(BinaryWriter writer)
        {
            writer.Write(formatVersion);
            writer.Write(requiredCapabilities);
            writer.Write(owner._stageId);
            writer.Write(owner._entryId);
            writer.Write(owner._simulationStep);

            // Deterministic sorted flag serialization.
            var sortedFlags = owner._flags.ToArray();
            Array.Sort(sortedFlags, StringComparer.Ordinal);
            writer.Write(sortedFlags.Length);
            for (int i = 0; i < sortedFlags.Length; i++)
                writer.Write(sortedFlags[i]);

            // Deterministic sorted progress serialization.
            var sortedKeys = owner._progress.Keys.ToArray();
            Array.Sort(sortedKeys, StringComparer.Ordinal);
            writer.Write(sortedKeys.Length);
            for (int i = 0; i < sortedKeys.Length; i++)
            {
                writer.Write(sortedKeys[i]);
                writer.Write(owner._progress[sortedKeys[i]]);
            }
        }

        public void ReadState(BinaryReader reader, uint schemaVersion)
        {
            if (schemaVersion != 1)
                throw new NotSupportedException($"Unsupported core checkpoint schema version {schemaVersion}.");

            uint fmt = reader.ReadUInt32();
            if (fmt != CurrentCheckpointFormatVersion)
                throw new NotSupportedException($"Unsupported checkpoint format version {fmt}.");

            ulong caps = reader.ReadUInt64();
            if ((caps & ~owner._supportedCapabilities) != 0)
                throw new NotSupportedException($"Checkpoint requires unsupported capabilities 0x{caps:X}.");

            string stageId = reader.ReadString();
            string entryId = reader.ReadString();
            long simStep = reader.ReadInt64();

            int flagCount = reader.ReadInt32();
            if (flagCount < 0 || flagCount > 65536)
                throw new InvalidDataException("Invalid flag count.");
            var flags = new string[flagCount];
            for (int i = 0; i < flagCount; i++)
                flags[i] = reader.ReadString();

            int progCount = reader.ReadInt32();
            if (progCount < 0 || progCount > 65536)
                throw new InvalidDataException("Invalid progress count.");
            var prog = new (string Key, int Value)[progCount];
            for (int i = 0; i < progCount; i++)
                prog[i] = (reader.ReadString(), reader.ReadInt32());

            owner._stageId = stageId;
            owner._entryId = entryId;
            owner._simulationStep = simStep;
            owner._flags.Clear();
            for (int i = 0; i < flags.Length; i++)
                owner._flags.Add(flags[i]);
            owner._progress.Clear();
            for (int i = 0; i < prog.Length; i++)
                owner._progress[prog[i].Key] = prog[i].Value;
        }
    }

    private sealed class StagedCoreReader : ISaveParticipant
    {
        public string SectionId => CoreSectionId;
        public uint SchemaVersion => 1;
        public bool WasRead { get; private set; }
        public CheckpointHeader Header { get; private set; }

        public void WriteState(BinaryWriter writer) => throw new NotSupportedException();

        public void ReadState(BinaryReader reader, uint schemaVersion)
        {
            uint fmt = reader.ReadUInt32();
            ulong caps = reader.ReadUInt64();
            string stageId = reader.ReadString();
            string entryId = reader.ReadString();
            long simStep = reader.ReadInt64();
            Header = new CheckpointHeader(fmt, caps, stageId, entryId, simStep);
            WasRead = true;
        }
    }
}
