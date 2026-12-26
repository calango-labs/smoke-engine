using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed partial class VulkanViewportRenderer
{
    // Header of the buffer: window origin, cell size and 1 when the map is set, as four floats before the cells.
    private const int WaterRippleHeader = 4;
    private const int WaterRippleBufferCount = WaterRippleHeader + WaterRippleLayout.CellCount;

    private uint[]? _waterRipples;
    private readonly int[] _waterRippleSlotVersions = new int[MaxFramesInFlight];
    private int _waterRippleVersion;
    private bool _hasWaterRipples;
    private Vector2 _waterRippleOrigin;

    internal bool HasWaterRippleAllocation => _waterRipples is not null;

    /// <inheritdoc />
    public void SetWaterRipples(ReadOnlySpan<uint> cells, Vector2 origin)
    {
        if (cells.IsEmpty)
        {
            if (_hasWaterRipples)
                _waterRippleVersion++;
            _hasWaterRipples = false;
            return;
        }
        ArgumentOutOfRangeException.ThrowIfNotEqual(cells.Length, WaterRippleLayout.CellCount, nameof(cells));
        _waterRipples ??= new uint[WaterRippleLayout.CellCount];
        cells.CopyTo(_waterRipples);
        _waterRippleOrigin = origin;
        _hasWaterRipples = true;
        _waterRippleVersion++;
    }

    private void CreateWaterRippleBuffers()
    {
        // Bind a 16-byte header placeholder until a game supplies ripples.
        for (var slot = 0; slot < MaxFramesInFlight; slot++)
        {
            _waterRippleRing.AcquireMappedSpan(slot, WaterRippleHeader, out _).Clear();
            _waterRippleSlotVersions[slot] = _hasWaterRipples ? _waterRippleVersion - 1 : _waterRippleVersion;
        }
    }

    /// <summary>Copies the map into this frame's slot when it changed, growing the slot lazily on first use.</summary>
    private void WriteWaterRipples()
    {
        var slot = _frameIndex;
        if (_waterRippleSlotVersions[slot] == _waterRippleVersion)
            return;
        if (_hasWaterRipples && _waterRipples is { } ripples)
        {
            var buffer = _waterRippleRing.AcquireMappedSpan(slot, WaterRippleBufferCount, out var grew);
            if (grew)
                _shadowDescriptors.UpdateStorageBuffer(slot, 14, _waterRippleRing.GetBuffer(slot).Handle, _waterRippleRing.GetByteLength(slot));
            buffer[0] = BitConverter.SingleToUInt32Bits(_waterRippleOrigin.X);
            buffer[1] = BitConverter.SingleToUInt32Bits(_waterRippleOrigin.Y);
            buffer[2] = BitConverter.SingleToUInt32Bits(WaterRippleLayout.CellSize);
            buffer[3] = BitConverter.SingleToUInt32Bits(1f);
            ripples.AsSpan().CopyTo(buffer[WaterRippleHeader..]);
        }
        else
        {
            var buffer = _waterRippleRing.AcquireMappedSpan(slot, WaterRippleHeader, out _);
            buffer[0] = BitConverter.SingleToUInt32Bits(_waterRippleOrigin.X);
            buffer[1] = BitConverter.SingleToUInt32Bits(_waterRippleOrigin.Y);
            buffer[2] = BitConverter.SingleToUInt32Bits(WaterRippleLayout.CellSize);
            buffer[3] = 0u;
        }
        _waterRippleSlotVersions[slot] = _waterRippleVersion;
    }
}
