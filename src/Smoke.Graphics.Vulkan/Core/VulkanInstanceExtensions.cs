using Silk.NET.Vulkan;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>Instance extension and flag selection shared by the renderer and the device probe.</summary>
internal static unsafe class VulkanInstanceExtensions
{
    public const string PortabilityEnumeration = "VK_KHR_portability_enumeration";
    public const string PortabilitySubset = "VK_KHR_portability_subset";

    public static bool IsAvailable(Vk vk, string name)
    {
        uint count = 0;
        if (vk.EnumerateInstanceExtensionProperties((byte*)null, &count, null) != Result.Success || count == 0)
            return false;
        var properties = new ExtensionProperties[count];
        fixed (ExtensionProperties* pointer = properties)
        {
            if (vk.EnumerateInstanceExtensionProperties((byte*)null, &count, pointer) != Result.Success)
                return false;
            for (var index = 0; index < count; index++)
            {
                if (string.Equals(Marshal.PtrToStringUTF8((nint)pointer[index].ExtensionName), name, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    public static bool IsDeviceExtensionAvailable(Vk vk, PhysicalDevice device, string name)
    {
        uint count = 0;
        if (vk.EnumerateDeviceExtensionProperties(device, (byte*)null, &count, null) != Result.Success || count == 0)
            return false;
        var properties = new ExtensionProperties[count];
        fixed (ExtensionProperties* pointer = properties)
        {
            if (vk.EnumerateDeviceExtensionProperties(device, (byte*)null, &count, pointer) != Result.Success)
                return false;
            for (var index = 0; index < count; index++)
            {
                if (string.Equals(Marshal.PtrToStringUTF8((nint)pointer[index].ExtensionName), name, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Adds portability enumeration when the loader offers it, so non-conformant implementations such as
    /// MoltenVK are listed. Returns the instance flags that must accompany the extension.
    /// </summary>
    public static InstanceCreateFlags AddPortability(Vk vk, List<string> extensions)
    {
        if (!IsAvailable(vk, PortabilityEnumeration))
            return 0;
        extensions.Add(PortabilityEnumeration);
        return InstanceCreateFlags.EnumeratePortabilityBitKhr;
    }
}

/// <summary>Owns null-terminated UTF-8 copies of extension or layer names for one Vulkan call.</summary>
internal sealed unsafe class Utf8NameList : IDisposable
{
    private readonly nint[] _names;
    private readonly nint _array;

    public Utf8NameList(IReadOnlyList<string> names)
    {
        _names = new nint[names.Count];
        for (var index = 0; index < names.Count; index++)
            _names[index] = Marshal.StringToCoTaskMemUTF8(names[index]);
        _array = Marshal.AllocCoTaskMem(Math.Max(1, names.Count) * sizeof(nint));
        for (var index = 0; index < names.Count; index++)
            ((nint*)_array)[index] = _names[index];
    }

    public uint Count => (uint)_names.Length;
    public byte** Pointer => _names.Length == 0 ? null : (byte**)_array;

    public void Dispose()
    {
        foreach (var name in _names)
            Marshal.FreeCoTaskMem(name);
        Marshal.FreeCoTaskMem(_array);
    }
}
