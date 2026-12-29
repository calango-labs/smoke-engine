using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace Smoke.Graphics.Vulkan;

internal struct GpuBuffer
{
    public VkBuffer Handle;
    public DeviceMemory Memory;
    public ulong AllocatedBytes;
    public ulong RequestedBytes;
    public bool Staging;
    public bool ExcludeFromMeshUsage;
    // Set when the buffer is bound into a shared VulkanMemoryBlock (Memory is then the block's, at MemoryOffset).
    public ulong MemoryOffset;
    public VulkanMemoryBlock? Block;
}

internal struct SampledImage
{
    public Image Handle;
    public DeviceMemory Memory;
    public ImageView View;
    public ulong AllocatedBytes;
    public bool ExcludeFromMeshUsage;
    // Set when the image is bound into a shared VulkanMemoryBlock (Memory is then the block's, at MemoryOffset).
    public ulong MemoryOffset;
    public VulkanMemoryBlock? Block;
}

// Matches vertex binding 1 in the instanced viewport pipeline.
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly record struct GpuInstance(Vector3 Position, Quaternion Orientation, Vector3 Scale, Vector4 Tint,
    uint DentXY, uint DentZRadius, uint DentInwardDepth, uint SurfaceDust, uint SurfaceStains)
{
    public static GpuInstance Pack(in ViewportMeshInstance pose, float opacity)
    {
        var dent = pose.Dent;
        uint xy = 0, zRadius = 0, inwardDepth = 0;
        var depth = dent.ClampedDepth;
        if (depth > 0f && dent.Inward.LengthSquared() > 1e-6f)
        {
            var strength = (uint)MathF.Round(depth / MeshDent.MaximumDepth * 255f);
            if (strength > 0u)
            {
                var inward = Vector3.Normalize(dent.Inward);
                xy = PackCoordinate(dent.Center.X) | (PackCoordinate(dent.Center.Y) << 16);
                zRadius = PackCoordinate(dent.Center.Z) | (PackCoordinate(dent.Radius) << 16);
                inwardDepth = PackDirection(inward.X) | (PackDirection(inward.Y) << 8) | (PackDirection(inward.Z) << 16) |
                    (strength << 24);
            }
        }
        if (inwardDepth == 0u && pose.FlipbookFrame != 0u)
            xy = pose.FlipbookFrame;
        var surfaceDust = (pose.SurfaceDust & 0x00FFFFFFu) | ((uint)pose.DeformationLatticeSlot << 24);
        return new(pose.Position, pose.Orientation, pose.Scale, new Vector4(pose.Tint, opacity),
            xy, zRadius, inwardDepth, surfaceDust, pose.SurfaceStains);
    }

    private static uint PackCoordinate(float value) =>
        unchecked((ushort)(short)MathF.Round(Math.Clamp(value * 256f, short.MinValue, short.MaxValue)));
    private static uint PackDirection(float value) => (uint)MathF.Round((Math.Clamp(value, -1f, 1f) + 1f) * 127.5f);
}

/// <summary>
/// Internal host contract exposed by <see cref="VulkanViewportRenderer"/> to self-contained render passes
/// so passes can allocate GPU resources and record commands with zero per-frame delegate allocations.
/// </summary>
internal interface IVulkanPassHost
{
    Vk Vk { get; }
    PhysicalDevice PhysicalDevice { get; }
    Device Device { get; }
    Queue GraphicsQueue { get; }
    CommandPool CommandPool { get; }
    PipelineCache PipelineCache { get; }
    PipelineLayout ScenePipelineLayout { get; }
    /// <summary>Size of the swapchain images: the final composite, overlays and UI.</summary>
    Extent2D Extent { get; }

    /// <summary>Size the scene is rendered at (depth, HDR, MSAA, TAA, SSAO, bloom); <see cref="Extent"/> scaled by the active render scale.</summary>
    Extent2D RenderExtent { get; }

    /// <summary>Allocated backing extent for scene and post-process targets so dynamic render scale changes avoid swapchain recreation.</summary>
    Extent2D MaxRenderExtent { get; }
    Format SurfaceFormat { get; }
    int FrameIndex { get; }
    CommandBuffer CommandBuffer { get; }

    bool HasMemoryType(MemoryPropertyFlags properties);
    uint FindMemoryType(uint typeFilter, MemoryPropertyFlags properties);
    void CreateBuffer(ulong size, BufferUsageFlags usage, MemoryPropertyFlags properties, ref GpuBuffer buffer);
    void DestroyBuffer(in GpuBuffer buffer);
    void WriteHostBuffer(DeviceMemory memory, ReadOnlySpan<byte> data);
    void DestroySampledImage(in SampledImage image);
    ShaderModule CreateShaderModule(string resourceName);
    void WaitAllInFlightFences(string operation);
    bool IsFrameSlotCompleted(int frameSlot);
    bool WaitForFrameSlot(int frameSlot, ulong timeoutNanoseconds, string operation);
}
