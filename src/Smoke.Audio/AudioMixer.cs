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

/// <summary>Zero-allocation software 3D audio mixer and bus router.</summary>
internal sealed class AudioMixer
{
    public const int DefaultSampleRate = 48000;
    public const int DefaultMaxVoices = 64;
    private const int SubBlockFrames = 256;
    private const float Sqrt2 = 1.41421356f;
    private const float SilenceThreshold = 1e-6f;
    private const float SoftLimiterThreshold = 0.9f;

    private struct VoiceSlot
    {
        public bool Active;
        public bool Paused;
        public bool HasRendered;
        public uint Generation;
        public AudioClip? Clip;
        public IAudioStreamSource? StreamSource;
        public double SamplePosition;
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

    private readonly VoiceSlot[] _voices;
    private readonly float[] _busVolumes = new float[AudioBusConstants.Count];
    private readonly bool[] _busMuted = new bool[AudioBusConstants.Count];
    private readonly bool[] _busPaused = new bool[AudioBusConstants.Count];
    private readonly float[] _streamScratch = new float[SubBlockFrames * 2];
    private readonly float[] _voiceScratch = new float[SubBlockFrames * 2];
    private readonly float[] _reverbSendScratch = new float[SubBlockFrames * 2];
    private enum VoiceParamCommandKind : byte
    {
        Position = 1,
        Volume = 2,
        Pitch = 3,
        Occlusion = 4,
        Spatial = 5
    }

    private struct VoiceParamCommand
    {
        public VoiceParamCommandKind Kind;
        public AudioVoiceHandle Handle;
        public Vector3 Position;
        public Vector3 Velocity;
        public float ValueA;
        public float ValueB;
    }

    private const int ParamRingCapacity = 256;
    private const int ParamRingMask = ParamRingCapacity - 1;
    private readonly VoiceParamCommand[] _paramRing = new VoiceParamCommand[ParamRingCapacity];
    private int _paramRingHead;
    private int _paramRingTail;

    private readonly AudioReverbProcessor _reverb;
    private readonly Lock _sync = new();

    private AudioListener _listener = AudioListener.Default;
    private AudioReverbSettings _reverbSettings = AudioReverbSettings.None;
    private AudioDesensitizationState _desensitization = AudioDesensitizationState.None;
    private float _currentDesensitizationIntensity;
    private float _currentRingingGain;
    private float _currentAmbientAttenuation;
    private float _masterMuffleL;
    private float _masterMuffleR;
    private bool _masterMuffleInitialized;
    private double _tinnitusPhase1;
    private double _tinnitusPhase2;
    private int _activeVoices;
    private int _peakVoices;
    private long _stolenVoices;
    private long _droppedVoices;
    private long _renderedFrames;

    public AudioMixer(int maxVoices = DefaultMaxVoices, int sampleRate = DefaultSampleRate)
    {
        if (maxVoices is < 1 or > 512)
            throw new ArgumentOutOfRangeException(nameof(maxVoices), "MaxVoices must be between 1 and 512.");
        if (sampleRate is < 8000 or > 192000)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "SampleRate must be between 8000 and 192000 Hz.");

        SampleRate = sampleRate;
        _voices = new VoiceSlot[maxVoices];
        _reverb = new AudioReverbProcessor(sampleRate);
        Array.Fill(_busVolumes, 1f);
    }

    public int SampleRate { get; }
    public int MaxVoices => _voices.Length;

    public AudioListener Listener
    {
        get { lock (_sync) return _listener; }
        set { lock (_sync) _listener = value; }
    }

    public AudioReverbSettings Reverb
    {
        get { lock (_sync) return _reverbSettings; }
        set
        {
            value.Validate();
            lock (_sync)
            {
                if (value.WetMix <= 1e-5f && _reverbSettings.WetMix <= 1e-5f && !_reverb.IsActive)
                    _reverb.Clear();
                _reverbSettings = value;
            }
        }
    }

    public AudioDesensitizationState AuditoryDesensitization
    {
        get { lock (_sync) return _desensitization; }
        set
        {
            value.Validate();
            lock (_sync) _desensitization = value;
        }
    }

    public float GetBusVolume(AudioBus bus)
    {
        AudioBusConstants.Validate(bus);
        lock (_sync) return _busVolumes[(int)bus];
    }

    public void SetBusVolume(AudioBus bus, float volume)
    {
        AudioBusConstants.Validate(bus);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(volume);
        lock (_sync) _busVolumes[(int)bus] = Math.Clamp(volume, 0f, 2f);
    }

