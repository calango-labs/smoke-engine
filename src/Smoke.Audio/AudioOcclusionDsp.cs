using System.Numerics;
using System.Runtime.Intrinsics;

namespace Smoke.Audio;

/// <summary>
/// Allocation-free SIMD helpers for stereo occlusion low-pass filtering and sub-block voice accumulation.
/// </summary>
internal static class AudioOcclusionDsp
{
    public static float ComputeOcclusionAlpha(float occlusion, int sampleRate)
    {
        var clamped = Math.Clamp(occlusion, 0f, 1f);
        if (clamped <= 1e-5f)
            return 1f;

        // Exponential cutoff curve: 18 kHz (open) down to 450 Hz (fully occluded).
        var cutoffHz = 18000f * MathF.Pow(450f / 18000f, clamped);
        var rc = MathF.Tau * cutoffHz;
        var baseAlpha = Math.Clamp(rc / (rc + sampleRate), 0.01f, 1f);
        if (clamped < 0.1f)
            return 1f + (baseAlpha - 1f) * (clamped * 10f);
        return baseAlpha;
    }

    public static void ApplyStereoOcclusionLowPass(
        Span<float> interleavedStereo,
        int frames,
        int sampleRate,
        float startOcclusion,
        float targetOcclusion,
        ref float lpfL,
        ref float lpfR,
        ref bool filterInitialized)
    {
        if (frames <= 0)
            return;

        if (!filterInitialized)
        {
            lpfL = interleavedStereo[0];
            lpfR = interleavedStereo[1];
            filterInitialized = true;
        }

        var startAlpha = ComputeOcclusionAlpha(startOcclusion, sampleRate);
        var targetAlpha = ComputeOcclusionAlpha(targetOcclusion, sampleRate);
        var alphaStep = MathF.Abs(targetAlpha - startAlpha) > 1e-5f
            ? (targetAlpha - startAlpha) / frames
            : 0f;

        var state = Vector128.Create(lpfL, lpfR, 0f, 0f);
        var alpha = startAlpha;

        if (alphaStep == 0f)
        {
            if (targetAlpha >= 0.9999f)
            {
                var lastIdx = (frames - 1) * 2;
                lpfL = interleavedStereo[lastIdx];
                lpfR = interleavedStereo[lastIdx + 1];
                return;
            }

            var vAlpha = Vector128.Create(targetAlpha, targetAlpha, 0f, 0f);
            for (var f = 0; f < frames; f++)
            {
                var idx = f * 2;
                var input = Vector128.Create(interleavedStereo[idx], interleavedStereo[idx + 1], 0f, 0f);
                state += vAlpha * (input - state);
                interleavedStereo[idx] = state.GetElement(0);
                interleavedStereo[idx + 1] = state.GetElement(1);
            }
        }
        else
        {
            for (var f = 0; f < frames; f++)
            {
                alpha += alphaStep;
                var idx = f * 2;
                var input = Vector128.Create(interleavedStereo[idx], interleavedStereo[idx + 1], 0f, 0f);
                var vAlpha = Vector128.Create(alpha, alpha, 0f, 0f);
                state += vAlpha * (input - state);
                interleavedStereo[idx] = state.GetElement(0);
                interleavedStereo[idx + 1] = state.GetElement(1);
            }
        }

        lpfL = state.GetElement(0);
        lpfR = state.GetElement(1);
    }

    public static void AccumulateVoiceSimd(
        ReadOnlySpan<float> voiceBuf,
        Span<float> mainBlock,
        Span<float> reverbSend,
        float sendGain,
        int sampleCount)
    {
        var i = 0;
        var simdWidth = Vector<float>.Count;
        var hasSend = sendGain > 1e-4f;

        if (Vector.IsHardwareAccelerated && sampleCount >= simdWidth)
        {
            var limit = sampleCount - simdWidth;
            if (hasSend)
            {
                var vSend = new Vector<float>(sendGain);
                for (; i <= limit; i += simdWidth)
                {
                    var v = new Vector<float>(voiceBuf.Slice(i, simdWidth));
                    var m = new Vector<float>(mainBlock.Slice(i, simdWidth)) + v;
                    m.CopyTo(mainBlock.Slice(i, simdWidth));
                    var r = new Vector<float>(reverbSend.Slice(i, simdWidth)) + v * vSend;
                    r.CopyTo(reverbSend.Slice(i, simdWidth));
                }
            }
            else
            {
                for (; i <= limit; i += simdWidth)
                {
                    var v = new Vector<float>(voiceBuf.Slice(i, simdWidth));
                    var m = new Vector<float>(mainBlock.Slice(i, simdWidth)) + v;
                    m.CopyTo(mainBlock.Slice(i, simdWidth));
                }
            }
        }

        if (hasSend)
        {
            for (; i < sampleCount; i++)
            {
                var v = voiceBuf[i];
                mainBlock[i] += v;
                reverbSend[i] += v * sendGain;
            }
        }
        else
        {
            for (; i < sampleCount; i++)
                mainBlock[i] += voiceBuf[i];
        }
    }
}
