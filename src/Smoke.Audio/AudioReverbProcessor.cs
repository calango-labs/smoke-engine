using Smoke.Extensions;

namespace Smoke.Audio;

/// <summary>Acoustic reverb zone parameters applied to the reverb send bus in <see cref="AudioMixer"/>.</summary>
public readonly record struct AudioReverbSettings(float WetMix, float RoomSize, float Damping)
{
    public static AudioReverbSettings None => new(0f, 0f, 0f);
    public static AudioReverbSettings OutdoorOpen => new(0.08f, 0.28f, 0.72f);
    public static AudioReverbSettings ForestCanopy => new(0.16f, 0.42f, 0.65f);
    public static AudioReverbSettings InteriorRoom => new(0.32f, 0.58f, 0.48f);
    public static AudioReverbSettings ConcreteHall => new(0.48f, 0.82f, 0.25f);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(WetMix);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(RoomSize);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Damping);
    }
}

/// <summary>
/// Zero-allocation stereo Schroeder reverb (4 parallel damped comb filters + 2 series allpass filters per channel).
/// </summary>
internal sealed class AudioReverbProcessor
{
    private const int StereoSpreadSamples = 23;
    private static readonly int[] BaseCombDelays44100 = [1116, 1188, 1277, 1356];
    private static readonly int[] BaseAllpassDelays44100 = [556, 441];
    private static readonly float[] EarlyTapSecondsL = [0.0055f, 0.0115f, 0.0195f, 0.0290f];
    private static readonly float[] EarlyTapSecondsR = [0.0062f, 0.0128f, 0.0209f, 0.0308f];
    private static readonly float[] EarlyTapBaseGains = [0.38f, 0.28f, 0.20f, 0.14f];

    private struct CombFilter
    {
        public float[] Buffer;
        public int Index;
        public float FilterStore;

        public float Process(float input, float feedback, float damp1, float damp2)
        {
            var output = Buffer[Index];
            FilterStore = output * damp2 + FilterStore * damp1;
            Buffer[Index] = input + FilterStore * feedback;
            if (++Index >= Buffer.Length)
                Index = 0;
            return output;
        }
    }

    private struct AllpassFilter
    {
        public float[] Buffer;
        public int Index;

        public float Process(float input)
        {
            var bufOut = Buffer[Index];
            var output = -input + bufOut;
            Buffer[Index] = input + bufOut * 0.5f;
            if (++Index >= Buffer.Length)
                Index = 0;
            return output;
        }
    }

    private readonly CombFilter[] _combsL = new CombFilter[BaseCombDelays44100.Length];
    private readonly CombFilter[] _combsR = new CombFilter[BaseCombDelays44100.Length];
    private readonly AllpassFilter[] _allpassL = new AllpassFilter[BaseAllpassDelays44100.Length];
    private readonly AllpassFilter[] _allpassR = new AllpassFilter[BaseAllpassDelays44100.Length];
    private readonly float[] _earlyBufferL;
    private readonly float[] _earlyBufferR;
    private readonly int[] _earlyDelaysL = new int[EarlyTapSecondsL.Length];
    private readonly int[] _earlyDelaysR = new int[EarlyTapSecondsR.Length];
    private int _earlyWriteIndex;
    private float _currentWetMix;
    private float _currentRoomSize;
    private float _currentDamping;
    private bool _hasSmoothState;
    private bool _buffersDirty;

    public AudioReverbProcessor(int sampleRate)
    {
        var scale = sampleRate / 44100.0;
        var spread = Math.Max(1, (int)Math.Round(StereoSpreadSamples * scale));

        for (var i = 0; i < BaseCombDelays44100.Length; i++)
        {
            var lenL = Math.Max(8, (int)Math.Round(BaseCombDelays44100[i] * scale));
            _combsL[i] = new CombFilter { Buffer = new float[lenL] };
            _combsR[i] = new CombFilter { Buffer = new float[lenL + spread] };
        }

        for (var i = 0; i < BaseAllpassDelays44100.Length; i++)
        {
            var lenL = Math.Max(8, (int)Math.Round(BaseAllpassDelays44100[i] * scale));
            _allpassL[i] = new AllpassFilter { Buffer = new float[lenL] };
            _allpassR[i] = new AllpassFilter { Buffer = new float[lenL + spread] };
        }

        var earlyCapacity = Math.Max(128, (int)Math.Ceiling(sampleRate * 0.045));
        _earlyBufferL = new float[earlyCapacity];
        _earlyBufferR = new float[earlyCapacity];
        for (var i = 0; i < EarlyTapSecondsL.Length; i++)
        {
            _earlyDelaysL[i] = Math.Clamp((int)Math.Round(sampleRate * EarlyTapSecondsL[i]), 1, earlyCapacity - 1);
            _earlyDelaysR[i] = Math.Clamp((int)Math.Round(sampleRate * EarlyTapSecondsR[i]), 1, earlyCapacity - 1);
        }
    }