    public bool IsBusMuted(AudioBus bus)
    {
        AudioBusConstants.Validate(bus);
        lock (_sync) return _busMuted[(int)bus];
    }

    public void SetBusMuted(AudioBus bus, bool muted)
    {
        AudioBusConstants.Validate(bus);
        lock (_sync) _busMuted[(int)bus] = muted;
    }

    public void SetBusPaused(AudioBus bus, bool paused)
    {
        AudioBusConstants.Validate(bus);
        lock (_sync) _busPaused[(int)bus] = paused;
    }

    public AudioVoiceHandle Play(AudioClip clip, in AudioPlayOptions options)
    {
        ArgumentNullException.ThrowIfNull(clip);
        options.Validate();

        lock (_sync)
        {
            var slotIndex = FindFreeSlot();
            if (slotIndex < 0)
            {
                ComputeTargetGains(in options, out var incomingLeft, out var incomingRight);
                var incomingAudibility = MathF.Max(incomingLeft, incomingRight);
                slotIndex = FindStealCandidate(options.Priority, incomingAudibility);
                if (slotIndex < 0)
                {
                    _droppedVoices++;
                    return AudioVoiceHandle.Invalid;
                }
                _stolenVoices++;
                _activeVoices--;
            }

            ref var slot = ref _voices[slotIndex];
            var generation = slot.Generation + 1;
            if (generation == 0)
                generation = 1;

            slot = new VoiceSlot
            {
                Active = true,
                Paused = false,
                HasRendered = false,
                Generation = generation,
                Clip = clip,
                StreamSource = null,
                SamplePosition = 0.0,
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
                CurrentOcclusion = options.Occlusion,
                ReverbSend = options.ReverbSend,
                FilterInitialized = false
            };

            _activeVoices++;
            if (_activeVoices > _peakVoices)
                _peakVoices = _activeVoices;

            return new AudioVoiceHandle((uint)slotIndex, generation);
        }
    }

