using Silk.NET.Vulkan;
using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct GpuDeformationLattice
{
    public Vector4 InvHalfSizeAndFlags;
    public GpuLatticeNodes Nodes;

    [InlineArray(MeshDeformationLattice.NodeCount)]
    public struct GpuLatticeNodes
    {
        private Vector4 _first;
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct DeformationLatticeSsbo
{
    public GpuLatticeArray Lattices;

    [InlineArray(ISceneRenderQueue.MaxDeformationLatticeSlots)]
    public struct GpuLatticeArray
    {
        private GpuDeformationLattice _first;
    }
}

/// <summary>
/// Per-frame-in-flight mapped SSBO holding up to 64 24-node volumetric deformation lattices (400 B each).
/// Steady frames with unchanged lattices perform zero GPU writes and zero managed allocations.
/// </summary>
internal sealed unsafe class VulkanDeformationLatticeBuffer(IVulkanPassHost host, int maxFramesInFlight)
{
    private GpuDeformationLattice[]? _cpuLattices;
    private readonly ulong[] _dirtyMaskByFrame = new ulong[maxFramesInFlight];

    public bool HasAllocation => _cpuLattices is not null;

    public VulkanMappedBufferRing<GpuDeformationLattice> Ring { get; } =
        new(host, maxFramesInFlight, BufferUsageFlags.StorageBufferBit, "deformation lattices");

    public void Create()
    {
        // Bind a single zeroed placeholder lattice until a game activates a deformation slot.
        for (var slot = 0; slot < maxFramesInFlight; slot++)
        {
            *Ring.AcquireMappedPointer(slot, 1, out _) = default;
            _dirtyMaskByFrame[slot] = _cpuLattices is not null ? ulong.MaxValue : 0UL;
        }
    }

    public void Set(int oneBasedSlot, in MeshDeformationLattice lattice)
    {
        if (oneBasedSlot is < 1 or > ISceneRenderQueue.MaxDeformationLatticeSlots)
            throw new ArgumentOutOfRangeException(nameof(oneBasedSlot),
                $"Deformation lattice slot must lie in [1, {ISceneRenderQueue.MaxDeformationLatticeSlots}].");

        var index = oneBasedSlot - 1;
        GpuDeformationLattice packed = default;
        if (lattice.IsActive)
        {
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(lattice.HalfSize.X);
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(lattice.HalfSize.Y);
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(lattice.HalfSize.Z);
            packed.InvHalfSizeAndFlags = new Vector4(
                1f / lattice.HalfSize.X,
                1f / lattice.HalfSize.Y,
                1f / lattice.HalfSize.Z,
                1f);
            for (var i = 0; i < MeshDeformationLattice.NodeCount; i++)
                packed.Nodes[i] = new Vector4(lattice.Displacements[i], 0f);
        }

        _cpuLattices ??= new GpuDeformationLattice[ISceneRenderQueue.MaxDeformationLatticeSlots];
        _cpuLattices[index] = packed;
        var bit = 1UL << index;
        for (var f = 0; f < _dirtyMaskByFrame.Length; f++)
            _dirtyMaskByFrame[f] |= bit;
    }

    public void Clear(int oneBasedSlot)
    {
        if (oneBasedSlot is < 1 or > ISceneRenderQueue.MaxDeformationLatticeSlots)
            throw new ArgumentOutOfRangeException(nameof(oneBasedSlot),
                $"Deformation lattice slot must lie in [1, {ISceneRenderQueue.MaxDeformationLatticeSlots}].");

        if (_cpuLattices is null)
            return;
        var index = oneBasedSlot - 1;
        _cpuLattices[index] = default;
        var bit = 1UL << index;
        for (var f = 0; f < _dirtyMaskByFrame.Length; f++)
            _dirtyMaskByFrame[f] |= bit;
    }

    public bool FlushFrame(int frameSlot, out ulong updatedByteLength)
    {
        updatedByteLength = 0;
        var mask = _dirtyMaskByFrame[frameSlot];
        if (mask == 0UL || _cpuLattices is null)
            return false;

        var dst = Ring.AcquireMappedSpan(frameSlot, ISceneRenderQueue.MaxDeformationLatticeSlots, out var grew);
        if (grew)
        {
            _cpuLattices.AsSpan().CopyTo(dst);
            updatedByteLength = Ring.GetByteLength(frameSlot);
        }
        else
        {
            while (mask != 0UL)
            {
                var index = BitOperations.TrailingZeroCount(mask);
                dst[index] = _cpuLattices[index];
                mask &= mask - 1UL;
            }
        }
        _dirtyMaskByFrame[frameSlot] = 0UL;
        return grew;
    }

    public void Destroy() => Ring.DestroyAll();
}