    public bool IsActive => _currentWetMix > 1e-5f;

    public void Clear()
    {
        for (var i = 0; i < _combsL.Length; i++)
        {
            Array.Clear(_combsL[i].Buffer);
            _combsL[i].Index = 0;
            _combsL[i].FilterStore = 0f;
            Array.Clear(_combsR[i].Buffer);
            _combsR[i].Index = 0;
            _combsR[i].FilterStore = 0f;
        }

        for (var i = 0; i < _allpassL.Length; i++)
        {
            Array.Clear(_allpassL[i].Buffer);
            _allpassL[i].Index = 0;
            Array.Clear(_allpassR[i].Buffer);
            _allpassR[i].Index = 0;
        }

        Array.Clear(_earlyBufferL);
        Array.Clear(_earlyBufferR);
        _earlyWriteIndex = 0;
        _currentWetMix = 0f;
        _hasSmoothState = false;
        _buffersDirty = false;
    }

    /// <summary>
    /// Processes the interleaved stereo reverb send buffer (early reflections + Schroeder tail) with smooth
    /// click-free parameter ramping and adds the wet stereo result into <paramref name="outputStereo"/>. Zero allocations.
    /// </summary>
    public void ProcessSubBlock(
        ReadOnlySpan<float> sendStereo,
        Span<float> outputStereo,
        int frames,
        in AudioReverbSettings settings)
    {
        if (frames <= 0)
            return;

        if (!_hasSmoothState)
        {
            _currentWetMix = settings.WetMix;
            _currentRoomSize = settings.RoomSize;
            _currentDamping = settings.Damping;
            _hasSmoothState = true;
        }

        var targetWet = settings.WetMix;
        if (_currentWetMix <= 1e-5f && targetWet <= 1e-5f)
        {
            _currentWetMix = 0f;
            _currentRoomSize = settings.RoomSize;
            _currentDamping = settings.Damping;
            if (_buffersDirty)
                Clear();
            return;
        }

        _buffersDirty = true;
        var invFrames = 1f / frames;
        var wet = _currentWetMix;
        var wetStep = (targetWet - wet) * invFrames;
        var roomSize = _currentRoomSize;
        var roomStep = (settings.RoomSize - roomSize) * invFrames;
        var damping = _currentDamping;
        var dampStep = (settings.Damping - damping) * invFrames;
        const float InputGain = 0.045f;
        const float EarlyInputGain = 0.24f;
        var earlyCapacity = _earlyBufferL.Length;

        for (var f = 0; f < frames; f++)
        {
            wet += wetStep;
            roomSize += roomStep;
            damping += dampStep;

            var feedback = 0.28f + roomSize * 0.64f;
            var damp1 = damping * 0.45f;
            var damp2 = 1f - damp1;
            var earlyDamp = 1f - 0.35f * damping;
            var nearWeight = 1.10f - 0.35f * roomSize;
            var farWeight = 0.45f + 0.70f * roomSize;

            var idx = f * 2;
            var inL = sendStereo[idx];
            var inR = sendStereo[idx + 1];
            var monoIn = (inL + inR) * InputGain;

            _earlyBufferL[_earlyWriteIndex] = inL * EarlyInputGain;
            _earlyBufferR[_earlyWriteIndex] = inR * EarlyInputGain;

            var earlyL = 0f;
            var earlyR = 0f;
            for (var t = 0; t < _earlyDelaysL.Length; t++)
            {
                var tapWeight = EarlyTapBaseGains[t] * (t < 2 ? nearWeight : farWeight);
                var readL = _earlyWriteIndex - _earlyDelaysL[t];
                if (readL < 0)
                    readL += earlyCapacity;
                var readR = _earlyWriteIndex - _earlyDelaysR[t];
                if (readR < 0)
                    readR += earlyCapacity;
                earlyL += _earlyBufferL[readL] * tapWeight;
                earlyR += _earlyBufferR[readR] * tapWeight;
            }
            if (++_earlyWriteIndex >= earlyCapacity)
                _earlyWriteIndex = 0;

            var accL = 0f;
            var accR = 0f;
            for (var c = 0; c < _combsL.Length; c++)
            {
                accL += _combsL[c].Process(monoIn, feedback, damp1, damp2);
                accR += _combsR[c].Process(monoIn, feedback, damp1, damp2);
            }

            for (var a = 0; a < _allpassL.Length; a++)
            {
                accL = _allpassL[a].Process(accL);
                accR = _allpassR[a].Process(accR);
            }

            outputStereo[idx] += (accL + earlyL * earlyDamp) * wet;
            outputStereo[idx + 1] += (accR + earlyR * earlyDamp) * wet;
        }

        _currentWetMix = targetWet <= 1e-5f ? 0f : targetWet;
        _currentRoomSize = settings.RoomSize;
        _currentDamping = settings.Damping;
    }
}
