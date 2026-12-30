using Smoke.Persistence;

namespace Smoke.World;

/// <summary>Generational handle identifying one active participant spawned by an <see cref="EncounterDirector"/>.</summary>
public readonly record struct EncounterParticipantHandle(
    int EncounterId,
    int WaveIndex,
    int SlotIndex,
    uint Generation)
{
    public bool IsValid => Generation != 0;
}

/// <summary>Immutable definition of one encounter wave.</summary>
public readonly record struct EncounterWaveDefinition(
    int WaveId,
    int TotalToSpawn,
    int MaxConcurrentActive,
    long DelayMicroseconds = 0,
    int RequiredConditionId = 0);

/// <summary>Immutable definition of an encounter composed of ordered waves.</summary>
public sealed class EncounterDefinition
{
    public EncounterDefinition(int encounterId, ReadOnlySpan<EncounterWaveDefinition> waves, int ownerTag = 0)
    {
        if (waves.IsEmpty)
            throw new ArgumentException("Encounter requires at least one wave.", nameof(waves));
        for (int i = 0; i < waves.Length; i++)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(waves[i].TotalToSpawn);
            ArgumentOutOfRangeException.ThrowIfNegative(waves[i].DelayMicroseconds);
            if (waves[i].TotalToSpawn > 0 && waves[i].MaxConcurrentActive <= 0)
                throw new ArgumentOutOfRangeException(nameof(waves), "MaxConcurrentActive must be positive when TotalToSpawn > 0.");
        }

        EncounterId = encounterId;
        OwnerTag = ownerTag;
        Waves = waves.ToArray();
    }

    public int EncounterId { get; }
    public int OwnerTag { get; }
    public EncounterWaveDefinition[] Waves { get; }
}

/// <summary>Lifecycle state of an encounter.</summary>
public enum EncounterState : byte
{
    Idle = 0,
    Running = 1,
    Completed = 2,
    Cancelled = 3
}

/// <summary>Consumer callback to spawn one participant for an encounter wave. Returns false if spawn failed or budget unavailable.</summary>
public delegate bool EncounterSpawnCallback(int encounterId, int waveId, EncounterParticipantHandle handle);

/// <summary>Consumer callback to despawn an active participant (e.g. on cancel or unload).</summary>
public delegate void EncounterDespawnCallback(EncounterParticipantHandle handle);

/// <summary>
/// Opt-in, domain-agnostic encounter and wave coordinator.
/// Manages wave activation, delays, condition gates, concurrent spawn caps, generational participant handles,
/// cancellation, unload cleanup, and mid-wave checkpoint serialization without coding AI, species, or rewards.
/// </summary>
public sealed class EncounterDirector : ISaveParticipant
{
    private struct ActiveSlot
    {
        public bool Occupied;
        public int WaveIndex;
        public uint Generation;
    }

    private readonly EncounterDefinition _definition;
    private readonly ActiveSlot[] _slots;
    private EncounterState _state = EncounterState.Idle;
    private int _waveIndex;
    private long _waveDelayRemainingUs;
    private int _spawnedInWave;
    private int _activeInWave;
    private int _completedInWave;
    private int _completionEmissions;
    private uint _generationCounter = 1;

