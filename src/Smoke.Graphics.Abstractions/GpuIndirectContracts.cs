using System.Runtime.InteropServices;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Matches Vulkan's native <c>VkDrawIndexedIndirectCommand</c> 20-byte struct layout for GPU-driven rendering.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct DrawIndexedIndirectCommand
{
    public uint IndexCount;
    public uint InstanceCount;
    public uint FirstIndex;
    public int VertexOffset;
    public uint FirstInstance;
}

/// <summary>
/// Helpers for sizing a hierarchical max-Z (Hi-Z) mip chain covering any active viewport extent.
/// </summary>
public static class HiZPyramidLayout
{
    public const int MaxMips = 12;

    public static void ComputeBaseDimensions(uint renderWidth, uint renderHeight, out uint baseWidth, out uint baseHeight, out int mipCount)
    {
        ArgumentOutOfRangeException.ThrowIfZero(renderWidth);
        ArgumentOutOfRangeException.ThrowIfZero(renderHeight);

        baseWidth = Math.Max(1u, renderWidth);
        baseHeight = Math.Max(1u, renderHeight);

        var levels = 1;
        var w = baseWidth;
        var h = baseHeight;
        while ((w > 1u || h > 1u) && levels < MaxMips)
        {
            w = Math.Max(1u, w >> 1);
            h = Math.Max(1u, h >> 1);
            levels++;
        }
        mipCount = levels;
    }

    public static void GetMipDimensions(uint baseWidth, uint baseHeight, int mipLevel, out uint mipWidth, out uint mipHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(mipLevel);
        mipWidth = Math.Max(1u, baseWidth >> mipLevel);
        mipHeight = Math.Max(1u, baseHeight >> mipLevel);
    }
}
