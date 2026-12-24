using Xunit;

namespace Smoke.Audio.Tests;

public sealed class SurfaceFoleyTests
{
    [Fact]
    public void SynthesizeProducesBoundedDistinctWaveformsAcrossMaterialsAndEvents()
    {
        const int sampleRate = 48000;
        Span<float> buffer = stackalloc float[4800];
        var materials = Enum.GetValues<SurfaceFoleyMaterial>();
        var events = Enum.GetValues<SurfaceFoleyEvent>();

        var mudRms = 0f;
        var gravelHighEnergy = 0f;
        var metalHighEnergy = 0f;

        foreach (var material in materials)
        {
            foreach (var kind in events)
            {
                SurfaceFoleySynthesizer.Synthesize(buffer, sampleRate, material, kind, intensity01: 0.9f, wetness01: 0.15f, seed: 42u);

                double sumSq = 0;
                double highDiffSq = 0;
                for (var i = 0; i < buffer.Length; i++)
                {
                    var sample = buffer[i];
                    Assert.True(float.IsFinite(sample));
                    Assert.InRange(sample, -1f, 1f);
                    sumSq += sample * sample;
                    if (i > 0)
                    {
                        var diff = sample - buffer[i - 1];
                        highDiffSq += diff * diff;
                    }
                }

                var rms = MathF.Sqrt((float)(sumSq / buffer.Length));
                Assert.True(rms > 0.005f, $"Expected non-silent waveform for {material}/{kind}, got rms={rms}.");

                if (kind == SurfaceFoleyEvent.Footstep)
                {
                    if (material == SurfaceFoleyMaterial.SaturatedMud)
                        mudRms = MathF.Sqrt((float)(highDiffSq / buffer.Length)) / rms;
                    else if (material == SurfaceFoleyMaterial.Gravel)
                        gravelHighEnergy = MathF.Sqrt((float)(highDiffSq / buffer.Length)) / rms;
                    else if (material == SurfaceFoleyMaterial.SheetMetal)
                        metalHighEnergy = MathF.Sqrt((float)(highDiffSq / buffer.Length)) / rms;
                }
            }
        }

        Assert.True(gravelHighEnergy > mudRms, "Gravel should retain higher transient energy than damped mud.");
        Assert.True(metalHighEnergy > mudRms, "SheetMetal should retain higher modal energy than damped mud.");
    }

    [Fact]
    public void SynthesizeAllocatesZeroHeapBytes()
    {
        const int sampleRate = 48000;
        var buffer = new float[2400];

        // Warmup JIT.
        SurfaceFoleySynthesizer.Synthesize(buffer, sampleRate, SurfaceFoleyMaterial.DryDirt, SurfaceFoleyEvent.Footstep);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            var material = (SurfaceFoleyMaterial)(i % 5);
            var kind = (SurfaceFoleyEvent)(i % 4);
            SurfaceFoleySynthesizer.Synthesize(buffer, sampleRate, material, kind, intensity01: 0.8f, wetness01: 0.3f, seed: (uint)(i + 1));
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void CreateClipValidatesArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SurfaceFoleySynthesizer.CreateClip(0, 0.1f, SurfaceFoleyMaterial.Wood, SurfaceFoleyEvent.Impact));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SurfaceFoleySynthesizer.CreateClip(48000, 0f, SurfaceFoleyMaterial.Wood, SurfaceFoleyEvent.Impact));

        var clip = SurfaceFoleySynthesizer.CreateClip(48000, 0.12f, SurfaceFoleyMaterial.SheetMetal, SurfaceFoleyEvent.Ricochet);
        Assert.Equal(48000, clip.SampleRate);
        Assert.Equal(1, clip.Channels);
        Assert.Equal(5760, clip.FrameCount);
    }
}
