using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Restricts the Vulkan loader to the drivers an application bundle ships with.
/// </summary>
/// <remarks>
/// The Khronos loader searches <c>Contents/Resources/vulkan/icd.d</c> of the main bundle first, but it also
/// adds every system and Homebrew manifest. With Homebrew MoltenVK installed, a bundled loader then opens a
/// second MoltenVK copy, and the Objective-C runtime reports duplicate classes. When the executable lives in
/// <c>Contents/MacOS</c> of a bundle whose <c>Contents/Resources/vulkan/icd.d</c> holds manifests, this sets
/// <c>VK_DRIVER_FILES</c> to those manifests in the native environment before the loader is opened.
/// Precedence: if the user already set <c>VK_DRIVER_FILES</c>, <c>VK_ICD_FILENAMES</c> or
/// <c>VK_ADD_DRIVER_FILES</c>, the environment is left unchanged. <c>VK_LOADER_DRIVERS_SELECT</c> and
/// <c>VK_LOADER_DRIVERS_DISABLE</c> still filter the selected manifests. Runs outside a bundle keep the
/// loader's default search. .NET's <see cref="Environment.SetEnvironmentVariable(string, string)"/> only
/// updates a managed copy on Unix, so the variable is set with libc <c>setenv</c>.
/// </remarks>
internal static unsafe class VulkanBundleDrivers
{
    public const string DriverFilesVariable = "VK_DRIVER_FILES";

    private static readonly string[] UserDriverVariables = [DriverFilesVariable, "VK_ICD_FILENAMES", "VK_ADD_DRIVER_FILES"];

    /// <summary>Selects the bundled manifests when running from a bundle and the user chose no drivers.</summary>
    [SupportedOSPlatform("macos")]
    public static void SelectForBundle(string baseDirectory)
    {
        var manifests = FindBundleManifests(baseDirectory);
        if (manifests.Length == 0)
            return;

        var libc = NativeLibrary.Load("/usr/lib/libSystem.B.dylib");
        try
        {
            var getenv = (delegate* unmanaged<byte*, byte*>)NativeLibrary.GetExport(libc, "getenv");
            var setenv = (delegate* unmanaged<byte*, byte*, int, int>)NativeLibrary.GetExport(libc, "setenv");
            foreach (var variable in UserDriverVariables)
            {
                fixed (byte* name = NullTerminated(variable))
                {
                    if (getenv(name) != null)
                        return;
                }
            }

            fixed (byte* name = NullTerminated(DriverFilesVariable))
            fixed (byte* value = NullTerminated(string.Join(':', manifests)))
            {
                if (setenv(name, value, 0) != 0)
                    throw new InvalidOperationException($"setenv({DriverFilesVariable}) failed with errno {Marshal.GetLastSystemError()}.");
            }
        }
        finally
        {
            NativeLibrary.Free(libc);
        }
    }

    /// <summary>
    /// Returns the absolute driver manifest paths of the bundle that contains <paramref name="baseDirectory"/>,
    /// or an empty array when the directory is not <c>*.app/Contents/MacOS</c> or the bundle has no manifests.
    /// </summary>
    public static string[] FindBundleManifests(string baseDirectory)
    {
        var macOS = new DirectoryInfo(Path.TrimEndingDirectorySeparator(baseDirectory));
        var contents = macOS.Parent;
        var bundle = contents?.Parent;
        if (macOS.Name != "MacOS" || contents?.Name != "Contents" || bundle is null
            || !bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            return [];

        var icd = Path.Combine(contents.FullName, "Resources", "vulkan", "icd.d");
        if (!Directory.Exists(icd))
            return [];

        var manifests = Directory.GetFiles(icd, "*.json");
        // The loader separates VK_DRIVER_FILES entries with ':', so a path containing one cannot be listed.
        if (manifests.Any(path => path.Contains(':')))
            return [];
        Array.Sort(manifests, StringComparer.Ordinal);
        return manifests;
    }

    private static byte[] NullTerminated(string value)
    {
        var bytes = new byte[System.Text.Encoding.UTF8.GetByteCount(value) + 1];
        System.Text.Encoding.UTF8.GetBytes(value, bytes);
        return bytes;
    }
}