    public AudioVoiceHandle PlayStream(IAudioStreamSource source, in AudioPlayOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        options.Validate();

        lock (_sync)
        {
            var slotIndex = FindFreeSlot();
            if (slotIndex < 0)
            {
                ComputeTargetGains(in options, out var incomingLeft, out var incomingRight);
                var incomingAudibility = MathF.Max(incomingLeft, incomingRight);
                slotIndex = FindStealCandidate(options.Priority, incomingAudibility);
                if (slotIndex < 0)
                {
                    _droppedVoices++;
                    return AudioVoiceHandle.Invalid;
                }
                _stolenVoices++;
                _activeVoices--;
            }

            ref var slot = ref _voices[slotIndex];
            var generation = slot.Generation + 1;
            if (generation == 0)
                generation = 1;

            slot = new VoiceSlot
            {
                Active = true,
                Paused = false,
                HasRendered = false,
                Generation = generation,
                Clip = null,
                StreamSource = source,
                SamplePosition = 0.0,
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
                CurrentOcclusion = options.Occlusion,
                ReverbSend = options.ReverbSend,
                FilterInitialized = false
            };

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
        lock (_sync)
        {
            var index = (int)handle.Index;
            return (uint)index < (uint)_voices.Length &&
                   _voices[index].Active &&
                   _voices[index].Generation == handle.Generation;
        }
    }

    public void Stop(AudioVoiceHandle handle)
    {
        if (!handle.IsValid)
            return;
        lock (_sync)
        {
            var index = (int)handle.Index;
            if ((uint)index < (uint)_voices.Length &&
                _voices[index].Active &&
                _voices[index].Generation == handle.Generation)
            {
                RetireSlot(ref _voices[index]);
            }
        }
    }

    public void StopBus(AudioBus bus)
    {
        AudioBusConstants.Validate(bus);
        lock (_sync)
        {
            for (var i = 0; i < _voices.Length; i++)
            {
                ref var slot = ref _voices[i];
                if (slot.Active && (bus == AudioBus.Master || slot.Bus == bus))
                    RetireSlot(ref slot);
            }
        }
    }

    public void StopAll()
    {
        lock (_sync)
        {
            for (var i = 0; i < _voices.Length; i++)
            {
                if (_voices[i].Active)
                    RetireSlot(ref _voices[i]);
            }
        }
    }

    public void SetPaused(AudioVoiceHandle handle, bool paused)
    {
        if (!handle.IsValid)
            return;
        lock (_sync)
        {
            var index = (int)handle.Index;
            if ((uint)index < (uint)_voices.Length &&
                _voices[index].Active &&
                _voices[index].Generation == handle.Generation)
            {
                _voices[index].Paused = paused;
            }
        }
    }

    private bool TryEnqueueVoiceParam(in VoiceParamCommand cmd)
    {
        var head = Volatile.Read(ref _paramRingHead);
        var next = (head + 1) & ParamRingMask;
        if (next == Volatile.Read(ref _paramRingTail))
            return false;
        _paramRing[head] = cmd;
        Volatile.Write(ref _paramRingHead, next);
        return true;
    }

    private void DrainVoiceParamQueueLocked()
    {
        var tail = Volatile.Read(ref _paramRingTail);
        var head = Volatile.Read(ref _paramRingHead);
        while (tail != head)
        {
            ref readonly var cmd = ref _paramRing[tail];
            var index = (int)cmd.Handle.Index;
            if ((uint)index < (uint)_voices.Length &&
                _voices[index].Active &&
                _voices[index].Generation == cmd.Handle.Generation)
            {
                ref var slot = ref _voices[index];
                switch (cmd.Kind)
                {
                    case VoiceParamCommandKind.Position:
                        slot.Position = cmd.Position;
                        slot.Velocity = cmd.Velocity;
                        break;
                    case VoiceParamCommandKind.Volume:
                        slot.Volume = cmd.ValueA;
                        break;
                    case VoiceParamCommandKind.Pitch:
                        slot.Pitch = cmd.ValueA;
                        break;
                    case VoiceParamCommandKind.Occlusion:
                        slot.Occlusion = cmd.ValueA;
                        break;
                    case VoiceParamCommandKind.Spatial:
                        slot.Position = cmd.Position;
                        slot.Velocity = cmd.Velocity;
                        slot.Volume = cmd.ValueA;
                        slot.Pitch = cmd.ValueB;
                        break;
                }
            }
            tail = (tail + 1) & ParamRingMask;
        }
        Volatile.Write(ref _paramRingTail, tail);
    }

    public void SetVoicePosition(AudioVoiceHandle handle, Vector3 position, Vector3 velocity = default)
    {
        if (!handle.IsValid)
            return;
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(velocity);

        var cmd = new VoiceParamCommand
        {
            Kind = VoiceParamCommandKind.Position,
            Handle = handle,
            Position = position,
            Velocity = velocity
        };
        if (TryEnqueueVoiceParam(in cmd))
            return;

        lock (_sync)
        {
            var index = (int)handle.Index;
            if ((uint)index < (uint)_voices.Length &&
                _voices[index].Active &&
                _voices[index].Generation == handle.Generation)
            {
                _voices[index].Position = position;
                _voices[index].Velocity = velocity;
            }
        }
    }

    public void SetVoiceVolume(AudioVoiceHandle handle, float volume)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(volume);
        if (!handle.IsValid)
            return;
        var cmd = new VoiceParamCommand
        {
            Kind = VoiceParamCommandKind.Volume,
            Handle = handle,
            ValueA = volume
        };
        if (TryEnqueueVoiceParam(in cmd))
            return;

        lock (_sync)
        {
            var index = (int)handle.Index;
            if ((uint)index < (uint)_voices.Length &&
                _voices[index].Active &&
                _voices[index].Generation == handle.Generation)
            {
                _voices[index].Volume = volume;
            }
        }
    }

    public void SetVoicePitch(AudioVoiceHandle handle, float pitch)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(pitch);
        if (!handle.IsValid)
            return;
        var cmd = new VoiceParamCommand
        {
            Kind = VoiceParamCommandKind.Pitch,
            Handle = handle,
            ValueA = pitch
        };
        if (TryEnqueueVoiceParam(in cmd))
            return;

