using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed partial class VulkanViewportRenderer
{
    // Header of the std430 LightProbeVolumeBuffer:
    // [0] = (boundsMin.xyz, intensity)
    // [1] = (boundsMax.xyz, blendDistance)
    // [2] = uvec4(countX, countY, countZ, activeFlag) encoded as 4 uint32 bits in a Vector4
    private const int LightProbeHeaderVec4Count = 3;
    private const int LightProbeShVec4Count = SphericalHarmonicsL2.CoefficientCount;

    private Vector4[]? _lightProbePacked;
    private int _lightProbePackedCount;
    private readonly int[] _lightProbeSlotVersions = new int[MaxFramesInFlight];
    private int _lightProbeVersion;
    private bool _hasLightProbeVolume;

    internal bool HasLightProbeVolumeAllocation => _lightProbePacked is not null;

    /// <inheritdoc />
    public void SetLightProbeVolume(LightProbeVolume? volume)
    {
        if (volume is null)
        {
            if (_hasLightProbeVolume)
                _lightProbeVersion++;
            _hasLightProbeVolume = false;
            return;
        }

        var requiredVec4s = LightProbeHeaderVec4Count + volume.ProbeCount * LightProbeShVec4Count;
        if (_lightProbePacked is null || _lightProbePacked.Length < requiredVec4s)
            _lightProbePacked = new Vector4[requiredVec4s];

        _lightProbePacked[0] = new Vector4(volume.BoundsMin, volume.Intensity);
        _lightProbePacked[1] = new Vector4(volume.BoundsMax, volume.BlendDistance);
        _lightProbePacked[2] = new Vector4(
            BitConverter.UInt32BitsToSingle((uint)volume.CountX),
            BitConverter.UInt32BitsToSingle((uint)volume.CountY),
            BitConverter.UInt32BitsToSingle((uint)volume.CountZ),
            BitConverter.UInt32BitsToSingle(1u));

        var probes = volume.Probes;
        var dst = LightProbeHeaderVec4Count;
        for (var i = 0; i < probes.Length; i++)
        {
            ref readonly var sh = ref probes[i];
            _lightProbePacked[dst++] = new Vector4(sh.C0, 0f);
            _lightProbePacked[dst++] = new Vector4(sh.C1, 0f);
            _lightProbePacked[dst++] = new Vector4(sh.C2, 0f);
            _lightProbePacked[dst++] = new Vector4(sh.C3, 0f);
            _lightProbePacked[dst++] = new Vector4(sh.C4, 0f);
            _lightProbePacked[dst++] = new Vector4(sh.C5, 0f);
            _lightProbePacked[dst++] = new Vector4(sh.C6, 0f);
            _lightProbePacked[dst++] = new Vector4(sh.C7, 0f);
            _lightProbePacked[dst++] = new Vector4(sh.C8, 0f);
        }

        _lightProbePackedCount = requiredVec4s;
        _hasLightProbeVolume = true;
        _lightProbeVersion++;
    }

    private void CreateLightProbeBuffers()
    {
        // Bind a 48-byte zeroed header placeholder until a game supplies a light probe volume.
        for (var slot = 0; slot < MaxFramesInFlight; slot++)
        {
            _lightProbeVolumeRing.AcquireMappedSpan(slot, LightProbeHeaderVec4Count, out _).Clear();
            _lightProbeSlotVersions[slot] = _hasLightProbeVolume ? _lightProbeVersion - 1 : _lightProbeVersion;
        }
    }

    /// <summary>Copies the active light probe volume into this frame's slot when changed, growing lazily on first use.</summary>
    private void WriteLightProbeVolume()
    {
        var slot = _frameIndex;
        if (_lightProbeSlotVersions[slot] == _lightProbeVersion)
            return;

        if (_hasLightProbeVolume && _lightProbePacked is { } packed && _lightProbePackedCount >= LightProbeHeaderVec4Count)
        {
            var buffer = _lightProbeVolumeRing.AcquireMappedSpan(slot, _lightProbePackedCount, out var grew);
            if (grew)
                _shadowDescriptors.UpdateStorageBuffer(slot, 15, _lightProbeVolumeRing.GetBuffer(slot).Handle, _lightProbeVolumeRing.GetByteLength(slot));
            packed.AsSpan(0, _lightProbePackedCount).CopyTo(buffer);
        }
        else
        {
            var buffer = _lightProbeVolumeRing.AcquireMappedSpan(slot, LightProbeHeaderVec4Count, out _);
            buffer[0] = Vector4.Zero;
            buffer[1] = Vector4.Zero;
            buffer[2] = Vector4.Zero;
        }

        _lightProbeSlotVersions[slot] = _lightProbeVersion;
    }
}
