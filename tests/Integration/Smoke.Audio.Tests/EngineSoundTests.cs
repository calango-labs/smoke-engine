using System.Numerics;
using Xunit;

namespace Smoke.Audio.Tests;

public sealed class EngineSoundTests
{
    private const float Frame = 1f / 60f;
    private const int FrameSamples = 800;

    // Whole cycles per buffer, so each loop is seamless. At its recorded rpm a layer plays rpm / 10 Hz.
    private static AudioClip Loop(string name, int cycles)
    {
        var samples = new float[4800];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = MathF.Sin(MathF.Tau * cycles * i / samples.Length) * 0.4f;
        return new AudioClip(name, 48_000, 1, samples);
    }

    private static readonly EngineSoundLayer[] OnLayers =
        [new(Loop("on3000", 30), 3000f), new(Loop("on1000", 10), 1000f), new(Loop("on2000", 20), 2000f)];

    private static readonly EngineSoundLayer[] AllLayers =
        [.. OnLayers, new(Loop("off1000", 10), 1000f, true), new(Loop("off3000", 30), 3000f, true)];

    private static AudioPlayOptions Options => new() { Priority = 200 };

    private static (RecordingAudioEngine Engine, EngineSound Sound) Create(EngineSoundLayer[] layers, int maxVoices = 16) =>
        (new RecordingAudioEngine(AudioEngine.CreateHeadless(maxVoices)), new EngineSound(layers, Options));

    private static void Settle(RecordingAudioEngine engine, EngineSound sound, float rpm, float load, int frames = 60)
    {
        var buffer = new float[FrameSamples * 2];
        for (var i = 0; i < frames; i++)
        {
            sound.Update(engine, rpm, load, Frame);
            engine.Inner.RenderHeadless(buffer);
        }
    }

    [Theory]
    [InlineData(1500f, 1f)]
    [InlineData(2250f, 0.5f)]
    public void NeighbouringLayersCrossfadeAtEqualPowerAndArePitchedToRpm(float rpm, float load)
    {
        var (engine, sound) = Create(AllLayers);
        using var _ = engine;
        Settle(engine, sound, rpm, load);

        var power = 0f;
        foreach (var voice in engine.Voices.Values)
        {
            power += voice.Volume * voice.Volume;
            var recorded = float.Parse(voice.Clip.Name.AsSpan(voice.Clip.Name.StartsWith("off") ? 3 : 2));
            if (voice.Volume > 0f)
                Assert.Equal(rpm / recorded, voice.Pitch, 4);
        }
        Assert.Equal(1f, power, 4);
    }

    [Fact]
    public void OutermostLayersHoldAndPitchStaysInsideTheMixerRange()
    {
        var (engine, sound) = Create(OnLayers);
        using var _ = engine;
        Settle(engine, sound, 50f, 1f);
        var low = engine.Voices.Values.Single(v => v.Volume > 0f);
        Assert.Equal("on1000", low.Clip.Name);
        Assert.Equal(0.125f, low.Pitch);
        Assert.Equal(1f, low.Volume, 4);

        Settle(engine, sound, 90_000f, 0f);
        var high = engine.Voices.Values.Single(v => v.Volume > 0f);
        Assert.Equal("on3000", high.Clip.Name);
        Assert.Equal(4f, high.Pitch);
        Assert.Equal(sound.OffThrottleVolume, high.Volume, 4);
    }

    [Fact]
    public void RevSweepRendersContinuouslyWithoutRestartingAudibleVoices()
    {
        var (engine, sound) = Create(AllLayers);
        using var _ = engine;
        var buffer = new float[FrameSamples * 2];
        var previous = 0f;
        var largestStep = 0f;
        var peak = 0f;
        for (var frame = 0; frame < 600; frame++)
        {
            var t = frame / 600f;
            var rpm = 800f + 2400f * (1f - MathF.Abs(2f * t - 1f));
            sound.Update(engine, rpm, frame % 200 < 100 ? 1f : 0f, Frame);
            engine.Inner.RenderHeadless(buffer);
            for (var i = 0; i < buffer.Length; i += 2)
            {
                largestStep = MathF.Max(largestStep, MathF.Abs(buffer[i] - previous));
                peak = MathF.Max(peak, MathF.Abs(buffer[i]));
                previous = buffer[i];
            }
        }

        Assert.True(peak > 0.2f);
        // The steepest voice moves about 0.012 per sample; a restart or gain jump would step by tenths.
        Assert.True(largestStep < 0.04f, $"largest sample step {largestStep}");
        Assert.Equal(0, engine.AudibleStops);
        // Each rpm layer is passed once upward and once downward.
        foreach (var plays in engine.PlaysByClip.Values)
            Assert.InRange(plays, 1, 3);
    }

