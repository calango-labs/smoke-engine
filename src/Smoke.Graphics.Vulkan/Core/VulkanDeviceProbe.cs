using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>Enumerates physical devices through a real Vulkan instance.</summary>
public sealed unsafe class VulkanDeviceProbe : IGraphicsDeviceProbe
{
    public IReadOnlyList<GraphicsDeviceInfo> EnumerateDevices()
    {
        var vk = VulkanLoader.CreateApi();
        Instance instance = default;
        try
        {
            List<string> extensionNames = [];
            var flags = VulkanInstanceExtensions.AddPortability(vk, extensionNames);
            using var extensions = new Utf8NameList(extensionNames);
            // Request the same version as the renderer. Device properties report each device's own version.
            var requested = VulkanApiVersion.SelectInstanceVersion(VulkanApiVersion.GetLoaderVersion(vk));
            var appInfo = new ApplicationInfo { SType = StructureType.ApplicationInfo, ApiVersion = VulkanApiVersion.Pack(requested) };
            var createInfo = new InstanceCreateInfo
            {
                SType = StructureType.InstanceCreateInfo,
                Flags = flags,
                PApplicationInfo = &appInfo,
                EnabledExtensionCount = extensions.Count,
                PpEnabledExtensionNames = extensions.Pointer
            };

            var result = vk.CreateInstance(&createInfo, null, out instance);
            if (result != Result.Success)
                throw new InvalidOperationException($"vkCreateInstance failed: {result}.");

            uint count = 0;
            result = vk.EnumeratePhysicalDevices(instance, &count, null);
            if (result != Result.Success)
                throw new InvalidOperationException($"vkEnumeratePhysicalDevices failed: {result}.");

            if (count == 0)
                return Array.Empty<GraphicsDeviceInfo>();

            var devices = new PhysicalDevice[count];
            fixed (PhysicalDevice* devicePointer = devices)
            {
                result = vk.EnumeratePhysicalDevices(instance, &count, devicePointer);
                if (result != Result.Success)
                    throw new InvalidOperationException($"vkEnumeratePhysicalDevices failed: {result}.");
            }

            var output = new GraphicsDeviceInfo[count];
            for (var index = 0; index < count; index++)
            {
                var properties = vk.GetPhysicalDeviceProperties(devices[index]);
                byte* namePointer = properties.DeviceName;
                var name = Marshal.PtrToStringUTF8((nint)namePointer) ?? "Unknown Vulkan device";
                var apiMajor = (properties.ApiVersion >> 22) & 0x7f;
                var apiMinor = (properties.ApiVersion >> 12) & 0x3ff;
                var apiPatch = properties.ApiVersion & 0xfff;

                output[index] = new GraphicsDeviceInfo(
                    name,
                    $"{apiMajor}.{apiMinor}.{apiPatch}",
                    properties.DeviceType == PhysicalDeviceType.DiscreteGpu);
            }

            return output;
        }
        finally
        {
            if (instance.Handle != 0)
                vk.DestroyInstance(instance, null);
            vk.Dispose();
        }
    }
}
