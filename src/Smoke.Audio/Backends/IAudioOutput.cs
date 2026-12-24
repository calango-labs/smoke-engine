namespace Smoke.Audio.Backends;

internal interface IAudioOutput : IDisposable
{
    string BackendName { get; }
    int SampleRate { get; }
    bool IsActive { get; }
    long UnderrunCount { get; }
}