    public EncounterDirector(EncounterDefinition definition, int maxSlots = 64, string saveSectionId = "world.encounter")
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSlots);
        ArgumentException.ThrowIfNullOrWhiteSpace(saveSectionId);

        _definition = definition;
        _slots = new ActiveSlot[maxSlots];
        SectionId = saveSectionId;
    }

    public EncounterDefinition Definition => _definition;
    public string SectionId { get; }
    public uint SchemaVersion => 1;
    public EncounterState State => _state;
    public int CurrentWaveIndex => _waveIndex;
    public int ActiveParticipantCount => _activeInWave;
    public int SpawnedInCurrentWave => _spawnedInWave;
    public int CompletedInCurrentWave => _completedInWave;
    public int CompletionEmissionCount => _completionEmissions;

    public bool TryStart()
    {
        if (_state == EncounterState.Running || _state == EncounterState.Completed)
            return false;

        _state = EncounterState.Running;
        BeginWave(0);
        return true;
    }

    /// <summary>
    /// Advances the encounter by <paramref name="deltaMicroseconds"/>.
    /// Does zero work when the encounter is not <see cref="EncounterState.Running"/>.
    /// </summary>
    public void Step(
        long deltaMicroseconds,
        EncounterSpawnCallback trySpawn,
        Func<int, bool>? evaluateCondition = null,
        Action<int>? onWaveStarted = null,
        Action<int>? onEncounterCompleted = null)
    {
        if (_state != EncounterState.Running)
            return;

        ArgumentOutOfRangeException.ThrowIfNegative(deltaMicroseconds);
        ArgumentNullException.ThrowIfNull(trySpawn);

        while (_state == EncounterState.Running)
        {
            var wave = _definition.Waves[_waveIndex];

            // 1. Wait for wave delay.
            if (_waveDelayRemainingUs > 0)
            {
                if (deltaMicroseconds < _waveDelayRemainingUs)
                {
                    _waveDelayRemainingUs -= deltaMicroseconds;
                    return;
                }
                deltaMicroseconds -= _waveDelayRemainingUs;
                _waveDelayRemainingUs = 0;
            }

            // 2. Wait for optional objective/condition gate before spawning the first participant.
            if (_spawnedInWave == 0 && wave.RequiredConditionId != 0)
            {
                if (evaluateCondition is null || !evaluateCondition(wave.RequiredConditionId))
                    return;
            }

            if (_spawnedInWave == 0 && _completedInWave == 0)
                onWaveStarted?.Invoke(wave.WaveId);

            // 3. Handle empty wave immediately.
            if (wave.TotalToSpawn == 0)
            {
                AdvanceWaveOrComplete(onEncounterCompleted);
                continue;
            }

            // 4. Spawn up to concurrent cap and remaining total.
            while (_spawnedInWave < wave.TotalToSpawn && _activeInWave < wave.MaxConcurrentActive)
            {
                int slot = FindFreeSlot();
                if (slot < 0)
                    break;

                uint gen = NextGeneration();
                var handle = new EncounterParticipantHandle(_definition.EncounterId, _waveIndex, slot, gen);
                if (!trySpawn(_definition.EncounterId, wave.WaveId, handle))
                    break; // Consumer spawn failed or budget temporarily exhausted; retry next tick.

                _slots[slot] = new ActiveSlot { Occupied = true, WaveIndex = _waveIndex, Generation = gen };
                _spawnedInWave++;
                _activeInWave++;
            }

            // 5. Check wave completion.
            if (_completedInWave >= wave.TotalToSpawn && _activeInWave == 0)
            {
                AdvanceWaveOrComplete(onEncounterCompleted);
                continue;
            }

            return;
        }
    }

    /// <summary>
    /// Reports that a participant exited/was defeated. Rejects stale handles from previous waves,
    /// cancelled encounters, or duplicate exit notifications.
    /// </summary>
    public bool NotifyParticipantExited(EncounterParticipantHandle handle, Action<int>? onEncounterCompleted = null)
    {
        if (_state != EncounterState.Running || !handle.IsValid)
            return false;
        if (handle.EncounterId != _definition.EncounterId || handle.WaveIndex != _waveIndex)
            return false;
        if ((uint)handle.SlotIndex >= (uint)_slots.Length)
            return false;

        ref var slot = ref _slots[handle.SlotIndex];
        if (!slot.Occupied || slot.Generation != handle.Generation || slot.WaveIndex != _waveIndex)
            return false;

        slot.Occupied = false;
        slot.Generation = NextGeneration();
        _activeInWave--;
        _completedInWave++;

        var wave = _definition.Waves[_waveIndex];
        if (_completedInWave >= wave.TotalToSpawn && _activeInWave == 0)
            AdvanceWaveOrComplete(onEncounterCompleted);

        return true;
    }

    /// <summary>Cancels the encounter and despawns all currently active participants via <paramref name="despawn"/>.</summary>
    public void Cancel(EncounterDespawnCallback? despawn = null)
    {
        if (_state != EncounterState.Running)
            return;

        _state = EncounterState.Cancelled;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].Occupied)
            {
                var handle = new EncounterParticipantHandle(_definition.EncounterId, _slots[i].WaveIndex, i, _slots[i].Generation);
                _slots[i].Occupied = false;
                _slots[i].Generation = NextGeneration();
                despawn?.Invoke(handle);
            }
        }
        _activeInWave = 0;
    }

    public bool CancelIfOwnerTagMatches(int ownerTag, EncounterDespawnCallback? despawn = null)
    {
        if (_definition.OwnerTag != ownerTag || _state != EncounterState.Running)
            return false;
        Cancel(despawn);
        return true;
    }

    /// <summary>Copies currently active participant handles into <paramref name="destination"/> for checkpoint synchronization.</summary>
    public int CopyActiveHandles(Span<EncounterParticipantHandle> destination)
    {
        int written = 0;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].Occupied)
            {
                if (written >= destination.Length)
                    throw new ArgumentException("Destination span is too small.", nameof(destination));
                destination[written++] = new EncounterParticipantHandle(_definition.EncounterId, _slots[i].WaveIndex, i, _slots[i].Generation);
            }
        }
        return written;
    }

    private void BeginWave(int waveIndex)
    {
        _waveIndex = waveIndex;
        _waveDelayRemainingUs = _definition.Waves[waveIndex].DelayMicroseconds;
        _spawnedInWave = 0;
        _activeInWave = 0;
        _completedInWave = 0;
    }

    private void AdvanceWaveOrComplete(Action<int>? onEncounterCompleted)
    {
        if (_waveIndex + 1 < _definition.Waves.Length)
        {
            BeginWave(_waveIndex + 1);
        }
        else
        {
            _state = EncounterState.Completed;
            _completionEmissions++;
            onEncounterCompleted?.Invoke(_definition.EncounterId);
        }
    }

    private int FindFreeSlot()
    {
        for (int i = 0; i < _slots.Length; i++)
            if (!_slots[i].Occupied)
                return i;
        return -1;
    }

    private uint NextGeneration()
    {
        uint next = unchecked(++_generationCounter);
        if (next == 0) next = ++_generationCounter;
        return next;
    }

    public void WriteState(BinaryWriter writer)
    {
        writer.Write((byte)_state);
        writer.Write(_waveIndex);
        writer.Write(_waveDelayRemainingUs);
        writer.Write(_spawnedInWave);
        writer.Write(_activeInWave);
        writer.Write(_completedInWave);
        writer.Write(_completionEmissions);
        writer.Write(_generationCounter);

        int occupiedCount = 0;
        for (int i = 0; i < _slots.Length; i++)
            if (_slots[i].Occupied) occupiedCount++;

        writer.Write(occupiedCount);
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].Occupied)
            {
                writer.Write(i);
                writer.Write(_slots[i].WaveIndex);
                writer.Write(_slots[i].Generation);
            }
        }
    }

    public void ReadState(BinaryReader reader, uint schemaVersion)
    {
        if (schemaVersion != 1)
            throw new NotSupportedException($"Unsupported encounter schema version {schemaVersion}.");

        _state = (EncounterState)reader.ReadByte();
        _waveIndex = reader.ReadInt32();
        _waveDelayRemainingUs = reader.ReadInt64();
        _spawnedInWave = reader.ReadInt32();
        _activeInWave = reader.ReadInt32();
        _completedInWave = reader.ReadInt32();
        _completionEmissions = reader.ReadInt32();
        _generationCounter = reader.ReadUInt32();

        Array.Clear(_slots);
        int occupiedCount = reader.ReadInt32();
        for (int i = 0; i < occupiedCount; i++)
        {
            int slotIdx = reader.ReadInt32();
            int waveIdx = reader.ReadInt32();
            uint gen = reader.ReadUInt32();
            if ((uint)slotIdx < (uint)_slots.Length)
                _slots[slotIdx] = new ActiveSlot { Occupied = true, WaveIndex = waveIdx, Generation = gen };
        }
    }
}
