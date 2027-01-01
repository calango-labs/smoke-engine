using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Audio;

/// <summary>Snapshot of mixer voice usage and output state.</summary>
public readonly record struct AudioMixerStats(
    int ActiveVoices,
    int MaxVoices,
    int PeakVoices,
    long StolenVoices,
    long DroppedVoices,
    long RenderedFrames,
    int SampleRate,
    string BackendName,
    bool IsHardwareActive,
    long Underruns);

/// <summary>Zero-allocation, lock-free software 3D audio mixer and bus router.</summary>
internal sealed class AudioMixer
{
    public const int DefaultSampleRate = 48000;
    public const int DefaultMaxVoices = 64;
    private const int SubBlockFrames = 256;
    private const int StreamScratchFrames = SubBlockFrames * 4;
    private const float Sqrt2 = 1.41421356f;
    private const float SilenceThreshold = 1e-6f;
    private const float SoftLimiterThreshold = 0.9f;
    private const int LifecycleRingCapacity = 2048;
    private const int LifecycleRingMask = LifecycleRingCapacity - 1;

    private struct VoiceSlot
    {
        public bool Active;
        public bool Paused;
        public bool HasRendered;
        public uint Generation;
        public long FullGeneration;
        public AudioClip? Clip;
        public IAudioStreamSource? StreamSource;
        public double SamplePosition;
        public float StreamCarry0L;
        public float StreamCarry0R;
        public float StreamCarry1L;
        public float StreamCarry1R;
        public int StreamCarryCount;
        public AudioBus Bus;
        public float Volume;
        public float Pitch;
        public float Pan;
        public bool Loop;
        public bool Spatial;
        public Vector3 Position;
        public Vector3 Velocity;
        public float MinDistance;
        public float MaxDistance;
        public float Rolloff;
        public AudioDistanceModel DistanceModel;
        public float DopplerFactor;
        public byte Priority;
        public float Occlusion;
        public float CurrentOcclusion;
        public float ReverbSend;
        public float LowPassL;
        public float LowPassR;
        public bool FilterInitialized;
        public float CurrentLeftGain;
        public float CurrentRightGain;
    }

    private struct ControlVoiceSlot
    {
        public bool Active;
        public uint Generation;
        public long FullGeneration;
        public AudioBus Bus;
        public byte Priority;
        public bool Loop;
        public bool Spatial;
        public float Volume;
        public Vector3 Position;
        public float MinDistance;
        public float MaxDistance;
        public float Rolloff;
        public AudioDistanceModel DistanceModel;
        public float Pan;
        public bool Is2DStereo;
    }

    private struct VoiceParamSnapshot
    {
        public int Seq;
        public long FullGeneration;
        public Vector3 Position;
        public Vector3 Velocity;
        public float Volume;
        public float Pitch;
        public float Occlusion;
        public byte Paused;
    }

    private enum LifecycleCommandKind : byte
    {
        PlayClip = 1,
        PlayStream = 2,
        ClearReverb = 3
    }

    private struct LifecycleCommand
    {
        public LifecycleCommandKind Kind;
        public int SlotIndex;
        public uint Generation;
        public long FullGeneration;
        public long StopAllEpoch;
        public long StopBusEpoch;
        public AudioClip? Clip;
        public IAudioStreamSource? StreamSource;
        public AudioBus Bus;
        public float Volume;
        public float Pitch;
        public float Pan;
        public bool Loop;
        public bool Spatial;
        public Vector3 Position;
        public Vector3 Velocity;
        public float MinDistance;
        public float MaxDistance;
        public float Rolloff;
        public AudioDistanceModel DistanceModel;
        public float DopplerFactor;
        public byte Priority;
        public float Occlusion;
        public float ReverbSend;
    }

    // Render-thread-owned voice state (never touched by control threads).
    private readonly VoiceSlot[] _voices;
    private readonly float[] _streamScratch = new float[StreamScratchFrames * 2];
    private readonly float[] _voiceScratch = new float[SubBlockFrames * 2];
    private AudioListener _renderListener = AudioListener.Default;
    private AudioReverbSettings _renderReverbSettings = AudioReverbSettings.None;
    private AudioDesensitizationState _renderDesensitization = AudioDesensitizationState.None;
    private long _renderStopAllEpoch;
    private readonly long[] _renderStopBusEpoch = new long[AudioBusConstants.Count];
    private float _currentDesensitizationIntensity;
    private float _currentRingingGain;
    private float _currentAmbientAttenuation;
    private float _masterMuffleL;
    private float _masterMuffleR;
    private bool _masterMuffleInitialized;
    private double _tinnitusPhase1;
    private double _tinnitusPhase2;

    // Control-thread-owned state serialized by _controlSync (never acquired by Render).
    private readonly Lock _controlSync = new();
    private readonly ControlVoiceSlot[] _controlSlots;
    private long _nextFullGeneration;
    private int _activeVoices;
    private int _peakVoices;
    private long _stolenVoices;
    private long _droppedVoices;

    // Wait-free cross-thread channels between control threads and Render.
    private readonly LifecycleCommand[] _lifecycleRing = new LifecycleCommand[LifecycleRingCapacity];
    private int _lifecycleHead;
    private int _lifecycleTail;
    private readonly VoiceParamSnapshot[] _voiceParams;
    private readonly long[] _minLiveGen;
    private readonly long[] _renderRetiredGen;
    private long _stopAllEpoch;
    private readonly long[] _stopBusEpoch = new long[AudioBusConstants.Count];
    private readonly float[] _busVolumes = new float[AudioBusConstants.Count];
    private readonly int[] _busMuted = new int[AudioBusConstants.Count];
    private readonly int[] _busPaused = new int[AudioBusConstants.Count];

    private int _listenerSeq;
    private AudioListener _listener = AudioListener.Default;
    private int _reverbSeq;
    private AudioReverbSettings _reverbSettings = AudioReverbSettings.None;
    private int _desensSeq;
    private AudioDesensitizationState _desensitization = AudioDesensitizationState.None;

    private AudioReverbProcessor? _reverb;
    private float[]? _reverbSendScratch;
    private long _renderedFrames;

    public AudioMixer(int maxVoices = DefaultMaxVoices, int sampleRate = DefaultSampleRate)
    {
        if (maxVoices is < 1 or > 512)
            throw new ArgumentOutOfRangeException(nameof(maxVoices), "MaxVoices must be between 1 and 512.");
        if (sampleRate is < 8000 or > 192000)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "SampleRate must be between 8000 and 192000 Hz.");

