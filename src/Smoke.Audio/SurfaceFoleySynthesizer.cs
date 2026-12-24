using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Audio;

/// <summary>Physical surface material categories for procedural SIMD Foley synthesis.</summary>
public enum SurfaceFoleyMaterial : byte
{
    DryDirt = 0,
    Gravel = 1,
    SaturatedMud = 2,
    SheetMetal = 3,
    Wood = 4
}

/// <summary>Interaction event classes for surface Foley synthesis.</summary>
public enum SurfaceFoleyEvent : byte
{
    Footstep = 0,
    VehicleSkid = 1,
    Impact = 2,
    Ricochet = 3
}

/// <summary>
/// Allocation-free procedural SIMD synthesizer for surface-aware footsteps, tire skids, impacts, and ricochets.
/// </summary>
public static class SurfaceFoleySynthesizer
{
    private const float OutputClipLimit = 0.98f;

    /// <summary>Synthesizes mono PCM samples into <paramref name="monoOutput"/> with zero heap allocations.</summary>
    public static void Synthesize(
        Span<float> monoOutput,
        int sampleRate,
        SurfaceFoleyMaterial material,
        SurfaceFoleyEvent kind,
        float intensity01 = 1f,
        float wetness01 = 0f,
        uint seed = 1u)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(intensity01);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(wetness01);

        if (monoOutput.IsEmpty)
            return;

        var intensity = Math.Clamp(intensity01, 0f, 1f);
        var wetness = Math.Clamp(wetness01, 0f, 1f);
        var rng = seed == 0u ? 1u : seed;
        var length = monoOutput.Length;
        var invSampleRate = 1f / sampleRate;
        var duration = length * invSampleRate;

        float lp = 0f;
        float lp2 = 0f;
        float hpPrevIn = 0f;
        float hpPrevOut = 0f;

        for (var i = 0; i < length; i++)
        {
            var t = i * invSampleRate;
            var u = (float)i / length;
            var noise = NextSigned(ref rng);

            var env = ComputeEventEnvelope(kind, t, duration, u);
            float raw;

            switch (material)
            {
                case SurfaceFoleyMaterial.DryDirt:
                    lp = lp * 0.80f + noise * 0.20f;
                    var thump = MathF.Sin(MathF.Tau * (95f - 35f * u) * t) * MathF.Exp(-t * 36f);
                    raw = thump * 0.45f + lp * 0.55f + (noise - lp) * 0.25f;
                    break;

                case SurfaceFoleyMaterial.Gravel:
                    // Multi-grain sharp impulses modulated by sparse pebble hits.
                    var pebbleGate = ((NextUInt(ref rng) & 7u) == 0u) ? 1.85f : 0.42f;
                    var hp = noise - hpPrevIn + 0.72f * hpPrevOut;
                    hpPrevIn = noise;
                    hpPrevOut = hp;
                    lp = lp * 0.55f + noise * 0.45f;
                    raw = (hp * 0.60f * pebbleGate + lp * 0.30f) * (kind == SurfaceFoleyEvent.VehicleSkid ? 1.15f : 1.0f);
                    break;

                case SurfaceFoleyMaterial.SaturatedMud:
                    // Damped viscous squelch with descending formant suction sweep.
                    lp = lp * 0.91f + noise * 0.09f;
                    lp2 = lp2 * 0.88f + lp * 0.12f;
                    var squelchHz = 280f - 170f * u;
                    var squelch = MathF.Sin(MathF.Tau * squelchHz * t) * MathF.Exp(-MathF.Abs(u - 0.38f) * 6.5f);
                    raw = lp2 * 0.85f + squelch * 0.55f;
                    break;

                case SurfaceFoleyMaterial.SheetMetal:
                    // Inharmonic metallic modal partials + high-Q ping/whine for ricochets.
                    var pitchGlide = kind == SurfaceFoleyEvent.Ricochet ? 1.0f + 1.6f * (1f - u) : 1.0f;
                    var m1 = MathF.Sin(MathF.Tau * 680f * pitchGlide * t);
                    var m2 = MathF.Sin(MathF.Tau * 1190f * pitchGlide * t) * 0.65f;
                    var m3 = MathF.Sin(MathF.Tau * 1870f * pitchGlide * t) * 0.38f;
                    raw = (m1 + m2 + m3) * 0.36f + noise * 0.18f * MathF.Exp(-t * 45f);
                    break;

                case SurfaceFoleyMaterial.Wood:
                default:
                    // Warm hollow body resonance + dry knock transient.
                    var w1 = MathF.Sin(MathF.Tau * 210f * t) * 0.55f;
                    var w2 = MathF.Sin(MathF.Tau * 460f * t) * 0.32f;
                    var w3 = MathF.Sin(MathF.Tau * 840f * t) * 0.16f;
                    lp = lp * 0.72f + noise * 0.28f;
                    raw = (w1 + w2 + w3) * MathF.Exp(-t * 24f) + lp * 0.35f;
                    break;
            }

            if (wetness > 0f && material != SurfaceFoleyMaterial.SaturatedMud)
            {
                var splash = (noise - lp) * 0.30f * wetness * MathF.Exp(-t * 28f);
                raw = raw * (1f - 0.25f * wetness) + splash;
            }

            monoOutput[i] = raw * env;
        }