        lock (_sync)
        {
            var index = (int)handle.Index;
            if ((uint)index < (uint)_voices.Length &&
                _voices[index].Active &&
                _voices[index].Generation == handle.Generation)
            {
                _voices[index].Pitch = pitch;
            }
        }
    }

    public void SetVoiceOcclusion(AudioVoiceHandle handle, float occlusion)
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(occlusion);
        if (!handle.IsValid)
            return;
        var cmd = new VoiceParamCommand
        {
            Kind = VoiceParamCommandKind.Occlusion,
            Handle = handle,
            ValueA = occlusion
        };
        if (TryEnqueueVoiceParam(in cmd))
            return;

        lock (_sync)
        {
            var index = (int)handle.Index;
            if ((uint)index < (uint)_voices.Length &&
                _voices[index].Active &&
                _voices[index].Generation == handle.Generation)
            {
                _voices[index].Occlusion = occlusion;
            }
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

        var cmd = new VoiceParamCommand
        {
            Kind = VoiceParamCommandKind.Spatial,
            Handle = handle,
            Position = position,
            Velocity = velocity,
            ValueA = volume,
            ValueB = pitch
        };
        if (TryEnqueueVoiceParam(in cmd))
            return;

        lock (_sync)
        {
            var index = (int)handle.Index;
            if ((uint)index >= (uint)_voices.Length)
                return;

            ref var voice = ref _voices[index];
            if (!voice.Active || voice.Generation != handle.Generation)
                return;

            voice.Position = position;
            voice.Velocity = velocity;
            voice.Volume = volume;
            voice.Pitch = pitch;
        }
    }

    public AudioMixerStats GetStats(string backendName, bool isHardwareActive, long underruns)
    {
        lock (_sync)
        {
            return new AudioMixerStats(
                _activeVoices,
                _voices.Length,
                _peakVoices,
                _stolenVoices,
                _droppedVoices,
                _renderedFrames,
                SampleRate,
                backendName,
                isHardwareActive,
                underruns);
        }
    }

    /// <summary>Renders interleaved stereo float32 frames into <paramref name="interleavedStereo"/> without allocating.</summary>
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

            lock (_sync)
            {
                RenderSubBlockLocked(block, frames);
                _renderedFrames += frames;
            }

            ApplySoftLimiter(block);
            frameOffset += frames;
        }
    }

    private void RenderSubBlockLocked(Span<float> block, int frames)
    {
        DrainVoiceParamQueueLocked();
        var reverbActive = _reverbSettings.WetMix > 1e-5f || _reverb.IsActive;
        var desensitizationActive =
            _desensitization.Intensity01 > 1e-4f || _currentDesensitizationIntensity > 1e-4f ||
            _desensitization.RingingGain01 > 1e-4f || _currentRingingGain > 1e-4f ||
            _desensitization.AmbientAttenuation01 > 1e-4f || _currentAmbientAttenuation > 1e-4f;

        if (_activeVoices == 0 && !reverbActive && !desensitizationActive)
            return;

        var reverbSend = reverbActive ? _reverbSendScratch.AsSpan(0, frames * 2) : default;
        if (reverbActive)
            reverbSend.Clear();

        var masterPaused = _busPaused[(int)AudioBus.Master];
        var masterMute = _busMuted[(int)AudioBus.Master];
        var masterVol = masterMute ? 0f : _busVolumes[(int)AudioBus.Master];
        var ambientAttenScale = 1f - 0.75f * _desensitization.AmbientAttenuation01;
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

            RenderVoiceLocked(ref voice, block, reverbSend, reverbActive, masterPaused, masterVol, ambientAttenScale, invFrames, frames);
        }

        if (reverbActive)
            _reverb.ProcessSubBlock(reverbSend, block, frames, in _reverbSettings);

        if (desensitizationActive)
            ApplyDesensitizationLocked(block, frames, masterPaused, masterVol);

        if (hasUIVoices)
        {
            for (var i = 0; i < _voices.Length; i++)
            {
                ref var voice = ref _voices[i];
                if (voice.Active && voice.Bus == AudioBus.UI)
                    RenderVoiceLocked(ref voice, block, default, reverbActive: false, masterPaused, masterVol, 1f, invFrames, frames);
            }
        }
    }

    private void RenderVoiceLocked(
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
        if (voice.Paused || masterPaused || _busPaused[(int)voice.Bus])
            return;

        var busGain = ComputeBusGainLocked(voice.Bus, masterVol);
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
            var channels = stream.Channels;
            var streamDoppler = voice.Spatial && voice.DopplerFactor > 0f
                ? AudioSpatializer.ComputeDopplerPitch(in _listener, voice.Position, voice.Velocity, voice.DopplerFactor)
                : 1f;
            var streamEffectivePitch = Math.Clamp(voice.Pitch * streamDoppler, 0.125f, 4f);
            var streamStep = (stream.SampleRate / (double)SampleRate) * streamEffectivePitch;
            var maxStreamFrames = _streamScratch.Length / Math.Max(1, channels);
            var desiredRead = Math.Clamp((int)Math.Ceiling(frames * streamStep) + 1, 1, maxStreamFrames);
            var streamBuf = _streamScratch.AsSpan(0, desiredRead * channels);
            var readFrames = stream.ReadFrames(streamBuf, voice.Loop);
            if (readFrames > 0)
            {
                var mixFrames = Math.Min(frames, (int)Math.Floor(readFrames / Math.Max(1e-6, streamStep)));
                if (mixFrames > 0)
                {
                    if (channels == 1)
                        MixMono(streamBuf, readFrames, false, 0.0, streamStep, startLeft, startRight, stepLeft, stepRight, targetBuf, mixFrames);
                    else if (voice.Spatial)
                        MixStereoDownmixed(streamBuf, readFrames, false, 0.0, streamStep, startLeft, startRight, stepLeft, stepRight, targetBuf, mixFrames);
                    else
                        MixStereo(streamBuf, readFrames, false, 0.0, streamStep, startLeft, startRight, stepLeft, stepRight, targetBuf, mixFrames);
                }
            }

            voice.CurrentLeftGain = targetLeft;
            voice.CurrentRightGain = targetRight;
            if (useVoiceScratch)
                FinalizeVoiceScratch(ref voice, targetBuf, block, reverbSend, reverbActive, frames);

            if (readFrames < desiredRead && !voice.Loop)
                RetireSlot(ref voice);
            return;
        }

        if (voice.Clip is not { } clip)
            return;

        var doppler = voice.Spatial && voice.DopplerFactor > 0f
            ? AudioSpatializer.ComputeDopplerPitch(in _listener, voice.Position, voice.Velocity, voice.DopplerFactor)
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
            FinishOrWrapVoice(ref voice, pos, frameCount);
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
        FinishOrWrapVoice(ref voice, pos, frameCount);
    }

    private void ApplyDesensitizationLocked(Span<float> block, int frames, bool masterPaused, float masterVol)
    {
        var startIntensity = _currentDesensitizationIntensity;
        var targetIntensity = _desensitization.Intensity01;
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

        var allowRinging = !masterPaused && !_busPaused[(int)AudioBus.Sfx] && masterVol > 1e-5f;
        var effStartRing = allowRinging ? _currentRingingGain : 0f;
        var effTargetRing = allowRinging ? _desensitization.RingingGain01 : 0f;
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
        _currentRingingGain = _desensitization.RingingGain01;
        _currentAmbientAttenuation = _desensitization.AmbientAttenuation01;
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

    private void FinishOrWrapVoice(ref VoiceSlot voice, double pos, int frameCount)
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

        RetireSlot(ref voice);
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

    private float ComputeBusGainLocked(AudioBus bus, float masterVol) =>
        bus == AudioBus.Master ? masterVol : masterVol * (_busMuted[(int)bus] ? 0f : _busVolumes[(int)bus]);

    private void ComputeVoiceTargetGains(in VoiceSlot voice, float busGain, out float leftGain, out float rightGain)
    {
        var is2DStereo = !voice.Spatial && voice.Clip is { Channels: 2 };
        ComputeChannelGains(in _listener, voice.Spatial, voice.Position, voice.MinDistance, voice.MaxDistance,
            voice.Rolloff, voice.DistanceModel, voice.Pan, is2DStereo, busGain * voice.Volume, out leftGain, out rightGain);
    }

    private void ComputeTargetGains(in AudioPlayOptions options, out float leftGain, out float rightGain)
    {
        var masterVol = _busMuted[(int)AudioBus.Master] ? 0f : _busVolumes[(int)AudioBus.Master];
        var busGain = ComputeBusGainLocked(options.Bus, masterVol);
        ComputeChannelGains(in _listener, options.Spatial, options.Position, options.MinDistance, options.MaxDistance,
            options.Rolloff, options.DistanceModel, options.Pan, scaleStereoUnity: false, busGain * options.Volume,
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

    private int FindFreeSlot()
    {
        for (var i = 0; i < _voices.Length; i++)
        {
            if (!_voices[i].Active)
                return i;
        }
        return -1;
    }

    private int FindStealCandidate(byte incomingPriority, float incomingAudibility)
    {
        var lowerIndex = -1;
        var lowerAudibility = float.MaxValue;
        var equalIndex = -1;
        var equalAudibility = float.MaxValue;

        var masterVol = _busMuted[(int)AudioBus.Master] ? 0f : _busVolumes[(int)AudioBus.Master];
        for (var i = 0; i < _voices.Length; i++)
        {
            ref readonly var slot = ref _voices[i];
            if (!slot.Active)
                continue;

            var busGain = ComputeBusGainLocked(slot.Bus, masterVol);
            ComputeVoiceTargetGains(in slot, busGain, out var l, out var r);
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
            (!_voices[equalIndex].Loop && incomingAudibility >= equalAudibility)))
        {
            return equalIndex;
        }

        return -1;
    }

    private void RetireSlot(ref VoiceSlot slot)
    {
        slot.Active = false;
        slot.Clip = null;
        slot.StreamSource = null;
        slot.CurrentOcclusion = 0f;
        slot.LowPassL = 0f;
        slot.LowPassR = 0f;
        slot.FilterInitialized = false;
        _activeVoices--;
    }
}