        SampleRate = sampleRate;
        _voices = new VoiceSlot[maxVoices];
        _controlSlots = new ControlVoiceSlot[maxVoices];
        _voiceParams = new VoiceParamSnapshot[maxVoices];
        _minLiveGen = new long[maxVoices];
        _renderRetiredGen = new long[maxVoices];
        Array.Fill(_busVolumes, 1f);
    }

    public int SampleRate { get; }
    public int MaxVoices => _voices.Length;

    public AudioListener Listener
    {
        get { lock (_controlSync) return _listener; }
        set
        {
            lock (_controlSync)
            {
                Interlocked.Increment(ref _listenerSeq);
                _listener = value;
                Interlocked.Increment(ref _listenerSeq);
            }
        }
    }

    public AudioReverbSettings Reverb
    {
        get { lock (_controlSync) return _reverbSettings; }
        set
        {
            value.Validate();
            lock (_controlSync)
            {
                if (value.WetMix > 1e-5f)
                {
                    _reverbSendScratch ??= new float[SubBlockFrames * 2];
                    if (Volatile.Read(ref _reverb) is null)
                        Volatile.Write(ref _reverb, new AudioReverbProcessor(SampleRate));
                }
                else if (_reverbSettings.WetMix <= 1e-5f && Volatile.Read(ref _reverb) is not null)
                {
                    TryEnqueueLifecycleLocked(new LifecycleCommand { Kind = LifecycleCommandKind.ClearReverb });
                }

                Interlocked.Increment(ref _reverbSeq);
                _reverbSettings = value;
                Interlocked.Increment(ref _reverbSeq);
            }
        }
    }

    public AudioDesensitizationState AuditoryDesensitization
    {
        get { lock (_controlSync) return _desensitization; }
        set
        {
            value.Validate();
            lock (_controlSync)
            {
                Interlocked.Increment(ref _desensSeq);
                _desensitization = value;
                Interlocked.Increment(ref _desensSeq);
            }
        }
    }

    public float GetBusVolume(AudioBus bus)
    {
        AudioBusConstants.Validate(bus);
        return Volatile.Read(ref _busVolumes[(int)bus]);
    }

    public void SetBusVolume(AudioBus bus, float volume)
    {
        AudioBusConstants.Validate(bus);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(volume);
        Volatile.Write(ref _busVolumes[(int)bus], Math.Clamp(volume, 0f, 2f));
    }

    public bool IsBusMuted(AudioBus bus)
    {
        AudioBusConstants.Validate(bus);
        return Volatile.Read(ref _busMuted[(int)bus]) != 0;
    }

    public void SetBusMuted(AudioBus bus, bool muted)
    {
        AudioBusConstants.Validate(bus);
        Volatile.Write(ref _busMuted[(int)bus], muted ? 1 : 0);
    }

    public void SetBusPaused(AudioBus bus, bool paused)
    {
        AudioBusConstants.Validate(bus);
        Volatile.Write(ref _busPaused[(int)bus], paused ? 1 : 0);
    }

    public AudioVoiceHandle Play(AudioClip clip, in AudioPlayOptions options)
    {
        ArgumentNullException.ThrowIfNull(clip);
        options.Validate();
        return PlayCore(clip, streamSource: null, is2DStereo: !options.Spatial && clip.Channels == 2, in options);
    }

    public AudioVoiceHandle PlayStream(IAudioStreamSource source, in AudioPlayOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        options.Validate();
        return PlayCore(clip: null, streamSource: source, is2DStereo: !options.Spatial && source.Channels == 2, in options);
    }

    private AudioVoiceHandle PlayCore(AudioClip? clip, IAudioStreamSource? streamSource, bool is2DStereo, in AudioPlayOptions options)
    {
        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();

            var stolen = false;
            var slotIndex = FindFreeSlotLocked();
            if (slotIndex < 0)
            {
                ComputeTargetGainsLocked(in options, is2DStereo, out var incomingLeft, out var incomingRight);
                var incomingAudibility = MathF.Max(incomingLeft, incomingRight);
                slotIndex = FindStealCandidateLocked(options.Priority, incomingAudibility);
                if (slotIndex < 0)
                {
                    _droppedVoices++;
                    return AudioVoiceHandle.Invalid;
                }
                stolen = true;
            }

            if (!HasLifecycleRingSpaceLocked())
            {
                _droppedVoices++;
                return AudioVoiceHandle.Invalid;
            }

            ref var slot = ref _controlSlots[slotIndex];
            var generation = slot.Generation + 1;
            if (generation == 0)
                generation = 1;
            var fullGen = ++_nextFullGeneration;

            if (stolen)
            {
                _stolenVoices++;
                _activeVoices--;
            }

            slot = new ControlVoiceSlot
            {
                Active = true,
                Generation = generation,
                FullGeneration = fullGen,
                Bus = options.Bus,
                Priority = options.Priority,
                Loop = options.Loop,
                Spatial = options.Spatial,
                Volume = options.Volume,
                Position = options.Position,
                MinDistance = options.MinDistance,
                MaxDistance = options.MaxDistance,
                Rolloff = options.Rolloff,
                DistanceModel = options.DistanceModel,
                Pan = options.Pan,
                Is2DStereo = is2DStereo
            };

            ref var param = ref _voiceParams[slotIndex];
            Interlocked.Increment(ref param.Seq);
            param.FullGeneration = fullGen;
            param.Position = options.Position;
            param.Velocity = options.Velocity;
            param.Volume = options.Volume;
            param.Pitch = options.Pitch;
            param.Occlusion = options.Occlusion;
            param.Paused = 0;
            Interlocked.Increment(ref param.Seq);

            Interlocked.Exchange(ref _minLiveGen[slotIndex], fullGen);

            TryEnqueueLifecycleLocked(new LifecycleCommand
            {
                Kind = clip is not null ? LifecycleCommandKind.PlayClip : LifecycleCommandKind.PlayStream,
                SlotIndex = slotIndex,
                Generation = generation,
                FullGeneration = fullGen,
                StopAllEpoch = Volatile.Read(ref _stopAllEpoch),
                StopBusEpoch = Volatile.Read(ref _stopBusEpoch[(int)options.Bus]),
                Clip = clip,
                StreamSource = streamSource,
                Bus = options.Bus,
                Volume = options.Volume,
                Pitch = options.Pitch,
                Pan = options.Pan,
                Loop = options.Loop,
                Spatial = options.Spatial,
                Position = options.Position,
                Velocity = options.Velocity,
                MinDistance = options.MinDistance,
                MaxDistance = options.MaxDistance,
                Rolloff = options.Rolloff,
                DistanceModel = options.DistanceModel,
                DopplerFactor = options.DopplerFactor,
                Priority = options.Priority,
                Occlusion = options.Occlusion,
                ReverbSend = options.ReverbSend
            });

            _activeVoices++;
            if (_activeVoices > _peakVoices)
                _peakVoices = _activeVoices;

            return new AudioVoiceHandle((uint)slotIndex, generation);
        }
    }

    public bool IsPlaying(AudioVoiceHandle handle)
    {
        if (!handle.IsValid)
            return false;
        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();
            var index = (int)handle.Index;
            return (uint)index < (uint)_controlSlots.Length &&
                   _controlSlots[index].Active &&
                   _controlSlots[index].Generation == handle.Generation;
        }
    }

    public void Stop(AudioVoiceHandle handle)
    {
        if (!handle.IsValid)
            return;
        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();
            var index = (int)handle.Index;
            if ((uint)index < (uint)_controlSlots.Length &&
                _controlSlots[index].Active &&
                _controlSlots[index].Generation == handle.Generation)
            {
                ref var slot = ref _controlSlots[index];
                slot.Active = false;
                _activeVoices--;
                Interlocked.Exchange(ref _minLiveGen[index], slot.FullGeneration + 1);
            }
        }
    }

    public void StopBus(AudioBus bus)
    {
        AudioBusConstants.Validate(bus);
        if (bus == AudioBus.Master)
        {
            StopAll();
            return;
        }

        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();
            Interlocked.Increment(ref _stopBusEpoch[(int)bus]);
            for (var i = 0; i < _controlSlots.Length; i++)
            {
                ref var slot = ref _controlSlots[i];
                if (slot.Active && slot.Bus == bus)
                {
                    slot.Active = false;
                    _activeVoices--;
                    Interlocked.Exchange(ref _minLiveGen[i], slot.FullGeneration + 1);
                }
            }
        }
    }

    public void StopAll()
    {
        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();
            Interlocked.Increment(ref _stopAllEpoch);
            for (var i = 0; i < _controlSlots.Length; i++)
            {
                ref var slot = ref _controlSlots[i];
                if (slot.Active)
                {
                    slot.Active = false;
                    _activeVoices--;
                    Interlocked.Exchange(ref _minLiveGen[i], slot.FullGeneration + 1);
                }
            }
        }
    }

    public void SetPaused(AudioVoiceHandle handle, bool paused)
    {
        if (!handle.IsValid)
            return;
        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();
            var index = (int)handle.Index;
            if ((uint)index >= (uint)_controlSlots.Length)
                return;
            ref var slot = ref _controlSlots[index];
            if (!slot.Active || slot.Generation != handle.Generation)
                return;

            ref var param = ref _voiceParams[index];
            Interlocked.Increment(ref param.Seq);
            param.Paused = paused ? (byte)1 : (byte)0;
            Interlocked.Increment(ref param.Seq);
        }
    }

    public void SetVoicePosition(AudioVoiceHandle handle, Vector3 position, Vector3 velocity = default)
    {
        if (!handle.IsValid)
            return;
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(velocity);

        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();
            var index = (int)handle.Index;
            if ((uint)index >= (uint)_controlSlots.Length)
                return;
            ref var slot = ref _controlSlots[index];
            if (!slot.Active || slot.Generation != handle.Generation)
                return;

            slot.Position = position;
            ref var param = ref _voiceParams[index];
            Interlocked.Increment(ref param.Seq);
            param.Position = position;
            param.Velocity = velocity;
            Interlocked.Increment(ref param.Seq);
        }
    }

    public void SetVoiceVolume(AudioVoiceHandle handle, float volume)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(volume);
        if (!handle.IsValid)
            return;

        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();
            var index = (int)handle.Index;
            if ((uint)index >= (uint)_controlSlots.Length)
                return;
            ref var slot = ref _controlSlots[index];
            if (!slot.Active || slot.Generation != handle.Generation)
                return;

            slot.Volume = volume;
            ref var param = ref _voiceParams[index];
            Interlocked.Increment(ref param.Seq);
            param.Volume = volume;
            Interlocked.Increment(ref param.Seq);
        }
    }

    public void SetVoicePitch(AudioVoiceHandle handle, float pitch)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(pitch);
        if (!handle.IsValid)
            return;

        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();
            var index = (int)handle.Index;
            if ((uint)index >= (uint)_controlSlots.Length)
                return;
            ref var slot = ref _controlSlots[index];
            if (!slot.Active || slot.Generation != handle.Generation)
                return;

            ref var param = ref _voiceParams[index];
            Interlocked.Increment(ref param.Seq);
            param.Pitch = pitch;
            Interlocked.Increment(ref param.Seq);
        }
    }

    public void SetVoiceOcclusion(AudioVoiceHandle handle, float occlusion)
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(occlusion);
        if (!handle.IsValid)
            return;

        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();
            var index = (int)handle.Index;
            if ((uint)index >= (uint)_controlSlots.Length)
                return;
            ref var slot = ref _controlSlots[index];
            if (!slot.Active || slot.Generation != handle.Generation)
                return;

            ref var param = ref _voiceParams[index];
            Interlocked.Increment(ref param.Seq);
            param.Occlusion = occlusion;
            Interlocked.Increment(ref param.Seq);
        }
    }

    /// <summary>Applies a spatial voice update atomically with respect to the mixer.</summary>
    public void SetSpatialVoiceParameters(AudioVoiceHandle handle, Vector3 position, float volume, float pitch, Vector3 velocity = default)
    {
        if (!handle.IsValid)
            return;
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(velocity);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(volume);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(pitch);

        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();
            var index = (int)handle.Index;
            if ((uint)index >= (uint)_controlSlots.Length)
                return;
            ref var slot = ref _controlSlots[index];
            if (!slot.Active || slot.Generation != handle.Generation)
                return;

            slot.Position = position;
            slot.Volume = volume;
            ref var param = ref _voiceParams[index];
            Interlocked.Increment(ref param.Seq);
            param.Position = position;
            param.Velocity = velocity;
            param.Volume = volume;
            param.Pitch = pitch;
            Interlocked.Increment(ref param.Seq);
        }
    }

    public AudioMixerStats GetStats(string backendName, bool isHardwareActive, long underruns)
    {
        lock (_controlSync)
        {
            ReconcileRetiredSlotsLocked();
            return new AudioMixerStats(
                _activeVoices,
                _voices.Length,
                _peakVoices,
                _stolenVoices,
                _droppedVoices,
                Interlocked.Read(ref _renderedFrames),
                SampleRate,
                backendName,
                isHardwareActive,
                underruns);
        }
    }

    /// <summary>Renders interleaved stereo float32 frames into <paramref name="interleavedStereo"/> without locking or allocating.</summary>
    public void Render(Span<float> interleavedStereo)
    {
        if ((interleavedStereo.Length & 1) != 0)
            throw new ArgumentException("Interleaved stereo output buffer length must be even.", nameof(interleavedStereo));

        interleavedStereo.Clear();
        var totalFrames = interleavedStereo.Length / 2;
        if (totalFrames == 0)
            return;

        var frameOffset = 0;
        while (frameOffset < totalFrames)
        {
            var frames = Math.Min(SubBlockFrames, totalFrames - frameOffset);
            var block = interleavedStereo.Slice(frameOffset * 2, frames * 2);

            RenderSubBlock(block, frames);
            Interlocked.Add(ref _renderedFrames, frames);

            ApplySoftLimiter(block);
            frameOffset += frames;
        }
    }

    private void RenderSubBlock(Span<float> block, int frames)
    {
        SnapshotGlobalParameters();
        var reverb = Volatile.Read(ref _reverb);
        SyncEpochsAndDrainLifecycle(reverb);

        var activeCount = 0;
        for (var i = 0; i < _voices.Length; i++)
        {
            ref var voice = ref _voices[i];
            if (!voice.Active)
                continue;

            var minLive = Interlocked.Read(ref _minLiveGen[i]);
            if (voice.FullGeneration < minLive)
            {
                RetireRenderSlot(i, ref voice);
                continue;
            }

            SyncVoiceParams(i, ref voice);
            activeCount++;
        }

        var reverbActive = reverb is not null && (_renderReverbSettings.WetMix > 1e-5f || reverb.IsActive);
        var desensitizationActive =
            _renderDesensitization.Intensity01 > 1e-4f || _currentDesensitizationIntensity > 1e-4f ||
            _renderDesensitization.RingingGain01 > 1e-4f || _currentRingingGain > 1e-4f ||
            _renderDesensitization.AmbientAttenuation01 > 1e-4f || _currentAmbientAttenuation > 1e-4f;

        if (activeCount == 0 && !reverbActive && !desensitizationActive)
            return;

        var reverbSend = reverbActive && _reverbSendScratch is { } sendScratch
            ? sendScratch.AsSpan(0, frames * 2)
            : default;
        if (reverbActive)
            reverbSend.Clear();

        var masterPaused = Volatile.Read(ref _busPaused[(int)AudioBus.Master]) != 0;
        var masterMute = Volatile.Read(ref _busMuted[(int)AudioBus.Master]) != 0;
        var masterVol = masterMute ? 0f : Volatile.Read(ref _busVolumes[(int)AudioBus.Master]);
        var ambientAttenScale = 1f - 0.75f * _renderDesensitization.AmbientAttenuation01;
        var invFrames = 1f / frames;
        var hasUIVoices = false;

        for (var i = 0; i < _voices.Length; i++)
        {
            ref var voice = ref _voices[i];
            if (!voice.Active)
                continue;
            if (voice.Bus == AudioBus.UI)
            {
                hasUIVoices = true;
                continue;
            }

            RenderVoice(i, ref voice, block, reverbSend, reverbActive, masterPaused, masterVol, ambientAttenScale, invFrames, frames);
        }

        if (reverbActive && reverb is not null)
            reverb.ProcessSubBlock(reverbSend, block, frames, in _renderReverbSettings);

        if (desensitizationActive)
            ApplyDesensitization(block, frames, masterPaused, masterVol);

        if (hasUIVoices)
        {
            for (var i = 0; i < _voices.Length; i++)
            {
                ref var voice = ref _voices[i];
                if (voice.Active && voice.Bus == AudioBus.UI)
                    RenderVoice(i, ref voice, block, default, reverbActive: false, masterPaused, masterVol, 1f, invFrames, frames);
            }
        }
    }

    private void SnapshotGlobalParameters()
    {
        var seq1 = Volatile.Read(ref _listenerSeq);
        if ((seq1 & 1) == 0)
        {
            var listener = _listener;
            if (Volatile.Read(ref _listenerSeq) == seq1)
                _renderListener = listener;
        }

        seq1 = Volatile.Read(ref _reverbSeq);
        if ((seq1 & 1) == 0)
        {
            var reverb = _reverbSettings;
            if (Volatile.Read(ref _reverbSeq) == seq1)
                _renderReverbSettings = reverb;
        }

        seq1 = Volatile.Read(ref _desensSeq);
        if ((seq1 & 1) == 0)
        {
            var desens = _desensitization;
            if (Volatile.Read(ref _desensSeq) == seq1)
                _renderDesensitization = desens;
        }
    }

    private void SyncEpochsAndDrainLifecycle(AudioReverbProcessor? reverb)
    {
        var latestStopAll = Volatile.Read(ref _stopAllEpoch);
        if (latestStopAll != _renderStopAllEpoch)
        {
            for (var i = 0; i < _voices.Length; i++)
            {
                if (_voices[i].Active)
                    RetireRenderSlot(i, ref _voices[i]);
            }
            _renderStopAllEpoch = latestStopAll;
        }

        for (var bus = 0; bus < AudioBusConstants.Count; bus++)
        {
            var latestStopBus = Volatile.Read(ref _stopBusEpoch[bus]);
            if (latestStopBus != _renderStopBusEpoch[bus])
            {
                for (var i = 0; i < _voices.Length; i++)
                {
                    if (_voices[i].Active && (int)_voices[i].Bus == bus)
                        RetireRenderSlot(i, ref _voices[i]);
                }
                _renderStopBusEpoch[bus] = latestStopBus;
            }
        }

        var tail = Volatile.Read(ref _lifecycleTail);
        var head = Volatile.Read(ref _lifecycleHead);
        while (tail != head)
        {
            ref var cmd = ref _lifecycleRing[tail];
            switch (cmd.Kind)
            {
                case LifecycleCommandKind.PlayClip:
                case LifecycleCommandKind.PlayStream:
                {
                    var slotIndex = cmd.SlotIndex;
                    var minLive = Interlocked.Read(ref _minLiveGen[slotIndex]);
                    var staleEpoch = cmd.StopAllEpoch != _renderStopAllEpoch ||
                                     cmd.StopBusEpoch != _renderStopBusEpoch[(int)cmd.Bus];
                    if (!staleEpoch && cmd.FullGeneration >= minLive)
                    {
                        _voices[slotIndex] = new VoiceSlot
                        {
                            Active = true,
                            Paused = false,
                            HasRendered = false,
                            Generation = cmd.Generation,
                            FullGeneration = cmd.FullGeneration,
                            Clip = cmd.Clip,
                            StreamSource = cmd.StreamSource,
                            SamplePosition = 0.0,
                            StreamCarryCount = 0,
                            Bus = cmd.Bus,
                            Volume = cmd.Volume,
                            Pitch = cmd.Pitch,
                            Pan = cmd.Pan,
                            Loop = cmd.Loop,
                            Spatial = cmd.Spatial,
                            Position = cmd.Position,
                            Velocity = cmd.Velocity,
                            MinDistance = cmd.MinDistance,
                            MaxDistance = cmd.MaxDistance,
                            Rolloff = cmd.Rolloff,
                            DistanceModel = cmd.DistanceModel,
                            DopplerFactor = cmd.DopplerFactor,
                            Priority = cmd.Priority,
                            Occlusion = cmd.Occlusion,
                            CurrentOcclusion = cmd.Occlusion,
                            ReverbSend = cmd.ReverbSend,
                            FilterInitialized = false
                        };
                    }
                    cmd.Clip = null;
                    cmd.StreamSource = null;
                    break;
                }
                case LifecycleCommandKind.ClearReverb:
                    reverb?.Clear();
                    break;
            }

            tail = (tail + 1) & LifecycleRingMask;
        }
        Volatile.Write(ref _lifecycleTail, tail);
    }

    private void SyncVoiceParams(int slotIndex, ref VoiceSlot voice)
    {
        ref var param = ref _voiceParams[slotIndex];
        var seq1 = Volatile.Read(ref param.Seq);
        if ((seq1 & 1) != 0)
            return;

        var fullGen = param.FullGeneration;
        var pos = param.Position;
        var vel = param.Velocity;
        var vol = param.Volume;
        var pitch = param.Pitch;
        var occ = param.Occlusion;
        var paused = param.Paused;
        if (Volatile.Read(ref param.Seq) != seq1 || fullGen != voice.FullGeneration)
            return;

        voice.Position = pos;
        voice.Velocity = vel;
        voice.Volume = vol;
        voice.Pitch = pitch;
        voice.Occlusion = occ;
        voice.Paused = paused != 0;
    }

    private void RenderVoice(
        int slotIndex,
        ref VoiceSlot voice,
        Span<float> block,
        Span<float> reverbSend,
        bool reverbActive,
        bool masterPaused,
        float masterVol,
        float ambientAttenScale,
        float invFrames,
        int frames)
    {
        if (voice.Paused || masterPaused || Volatile.Read(ref _busPaused[(int)voice.Bus]) != 0)
            return;

        var busGain = ComputeBusGain(voice.Bus, masterVol);
        if (voice.Bus == AudioBus.Ambient)
            busGain *= ambientAttenScale;

        ComputeVoiceTargetGains(in voice, busGain, out var targetLeft, out var targetRight);
        if (voice.Occlusion > 1e-4f)
        {
            var occGain = 1f - 0.35f * voice.Occlusion;
            targetLeft *= occGain;
            targetRight *= occGain;
        }

        if (!voice.HasRendered)
        {
            voice.CurrentLeftGain = targetLeft;
            voice.CurrentRightGain = targetRight;
            voice.HasRendered = true;
        }

        var startLeft = voice.CurrentLeftGain;
        var startRight = voice.CurrentRightGain;
        var stepLeft = (targetLeft - startLeft) * invFrames;
        var stepRight = (targetRight - startRight) * invFrames;

        var needsOcclusion = voice.Occlusion > 1e-4f || voice.CurrentOcclusion > 1e-4f;
        var useVoiceScratch = needsOcclusion || (reverbActive && voice.ReverbSend > 1e-4f);
        Span<float> targetBuf = useVoiceScratch ? _voiceScratch.AsSpan(0, frames * 2) : block;
        if (useVoiceScratch)
            targetBuf.Clear();

        if (voice.StreamSource is { } stream)
        {
            RenderStreamVoice(slotIndex, ref voice, stream, targetBuf, startLeft, startRight, stepLeft, stepRight, targetLeft, targetRight, frames,
                out var retired);
            if (useVoiceScratch)
                FinalizeVoiceScratch(ref voice, targetBuf, block, reverbSend, reverbActive, frames);
            if (retired)
                RetireRenderSlot(slotIndex, ref voice);
            return;
        }

        if (voice.Clip is not { } clip)
            return;

        var doppler = voice.Spatial && voice.DopplerFactor > 0f
            ? AudioSpatializer.ComputeDopplerPitch(in _renderListener, voice.Position, voice.Velocity, voice.DopplerFactor)
            : 1f;
        var effectivePitch = Math.Clamp(voice.Pitch * doppler, 0.125f, 4f);
        var step = (clip.SampleRate / (double)SampleRate) * effectivePitch;

        var silent = startLeft < SilenceThreshold && targetLeft < SilenceThreshold &&
                     startRight < SilenceThreshold && targetRight < SilenceThreshold;

        var frameCount = clip.FrameCount;
        var pos = voice.SamplePosition;

        if (silent)
        {
            pos += step * frames;
            FinishOrWrapVoice(slotIndex, ref voice, pos, frameCount);
            voice.CurrentLeftGain = targetLeft;
            voice.CurrentRightGain = targetRight;
            voice.CurrentOcclusion = voice.Occlusion;
            voice.LowPassL = 0f;
            voice.LowPassR = 0f;
            voice.FilterInitialized = false;
            return;
        }

        var samples = clip.SampleSpan;

        if (clip.Channels == 1)
            pos = MixMono(samples, frameCount, voice.Loop, pos, step, startLeft, startRight, stepLeft, stepRight, targetBuf, frames);
        else if (voice.Spatial)
            pos = MixStereoDownmixed(samples, frameCount, voice.Loop, pos, step, startLeft, startRight, stepLeft, stepRight, targetBuf, frames);
        else
            pos = MixStereo(samples, frameCount, voice.Loop, pos, step, startLeft, startRight, stepLeft, stepRight, targetBuf, frames);

        voice.CurrentLeftGain = targetLeft;
        voice.CurrentRightGain = targetRight;
        if (useVoiceScratch)
            FinalizeVoiceScratch(ref voice, targetBuf, block, reverbSend, reverbActive, frames);
        FinishOrWrapVoice(slotIndex, ref voice, pos, frameCount);
    }

    private void RenderStreamVoice(
        int slotIndex,
        ref VoiceSlot voice,
        IAudioStreamSource stream,
        Span<float> targetBuf,
        float startLeft,
        float startRight,
        float stepLeft,
        float stepRight,
        float targetLeft,
        float targetRight,
        int frames,
        out bool retired)
    {
        retired = false;
        var channels = Math.Max(1, stream.Channels);
        var streamDoppler = voice.Spatial && voice.DopplerFactor > 0f
            ? AudioSpatializer.ComputeDopplerPitch(in _renderListener, voice.Position, voice.Velocity, voice.DopplerFactor)
            : 1f;
        var streamEffectivePitch = Math.Clamp(voice.Pitch * streamDoppler, 0.125f, 4f);
        var streamStep = (stream.SampleRate / (double)SampleRate) * streamEffectivePitch;
        var safeStep = Math.Max(1e-6, streamStep);
        var maxStreamFrames = _streamScratch.Length / channels;
        var maxChunkOut = Math.Max(1, (int)Math.Floor((maxStreamFrames - 2) / safeStep));

        var outOffset = 0;
        while (outOffset < frames)
        {
            var chunkOut = Math.Min(frames - outOffset, maxChunkOut);
            var carryCount = voice.StreamCarryCount;
            if (carryCount > 0)
            {
                if (channels == 1)
                {
                    _streamScratch[0] = voice.StreamCarry0L;
                    if (carryCount > 1)
                        _streamScratch[1] = voice.StreamCarry1L;
                }
                else
                {
                    _streamScratch[0] = voice.StreamCarry0L;
                    _streamScratch[1] = voice.StreamCarry0R;
                    if (carryCount > 1)
                    {
                        _streamScratch[2] = voice.StreamCarry1L;
                        _streamScratch[3] = voice.StreamCarry1R;
                    }
                }
            }

            var pos = voice.SamplePosition;
            var lastSamplePos = pos + (chunkOut - 1) * streamStep;
            var endPos = pos + chunkOut * streamStep;
            var totalNeeded = Math.Min(maxStreamFrames, Math.Max((int)Math.Floor(lastSamplePos) + 2, (int)Math.Floor(endPos) + 1));
            var toRead = Math.Max(0, totalNeeded - carryCount);
            var readFrames = toRead > 0
                ? stream.ReadFrames(_streamScratch.AsSpan(carryCount * channels, toRead * channels), voice.Loop)
                : 0;
            var totalAvail = carryCount + readFrames;
            if (totalAvail <= 0)
            {
                if (!voice.Loop)
                    retired = true;
                break;
            }

            var maxByAvail = pos < totalAvail ? (int)Math.Ceiling((totalAvail - pos) / safeStep) : 0;
            var mixFrames = Math.Min(chunkOut, maxByAvail);
            if (mixFrames > 0)
            {
                var streamBuf = _streamScratch.AsSpan(0, totalAvail * channels);
                var dest = targetBuf.Slice(outOffset * 2, mixFrames * 2);
                var curLeft = startLeft + stepLeft * outOffset;
                var curRight = startRight + stepRight * outOffset;
                if (channels == 1)
                    pos = MixMono(streamBuf, totalAvail, false, pos, streamStep, curLeft, curRight, stepLeft, stepRight, dest, mixFrames);
                else if (voice.Spatial)
                    pos = MixStereoDownmixed(streamBuf, totalAvail, false, pos, streamStep, curLeft, curRight, stepLeft, stepRight, dest, mixFrames);
                else
                    pos = MixStereo(streamBuf, totalAvail, false, pos, streamStep, curLeft, curRight, stepLeft, stepRight, dest, mixFrames);
                outOffset += mixFrames;
            }

            var consumed = Math.Min(totalAvail, Math.Max(0, (int)Math.Floor(pos)));
            var remaining = totalAvail - consumed;
            var newCarry = Math.Min(remaining, 2);
            if (newCarry > 0)
            {
                var c0 = consumed * channels;
                voice.StreamCarry0L = _streamScratch[c0];
                voice.StreamCarry0R = channels > 1 ? _streamScratch[c0 + 1] : 0f;
                if (newCarry > 1)
                {
                    var c1 = (consumed + 1) * channels;
                    voice.StreamCarry1L = _streamScratch[c1];
                    voice.StreamCarry1R = channels > 1 ? _streamScratch[c1 + 1] : 0f;
                }
            }
            voice.StreamCarryCount = newCarry;
            voice.SamplePosition = Math.Max(0.0, pos - consumed);

            if (readFrames < toRead && !voice.Loop && (newCarry == 0 || outOffset < frames || mixFrames == 0))
            {
                retired = true;
                break;
            }

            if (mixFrames == 0)
                break;
        }

        voice.CurrentLeftGain = targetLeft;
        voice.CurrentRightGain = targetRight;
        _ = slotIndex;
    }

    private void ApplyDesensitization(Span<float> block, int frames, bool masterPaused, float masterVol)
    {
        var startIntensity = _currentDesensitizationIntensity;
        var targetIntensity = _renderDesensitization.Intensity01;
        if (startIntensity > 1e-4f || targetIntensity > 1e-4f)
        {
            AudioOcclusionDsp.ApplyStereoOcclusionLowPass(
                block,
                frames,
                SampleRate,
                startIntensity * 0.72f,
                targetIntensity * 0.72f,
                ref _masterMuffleL,
                ref _masterMuffleR,
                ref _masterMuffleInitialized);
            if (targetIntensity <= 1e-4f)
                _masterMuffleInitialized = false;
        }

        var allowRinging = !masterPaused && Volatile.Read(ref _busPaused[(int)AudioBus.Sfx]) == 0 && masterVol > 1e-5f;
        var effStartRing = allowRinging ? _currentRingingGain : 0f;
        var effTargetRing = allowRinging ? _renderDesensitization.RingingGain01 : 0f;
        if (effStartRing > 1e-4f || effTargetRing > 1e-4f)
        {
            var stepRing = (effTargetRing - effStartRing) / frames;
            var ring = effStartRing;
            var inc1 = Math.Tau * 185.0 / SampleRate;
            var inc2 = Math.Tau * 242.0 / SampleRate;
            var p1 = _tinnitusPhase1;
            var p2 = _tinnitusPhase2;
            var gainScale = 0.062f * masterVol;

            for (var f = 0; f < frames; f++)
            {
                ring += stepRing;
                var sample = ((float)Math.Sin(p1) + 0.35f * (float)Math.Sin(p2)) * (ring * gainScale);
                var idx = f * 2;
                block[idx] += sample;
                block[idx + 1] += sample;
                p1 += inc1;
                if (p1 >= Math.Tau)
                    p1 -= Math.Tau;
                p2 += inc2;
                if (p2 >= Math.Tau)
                    p2 -= Math.Tau;
            }

            _tinnitusPhase1 = p1;
            _tinnitusPhase2 = p2;
        }

        _currentDesensitizationIntensity = targetIntensity;
        _currentRingingGain = _renderDesensitization.RingingGain01;
        _currentAmbientAttenuation = _renderDesensitization.AmbientAttenuation01;
    }

    private void FinalizeVoiceScratch(
        ref VoiceSlot voice,
        Span<float> voiceBuf,
        Span<float> mainBlock,
        Span<float> reverbSend,
        bool reverbActive,
        int frames)
    {
        if (voice.Occlusion > 1e-4f || voice.CurrentOcclusion > 1e-4f)
        {
            AudioOcclusionDsp.ApplyStereoOcclusionLowPass(
                voiceBuf,
                frames,
                SampleRate,
                voice.CurrentOcclusion,
                voice.Occlusion,
                ref voice.LowPassL,
                ref voice.LowPassR,
                ref voice.FilterInitialized);
            voice.CurrentOcclusion = voice.Occlusion;
            if (voice.Occlusion <= 1e-4f)
                voice.FilterInitialized = false;
        }

        var send = reverbActive ? voice.ReverbSend : 0f;
        AudioOcclusionDsp.AccumulateVoiceSimd(voiceBuf, mainBlock, reverbSend, send, frames * 2);
    }

    private void FinishOrWrapVoice(int slotIndex, ref VoiceSlot voice, double pos, int frameCount)
    {
        if (pos < frameCount)
        {
            voice.SamplePosition = pos;
            return;
        }

        if (voice.Loop)
        {
            voice.SamplePosition = pos % frameCount;
            return;
        }

        RetireRenderSlot(slotIndex, ref voice);
    }

    private static double MixMono(
        ReadOnlySpan<float> samples,
        int frameCount,
        bool loop,
        double pos,
        double step,
        float gainL,
        float gainR,
        float stepL,
        float stepR,
        Span<float> dest,
        int frames)
    {
        var lastIndex = frameCount - 1;
        for (var f = 0; f < frames; f++)
        {
            if (pos >= frameCount)
            {
                if (!loop)
                    break;
                pos %= frameCount;
            }

            var i0 = (int)pos;
            var frac = (float)(pos - i0);
            var i1 = i0 < lastIndex ? i0 + 1 : (loop ? 0 : lastIndex);
            var sample = samples[i0] + (samples[i1] - samples[i0]) * frac;

            var outIndex = f * 2;
            dest[outIndex] += sample * gainL;
            dest[outIndex + 1] += sample * gainR;

            gainL += stepL;
            gainR += stepR;
            pos += step;
        }
        return pos;
    }

    private static double MixStereoDownmixed(
        ReadOnlySpan<float> samples,
        int frameCount,
        bool loop,
        double pos,
        double step,
        float gainL,
        float gainR,
        float stepL,
        float stepR,
        Span<float> dest,
        int frames)
    {
        var lastIndex = frameCount - 1;
        for (var f = 0; f < frames; f++)
        {
            if (pos >= frameCount)
            {
                if (!loop)
                    break;
                pos %= frameCount;
            }

            var i0 = (int)pos;
            var frac = (float)(pos - i0);
            var i1 = i0 < lastIndex ? i0 + 1 : (loop ? 0 : lastIndex);
            var o0 = i0 * 2;
            var o1 = i1 * 2;
            var s0 = (samples[o0] + samples[o0 + 1]) * 0.5f;
            var s1 = (samples[o1] + samples[o1 + 1]) * 0.5f;
            var sample = s0 + (s1 - s0) * frac;

            var outIndex = f * 2;
            dest[outIndex] += sample * gainL;
            dest[outIndex + 1] += sample * gainR;

            gainL += stepL;
            gainR += stepR;
            pos += step;
        }
        return pos;
    }

    private static double MixStereo(
        ReadOnlySpan<float> samples,
        int frameCount,
        bool loop,
        double pos,
        double step,
        float gainL,
        float gainR,
        float stepL,
        float stepR,
        Span<float> dest,
        int frames)
    {
        var lastIndex = frameCount - 1;
        for (var f = 0; f < frames; f++)
        {
            if (pos >= frameCount)
            {
                if (!loop)
                    break;
                pos %= frameCount;
            }

            var i0 = (int)pos;
            var frac = (float)(pos - i0);
            var i1 = i0 < lastIndex ? i0 + 1 : (loop ? 0 : lastIndex);
            var o0 = i0 * 2;
            var o1 = i1 * 2;
            var sL = samples[o0] + (samples[o1] - samples[o0]) * frac;
            var sR = samples[o0 + 1] + (samples[o1 + 1] - samples[o0 + 1]) * frac;

            var outIndex = f * 2;
            dest[outIndex] += sL * gainL;
            dest[outIndex + 1] += sR * gainR;

            gainL += stepL;
            gainR += stepR;
            pos += step;
        }
        return pos;
    }

    private static void ApplySoftLimiter(Span<float> block)
    {
        var i = 0;
        var simdWidth = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && block.Length >= simdWidth)
        {
            var vThreshold = new Vector<float>(SoftLimiterThreshold);
            var limit = block.Length - simdWidth;
            for (; i <= limit; i += simdWidth)
            {
                var v = new Vector<float>(block.Slice(i, simdWidth));
                if (Vector.LessThanOrEqualAll(Vector.Abs(v), vThreshold))
                    continue;

                for (var lane = 0; lane < simdWidth; lane++)
                {
                    var x = block[i + lane];
                    var abs = MathF.Abs(x);
                    if (abs > SoftLimiterThreshold)
                        block[i + lane] = MathF.CopySign(SoftLimiterThreshold + 0.1f * MathF.Tanh((abs - SoftLimiterThreshold) * 10f), x);
                }
            }
        }

        for (; i < block.Length; i++)
        {
            var x = block[i];
            var abs = MathF.Abs(x);
            if (abs > SoftLimiterThreshold)
                block[i] = MathF.CopySign(SoftLimiterThreshold + 0.1f * MathF.Tanh((abs - SoftLimiterThreshold) * 10f), x);
        }
    }

    private float ComputeBusGain(AudioBus bus, float masterVol) =>
        bus == AudioBus.Master ? masterVol : masterVol * (Volatile.Read(ref _busMuted[(int)bus]) != 0 ? 0f : Volatile.Read(ref _busVolumes[(int)bus]));

    private void ComputeVoiceTargetGains(in VoiceSlot voice, float busGain, out float leftGain, out float rightGain)
    {
        var is2DStereo = !voice.Spatial && (voice.Clip is { Channels: 2 } || voice.StreamSource is { Channels: 2 });
        ComputeChannelGains(in _renderListener, voice.Spatial, voice.Position, voice.MinDistance, voice.MaxDistance,
            voice.Rolloff, voice.DistanceModel, voice.Pan, is2DStereo, busGain * voice.Volume, out leftGain, out rightGain);
    }

    private void ComputeTargetGainsLocked(in AudioPlayOptions options, bool is2DStereo, out float leftGain, out float rightGain)
    {
        var masterVol = Volatile.Read(ref _busMuted[(int)AudioBus.Master]) != 0 ? 0f : Volatile.Read(ref _busVolumes[(int)AudioBus.Master]);
        var busGain = ComputeBusGain(options.Bus, masterVol);
        ComputeChannelGains(in _listener, options.Spatial, options.Position, options.MinDistance, options.MaxDistance,
            options.Rolloff, options.DistanceModel, options.Pan, is2DStereo, busGain * options.Volume,
            out leftGain, out rightGain);
    }

    private static void ComputeChannelGains(
        in AudioListener listener,
        bool spatial,
        Vector3 position,
        float minDistance,
        float maxDistance,
        float rolloff,
        AudioDistanceModel distanceModel,
        float pan,
        bool scaleStereoUnity,
        float baseGain,
        out float leftGain,
        out float rightGain)
    {
        if (baseGain <= 0f)
        {
            leftGain = 0f;
            rightGain = 0f;
            return;
        }

        if (spatial)
        {
            AudioSpatializer.ComputeSpatialGains(in listener, position, minDistance, maxDistance, rolloff, distanceModel,
                out var spatialL, out var spatialR);
            leftGain = baseGain * spatialL;
            rightGain = baseGain * spatialR;
            return;
        }

        AudioSpatializer.ComputeStereoPanGains(pan, out var panL, out var panR);
        if (scaleStereoUnity)
        {
            panL *= Sqrt2;
            panR *= Sqrt2;
        }
        leftGain = baseGain * panL;
        rightGain = baseGain * panR;
    }

    private bool HasLifecycleRingSpaceLocked()
    {
        var head = Volatile.Read(ref _lifecycleHead);
        var next = (head + 1) & LifecycleRingMask;
        return next != Volatile.Read(ref _lifecycleTail);
    }

    private void TryEnqueueLifecycleLocked(in LifecycleCommand cmd)
    {
        var head = Volatile.Read(ref _lifecycleHead);
        var next = (head + 1) & LifecycleRingMask;
        if (next == Volatile.Read(ref _lifecycleTail))
            return;
        _lifecycleRing[head] = cmd;
        Volatile.Write(ref _lifecycleHead, next);
    }

    private void ReconcileRetiredSlotsLocked()
    {
        for (var i = 0; i < _controlSlots.Length; i++)
        {
            ref var slot = ref _controlSlots[i];
            if (slot.Active && Interlocked.Read(ref _renderRetiredGen[i]) == slot.FullGeneration)
            {
                slot.Active = false;
                _activeVoices--;
            }
        }
    }

    private int FindFreeSlotLocked()
    {
        for (var i = 0; i < _controlSlots.Length; i++)
        {
            if (!_controlSlots[i].Active)
                return i;
        }
        return -1;
    }

    private int FindStealCandidateLocked(byte incomingPriority, float incomingAudibility)
    {
        var lowerIndex = -1;
        var lowerAudibility = float.MaxValue;
        var equalIndex = -1;
        var equalAudibility = float.MaxValue;

        var masterVol = Volatile.Read(ref _busMuted[(int)AudioBus.Master]) != 0 ? 0f : Volatile.Read(ref _busVolumes[(int)AudioBus.Master]);
        for (var i = 0; i < _controlSlots.Length; i++)
        {
            ref readonly var slot = ref _controlSlots[i];
            if (!slot.Active)
                continue;

            var busGain = ComputeBusGain(slot.Bus, masterVol);
            ComputeChannelGains(in _listener, slot.Spatial, slot.Position, slot.MinDistance, slot.MaxDistance,
                slot.Rolloff, slot.DistanceModel, slot.Pan, slot.Is2DStereo, busGain * slot.Volume,
                out var l, out var r);
            var audibility = MathF.Max(l, r);

            if (slot.Priority < incomingPriority)
            {
                if (audibility < lowerAudibility)
                {
                    lowerAudibility = audibility;
                    lowerIndex = i;
                }
            }
            else if (slot.Priority == incomingPriority && audibility < equalAudibility)
            {
                equalAudibility = audibility;
                equalIndex = i;
            }
        }

        if (lowerIndex >= 0)
            return lowerIndex;

        if (equalIndex >= 0 && (incomingAudibility > equalAudibility ||
            (!_controlSlots[equalIndex].Loop && incomingAudibility >= equalAudibility)))
        {
            return equalIndex;
        }

        return -1;
    }

    private void RetireRenderSlot(int slotIndex, ref VoiceSlot slot)
    {
        var retiredGen = slot.FullGeneration;
        slot.Active = false;
        slot.Clip = null;
        slot.StreamSource = null;
        slot.StreamCarryCount = 0;
        slot.CurrentOcclusion = 0f;
        slot.LowPassL = 0f;
        slot.LowPassR = 0f;
        slot.FilterInitialized = false;
        Interlocked.Exchange(ref _renderRetiredGen[slotIndex], retiredGen);
    }
}
