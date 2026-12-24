using System.Numerics;
using Xunit;

namespace Smoke.Audio.Tests;

public sealed class AudioCueTableTests
{
    private static AudioClip CreateClip(string name) =>
        new(name, sampleRate: 48000, channels: 1, new float[64]);

    [Fact]
    public void RegisterLookupOverwriteAndGrowthAreAllocationFreeOnLookup()
    {
        var table = new AudioCueTable(initialCapacity: 8);
        var clipA = CreateClip("clip_a");
        var clipB = CreateClip("clip_b");

        table.Register(new AudioCueId(2), new AudioCueDefinition(clipA, Volume: 0.6f, MaxDistance: 20f));
        table.Register(new AudioCueId(40), new AudioCueDefinition(clipB, Volume: 0.9f, Is2D: true, Bus: AudioBus.UI));

        Assert.True(table.TryGet(2, out var gotA));
        Assert.Same(clipA, gotA.Clip);
        Assert.Equal(0.6f, gotA.Volume);

        Assert.True(table.TryGet(new AudioCueId(40), out var gotB));
        Assert.Same(clipB, gotB.Clip);
        Assert.True(gotB.Is2D);
        Assert.Equal(AudioBus.UI, gotB.Bus);

        Assert.False(table.TryGet(-1, out _));
        Assert.False(table.TryGet(15, out _));
        Assert.False(table.TryGet(500, out _));

        // Overwrite works cleanly.
        table.Register(2, new AudioCueDefinition(clipB, Volume: 0.4f));
        Assert.True(table.TryGet(2, out var overwritten));
        Assert.Same(clipB, overwritten.Clip);
        Assert.Equal(0.4f, overwritten.Volume);

        // Lookup + ToPlayOptions on hot path allocates 0 bytes.
        var pos = new Vector3(10f, 1f, 20f);
        _ = table.TryGet(2, out var warm);
        _ = warm.ToPlayOptions(pos);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
        {
            if (table.TryGet(2, out var entry))
                _ = entry.ToPlayOptions(pos);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void ToPlayOptionsAppliesOffset2DFlagAndLoudnessScaling()
    {
        var clip = CreateClip("gunshot");
        var def3D = new AudioCueDefinition(
            clip,
            AudioBus.Sfx,
            Volume: 0.9f,
            Pitch: 0.85f,
            MinDistance: 3f,
            MaxDistance: 60f,
            Rolloff: 0.9f,
            Priority: 220,
            Is2D: false,
            PositionOffset: new Vector3(0f, 1.5f, 0f));

        var opts3D = def3D.ToPlayOptions(new Vector3(1f, 2f, 3f), volumeScale: 0.5f, distanceScale: 0.5f);
        Assert.True(opts3D.Spatial);
        Assert.Equal(new Vector3(1f, 3.5f, 3f), opts3D.Position);
        Assert.Equal(0.45f, opts3D.Volume, 4);
        Assert.Equal(30f, opts3D.MaxDistance, 4);
        Assert.Equal(0.85f, opts3D.Pitch, 4);
        Assert.Equal(220, opts3D.Priority);

        var def2D = new AudioCueDefinition(clip, AudioBus.UI, Volume: 0.5f, Priority: 200, Is2D: true);
        var opts2D = def2D.ToPlayOptions(new Vector3(99f, 99f, 99f));
        Assert.False(opts2D.Spatial);
        Assert.Equal(AudioBus.UI, opts2D.Bus);
        Assert.Equal(0.5f, opts2D.Volume, 4);
        Assert.Equal(200, opts2D.Priority);
    }
}
