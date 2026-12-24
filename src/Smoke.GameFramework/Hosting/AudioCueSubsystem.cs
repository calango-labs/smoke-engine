namespace Smoke.Hosting;

/// <summary>Receives gameplay audio cues without requiring a particular mixer or device.</summary>
public interface IAudioCueSink
{
    void Dispatch(in AudioCueEvent cue);
}

/// <summary>Delivers fixed and variable update cues before the host clears its frame channels.</summary>
public sealed partial class AudioCueSubsystem : GameSubsystem
{
    private IAudioCueSink _sink = null!;

    public override int ExecutionOrder => 185;

    protected override void OnInitialize() => _sink = Services.GetRequired<IAudioCueSink>();

    protected override void OnLateUpdate(in FrameStepContext frame)
    {
        foreach (ref readonly var cue in Events.Read<AudioCueEvent>())
            _sink.Dispatch(in cue);
    }
}

public static class AudioCueHostBuilderExtensions
{
    /// <summary>Registers a borrowed sink. Omit this registration to run without audio output.</summary>
    public static GameHostBuilder AddAudioCues(this GameHostBuilder builder, IAudioCueSink sink, int capacity = 32) =>
        builder.ReserveEvents<AudioCueEvent>(capacity)
            .UseService(sink)
            .TryAddSubsystem(new AudioCueSubsystem());
}