    [Fact]
    public void HoveringAtALayerBoundaryDoesNotChurnVoices()
    {
        var (engine, sound) = Create(OnLayers);
        using var _ = engine;
        for (var i = 0; i < 200; i++)
            Settle(engine, sound, i % 2 == 0 ? 1990f : 2010f, 1f, frames: 1);

        Assert.All(engine.PlaysByClip.Values, static plays => Assert.Equal(1, plays));
        Assert.Equal(0, engine.Stops);

        Settle(engine, sound, 1000f, 1f);
        Assert.Equal(1, engine.Inner.GetStats().ActiveVoices);
    }

    [Fact]
    public void StolenVoicesReturnAfterAPauseAndStopReleasesEverything()
    {
        var (engine, sound) = Create(OnLayers, maxVoices: 2);
        using var _ = engine;
        Settle(engine, sound, 1500f, 1f);
        Assert.Equal(2, engine.Plays);

        engine.Inner.StopAll();
        Settle(engine, sound, 1500f, 1f, frames: 10);
        Assert.Equal(2, engine.Plays);
        Settle(engine, sound, 1500f, 1f);
        Assert.Equal(4, engine.Plays);
        Assert.Equal(2, engine.Inner.GetStats().ActiveVoices);

        sound.Stop(engine);
        Assert.Equal(0, engine.Inner.GetStats().ActiveVoices);
    }

    [Fact]
    public void SpatialVoicesFollowTheSource()
    {
        var engine = new RecordingAudioEngine(AudioEngine.CreateHeadless());
        using var _ = engine;
        var sound = new EngineSound(OnLayers, AudioPlayOptions.Create3D(default, dopplerFactor: 1f));
        var position = new Vector3(4f, 0f, -2f);
        var velocity = new Vector3(0f, 0f, 30f);
        for (var i = 0; i < 3; i++)
            sound.Update(engine, 1000f, 1f, Frame, position, velocity);

        var voice = Assert.Single(engine.Voices.Values);
        Assert.Equal(position, voice.Position);
        Assert.Equal(velocity, voice.Velocity);
    }

    [Fact]
    public void UpdatingDoesNotAllocate()
    {
        using var engine = AudioEngine.CreateHeadless();
        var sound = new EngineSound(AllLayers, Options);
        var buffer = new float[FrameSamples * 2];
        Run(120);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run(600);
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());

