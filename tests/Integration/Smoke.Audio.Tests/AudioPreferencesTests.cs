using Smoke.Runtime;
using Xunit;

namespace Smoke.Audio.Tests;

public sealed class AudioPreferencesTests
{
    [Fact]
    public async Task StoreLoadsDefaultsRoundTripsAndRecoversFromInvalidFiles()
    {
        var directory = Directory.CreateTempSubdirectory("smoke-audio-prefs-");
        var path = Path.Combine(directory.FullName, "audio.json");
        try
        {
            var store = new AudioPreferencesStore(path, AudioPreferences.Default);
            Assert.Equal(AudioPreferences.Default, store.Load());

            var updated = new AudioPreferences(75, 50, 25, true);
            await store.SaveAsync(updated, TestContext.Current.CancellationToken);
            Assert.Equal(updated, store.Load());

            using var engine = AudioEngine.CreateHeadless();
            updated.Apply(engine);
            Assert.Equal(updated, AudioPreferences.Capture(engine));

            string[] invalidInputs =
            [
                "{",
                """{"version":1,"masterVolumePercent":101,"sfxVolumePercent":100,"ambientVolumePercent":100,"muted":false}""",
                """{"version":1,"masterVolumePercent":50,"sfxVolumePercent":-1,"ambientVolumePercent":100,"muted":false}""",
                """{"version":2,"masterVolumePercent":50,"sfxVolumePercent":50,"ambientVolumePercent":50,"muted":false}"""
            ];
            foreach (var invalid in invalidInputs)
            {
                await File.WriteAllTextAsync(path, invalid, TestContext.Current.CancellationToken);
                Assert.Equal(AudioPreferences.Default, store.Load());
                Assert.Equal(invalid, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
            }
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
            directory.Delete();
        }
    }
}
