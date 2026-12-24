namespace Smoke.Graphics.Vulkan;

public enum VulkanSurfaceKind { Win32, Metal }

/// <summary>A native presentation target that the Vulkan backend turns into a surface.</summary>
/// <remarks>The platform layer owns the native objects and keeps them alive until the renderer is disposed.</remarks>
public readonly record struct VulkanSurfaceTarget
{
    private VulkanSurfaceTarget(VulkanSurfaceKind kind, nint handle, nint moduleHandle)
    {
        Kind = kind;
        Handle = handle;
        ModuleHandle = moduleHandle;
    }

    public VulkanSurfaceKind Kind { get; }

    /// <summary>The HWND for <see cref="VulkanSurfaceKind.Win32"/> or the <c>CAMetalLayer</c> for <see cref="VulkanSurfaceKind.Metal"/>.</summary>
    public nint Handle { get; }

    /// <summary>The HINSTANCE that owns a Win32 window. Unused by Metal.</summary>
    public nint ModuleHandle { get; }

    public static VulkanSurfaceTarget Win32(nint windowHandle, nint moduleHandle) => new(VulkanSurfaceKind.Win32, windowHandle, moduleHandle);

    public static VulkanSurfaceTarget Metal(nint metalLayer) => new(VulkanSurfaceKind.Metal, metalLayer, 0);
}
