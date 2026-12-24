using Smoke.Audio;
using Smoke.Core;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Runtime;

/// <summary>Audio bus percentages and mute state requested by the player.</summary>
public readonly record struct AudioPreferences(
    int MasterVolumePercent,
    int SfxVolumePercent,
    int AmbientVolumePercent,
    bool Muted)
{
    public static AudioPreferences Default { get; } = new(100, 100, 100, false);

    public static AudioPreferences Capture(IAudioEngine audio)
    {
        ArgumentNullException.ThrowIfNull(audio);
        return new AudioPreferences(
            ToPercent(audio.GetBusVolume(AudioBus.Master)),
            ToPercent(audio.GetBusVolume(AudioBus.Sfx)),
            ToPercent(audio.GetBusVolume(AudioBus.Ambient)),
            audio.IsBusMuted(AudioBus.Master));
    }

    public void Apply(IAudioEngine audio)
    {
        ArgumentNullException.ThrowIfNull(audio);
        audio.SetBusVolume(AudioBus.Master, Math.Clamp(MasterVolumePercent, 0, 100) * 0.01f);
        var sfx = Math.Clamp(SfxVolumePercent, 0, 100) * 0.01f;
        audio.SetBusVolume(AudioBus.Sfx, sfx);
        audio.SetBusVolume(AudioBus.UI, sfx);
        audio.SetBusVolume(AudioBus.Ambient, Math.Clamp(AmbientVolumePercent, 0, 100) * 0.01f);
        audio.SetBusMuted(AudioBus.Master, Muted);
    }

    internal bool IsValid =>
        MasterVolumePercent is >= 0 and <= 100 &&
        SfxVolumePercent is >= 0 and <= 100 &&
        AmbientVolumePercent is >= 0 and <= 100;

    private static int ToPercent(float volume) =>
        Math.Clamp((int)MathF.Round(volume * 100f), 0, 100);
}

/// <summary>Loads and atomically saves versioned audio preferences at an application-selected path.</summary>
public sealed class AudioPreferencesStore
{
    private const int CurrentVersion = 1;
    private readonly string _path;
    private readonly AudioPreferences _defaults;

    public AudioPreferencesStore(string path, AudioPreferences defaults)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Validate(defaults, nameof(defaults));
        _path = Path.GetFullPath(path);
        _defaults = defaults;
    }

    /// <summary>Returns the application's defaults for absent, malformed, or unsupported files.</summary>
    public AudioPreferences Load()
    {
        try
        {
            using var file = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var document = JsonSerializer.Deserialize(file, AudioPreferencesJsonContext.Default.AudioPreferencesDocument);
            if (document is { Version: CurrentVersion })
            {
                var preferences = new AudioPreferences(document.MasterVolumePercent,
                    document.SfxVolumePercent, document.AmbientVolumePercent, document.Muted);
                if (preferences.IsValid)
                    return preferences;
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return _defaults;
        }
        return _defaults;
    }

    public Task SaveAsync(AudioPreferences preferences, CancellationToken cancellationToken = default)
    {
        Validate(preferences, nameof(preferences));
        var document = new AudioPreferencesDocument(CurrentVersion, preferences.MasterVolumePercent,
            preferences.SfxVolumePercent, preferences.AmbientVolumePercent, preferences.Muted);
        return AtomicFile.ReplaceAsync(_path, (file, token) =>
            JsonSerializer.SerializeAsync(file, document, AudioPreferencesJsonContext.Default.AudioPreferencesDocument, token),
            ".audio-", cancellationToken);
    }

    private static void Validate(AudioPreferences preferences, string argumentName)
    {
        if (!preferences.IsValid)
            throw new ArgumentOutOfRangeException(argumentName, "Volume percentages must be between 0 and 100.");
    }
}

internal sealed record AudioPreferencesDocument(
    int Version,
    int MasterVolumePercent,
    int SfxVolumePercent,
    int AmbientVolumePercent,
    bool Muted);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectRequiredConstructorParameters = true,
    WriteIndented = true)]
[JsonSerializable(typeof(AudioPreferencesDocument))]
internal sealed partial class AudioPreferencesJsonContext : JsonSerializerContext;