        // SIMD gain scaling and soft clamp over the output span.
        var gain = (0.35f + 0.55f * intensity) * (kind == SurfaceFoleyEvent.Impact || kind == SurfaceFoleyEvent.Ricochet ? 1.15f : 0.90f);
        ApplyGainAndClampSimd(monoOutput, gain, OutputClipLimit);
    }

    /// <summary>Allocates and synthesizes a reusable mono <see cref="AudioClip"/> for bank initialization.</summary>
    public static AudioClip CreateClip(
        int sampleRate,
        float durationSeconds,
        SurfaceFoleyMaterial material,
        SurfaceFoleyEvent kind,
        float intensity01 = 1f,
        float wetness01 = 0f,
        uint seed = 1u)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(durationSeconds);

        var frames = Math.Max(1, (int)MathF.Round(sampleRate * durationSeconds));
        var buffer = new float[frames];
        Synthesize(buffer, sampleRate, material, kind, intensity01, wetness01, seed);
        return AudioClip.CreateFromOwned($"foley_{material}_{kind}_{seed}", sampleRate, 1, buffer);
    }

    private static float ComputeEventEnvelope(SurfaceFoleyEvent kind, float t, float duration, float u) =>
        kind switch
        {
            SurfaceFoleyEvent.Footstep => MathF.Sin(MathF.PI * Math.Clamp(u * 1.15f, 0f, 1f)) * MathF.Exp(-t * 18f) + 0.08f * (1f - u),
            SurfaceFoleyEvent.VehicleSkid => MathF.Min(1f, u * 8f) * MathF.Min(1f, (1f - u) * 5f) * (0.78f + 0.22f * MathF.Sin(MathF.Tau * 14f * t)),
            SurfaceFoleyEvent.Ricochet => MathF.Exp(-t * Math.Max(6f, 2.8f / Math.Max(0.02f, duration))),
            _ => MathF.Min(1f, u * 24f) * MathF.Exp(-t * 22f)
        };

    private static void ApplyGainAndClampSimd(Span<float> samples, float gain, float limit)
    {
        var i = 0;
        if (Vector.IsHardwareAccelerated && samples.Length >= Vector<float>.Count)
        {
            var vGain = new Vector<float>(gain);
            var vMin = new Vector<float>(-limit);
            var vMax = new Vector<float>(limit);
            var vecCount = Vector<float>.Count;
            for (; i <= samples.Length - vecCount; i += vecCount)
            {
                var v = new Vector<float>(samples.Slice(i, vecCount)) * vGain;
                v = Vector.Min(vMax, Vector.Max(vMin, v));
                v.CopyTo(samples.Slice(i, vecCount));
            }
        }

        for (; i < samples.Length; i++)
            samples[i] = Math.Clamp(samples[i] * gain, -limit, limit);
    }

    private static uint NextUInt(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }

    private static float NextSigned(ref uint state) =>
        (NextUInt(ref state) & 0x00FFFFFFu) * (2f / 16777216f) - 1f;
}