        void Run(int frames)
        {
            for (var i = 0; i < frames; i++)
            {
                sound.Update(engine, 800f + i % 120 * 20f, i % 90 / 90f, Frame);
                engine.RenderHeadless(buffer);
            }
        }
    }

    [Fact]
    public void LayersAreValidated()
    {
        Assert.Throws<ArgumentException>(() => new EngineSound([], Options));
        Assert.Throws<ArgumentException>(() => new EngineSound([AllLayers[^1]], Options));
        Assert.Throws<ArgumentException>(() => new EngineSound([OnLayers[0], OnLayers[0]], Options));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EngineSound([new(OnLayers[0].Clip, 0f)], Options));
    }

    [Fact]
    public void AudioLoopAppliesPitchChanges()
    {
        using var engine = new RecordingAudioEngine(AudioEngine.CreateHeadless());
        var loop = default(AudioLoop);
        var clip = OnLayers[0].Clip;
        loop.Update(engine, clip, AudioBus.Sfx, 1f, 128, 0f, pitch: 1.5f);
        Assert.Equal(1.5f, engine.Voices.Values.Single().Pitch);
        loop.Update(engine, clip, AudioBus.Sfx, 1f, 128, 0f, pitch: 0.75f);
        Assert.Equal(0.75f, engine.Voices.Values.Single().Pitch);
        Assert.Equal(1, engine.Plays);
    }

    private sealed class RecordedVoice
    {
        public required AudioClip Clip;
        public float Volume;
        public float Pitch;
        public Vector3 Position;
        public Vector3 Velocity;
    }

    private sealed class RecordingAudioEngine(AudioEngine inner) : IAudioEngine
    {
        public AudioEngine Inner => inner;
        public Dictionary<AudioVoiceHandle, RecordedVoice> Voices { get; } = [];
        public Dictionary<string, int> PlaysByClip { get; } = [];
        public int Plays { get; private set; }
        public int Stops { get; private set; }
        public int AudibleStops { get; private set; }

        public AudioVoiceHandle Play(AudioClip clip, in AudioPlayOptions options)
        {
            var handle = inner.Play(clip, options);
            Plays++;
            PlaysByClip[clip.Name] = PlaysByClip.GetValueOrDefault(clip.Name) + 1;
            Voices[handle] = new RecordedVoice
            {
                Clip = clip, Volume = options.Volume, Pitch = options.Pitch,
                Position = options.Position, Velocity = options.Velocity
            };
            return handle;
        }

        public void Stop(AudioVoiceHandle handle)
        {
            Stops++;
            if (Voices.Remove(handle, out var voice) && voice.Volume > 0f)
                AudibleStops++;
            inner.Stop(handle);
        }

        public void SetVoiceVolume(AudioVoiceHandle handle, float volume)
        {
            Voices[handle].Volume = volume;
            inner.SetVoiceVolume(handle, volume);
        }

        public void SetVoicePitch(AudioVoiceHandle handle, float pitch)
        {
            Voices[handle].Pitch = pitch;
            inner.SetVoicePitch(handle, pitch);
        }

        public void SetVoicePosition(AudioVoiceHandle handle, Vector3 position, Vector3 velocity = default)
        {
            Voices[handle].Position = position;
            Voices[handle].Velocity = velocity;
            inner.SetVoicePosition(handle, position, velocity);
        }

        public bool IsPlaying(AudioVoiceHandle handle) => inner.IsPlaying(handle);
        public void SetVoiceOcclusion(AudioVoiceHandle handle, float occlusion) => inner.SetVoiceOcclusion(handle, occlusion);
        public void Dispose() => inner.Dispose();

        public int SampleRate => inner.SampleRate;
        public string BackendName => inner.BackendName;
        public bool IsHardwareActive => inner.IsHardwareActive;
        public AudioListener Listener { get => inner.Listener; set => inner.Listener = value; }
        public AudioReverbSettings Reverb { get => inner.Reverb; set => inner.Reverb = value; }
        public AudioDesensitizationState AuditoryDesensitization
        {
            get => inner.AuditoryDesensitization;
            set => inner.AuditoryDesensitization = value;
        }
        public float GetBusVolume(AudioBus bus) => inner.GetBusVolume(bus);
        public void SetBusVolume(AudioBus bus, float volume) => inner.SetBusVolume(bus, volume);
        public bool IsBusMuted(AudioBus bus) => inner.IsBusMuted(bus);
        public void SetBusMuted(AudioBus bus, bool muted) => inner.SetBusMuted(bus, muted);
        public void SetBusPaused(AudioBus bus, bool paused) => inner.SetBusPaused(bus, paused);
        public AudioVoiceHandle PlayStream(IAudioStreamSource source, in AudioPlayOptions options) =>
            inner.PlayStream(source, options);
        public void StopBus(AudioBus bus) => inner.StopBus(bus);
        public void StopAll() => inner.StopAll();
        public void SetPaused(AudioVoiceHandle handle, bool paused) => inner.SetPaused(handle, paused);
        public AudioMixerStats GetStats() => inner.GetStats();
    }
}
