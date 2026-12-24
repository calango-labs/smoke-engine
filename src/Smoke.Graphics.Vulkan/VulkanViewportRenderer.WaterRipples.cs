using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed partial class VulkanViewportRenderer
{
    // Header of the buffer: window origin, cell size and 1 when the map is set, as four floats before the cells.
    private const int WaterRippleHeader = 4;
    private const int WaterRippleBufferCount = WaterRippleHeader + WaterRippleLayout.CellCount;

    private readonly uint[] _waterRipples = new uint[WaterRippleLayout.CellCount];
    private readonly int[] _waterRippleSlotVersions = new int[MaxFramesInFlight];
    private int _waterRippleVersion;
    private bool _hasWaterRipples;
    private Vector2 _waterRippleOrigin;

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
        cells.CopyTo(_waterRipples);
        _waterRippleOrigin = origin;
        _hasWaterRipples = true;
        _waterRippleVersion++;
    }

    private void CreateWaterRippleBuffers()
    {
        // The descriptor sets point at every slot from the start, so each slot exists before they are written.
        for (var slot = 0; slot < MaxFramesInFlight; slot++)
        {
            _waterRippleRing.AcquireMappedSpan(slot, WaterRippleBufferCount, out _).Clear();
            _waterRippleSlotVersions[slot] = _waterRippleVersion;
        }
    }

    /// <summary>Copies the map into this frame's slot when it changed.</summary>
    private void WriteWaterRipples()
    {
        var slot = _frameIndex;
        if (_waterRippleSlotVersions[slot] == _waterRippleVersion)
            return;
        var buffer = _waterRippleRing.AcquireMappedSpan(slot, WaterRippleBufferCount, out _);
        buffer[0] = BitConverter.SingleToUInt32Bits(_waterRippleOrigin.X);
        buffer[1] = BitConverter.SingleToUInt32Bits(_waterRippleOrigin.Y);
        buffer[2] = BitConverter.SingleToUInt32Bits(WaterRippleLayout.CellSize);
        buffer[3] = BitConverter.SingleToUInt32Bits(_hasWaterRipples ? 1f : 0f);
        if (_hasWaterRipples)
            _waterRipples.AsSpan().CopyTo(buffer[WaterRippleHeader..]);
        _waterRippleSlotVersions[slot] = _waterRippleVersion;
    }
}
