using Silk.NET.Core.Contexts;
using Silk.NET.Vulkan;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>Loads the system Vulkan loader entry points.</summary>
internal sealed class VulkanLoader : INativeContext
{
    private nint _library = Load();

    public static Vk CreateApi()
    {
        var loader = new VulkanLoader();
        try
        {
            return new Vk(loader);
        }
        catch
        {
            loader.Dispose();
            throw;
        }
    }

    public nint GetProcAddress(string name, int? slot = null) =>
        NativeLibrary.GetExport(_library, name);

    public bool TryGetProcAddress(string name, out nint address, int? slot = null) =>
        NativeLibrary.TryGetExport(_library, name, out address);

    public void Dispose()
    {
        if (_library == 0)
            return;
        NativeLibrary.Free(_library);
        _library = 0;
    }

    private static nint Load()
    {
        // Silk.NET's default resolver also searches managed assembly paths that are unavailable in Native AOT.
        if (OperatingSystem.IsWindows())
            return NativeLibrary.Load("vulkan-1.dll", typeof(VulkanLoader).Assembly, DllImportSearchPath.System32);

        // macOS uses the Khronos loader with MoltenVK. A copy next to the application wins over the
        // Homebrew and /usr/local installs, which are outside the default dyld search path. Inside an application
        // bundle that ships its own driver manifests, the loader uses only those.
        if (OperatingSystem.IsMacOS())
            VulkanBundleDrivers.SelectForBundle(AppContext.BaseDirectory);

        string[] candidates = OperatingSystem.IsMacOS()
            ? [Path.Combine(AppContext.BaseDirectory, "libvulkan.1.dylib"), "libvulkan.1.dylib",
                "/opt/homebrew/lib/libvulkan.1.dylib", "/usr/local/lib/libvulkan.1.dylib"]
            : ["libvulkan.so.1", "libvulkan.so"];
        foreach (var candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out var library))
                return library;
        }

        throw new DllNotFoundException(OperatingSystem.IsMacOS()
            ? "The Vulkan loader was not found. Install it with 'brew install vulkan-loader molten-vk'."
            : "The Vulkan loader (libvulkan.so.1) was not found.");
    }
}
