using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Text;

namespace Smoke.Graphics.Vulkan;

/// <summary>Capacity and driver estimates for a Vulkan memory heap, in bytes.</summary>
public readonly record struct VulkanMemoryHeapBudget(
    int HeapIndex, bool DeviceLocal, ulong CapacityBytes, ulong BudgetBytes, ulong UsageBytes);

/// <summary>
/// Encapsulates <c>VK_EXT_memory_budget</c> capability probing and heap budget queries.
/// </summary>
internal sealed unsafe class VulkanMemoryBudgetTracker
{
    public const int MaximumMemoryHeaps = 16; // VK_MAX_MEMORY_HEAPS
    private static ReadOnlySpan<byte> ExtensionNameUtf8 => "VK_EXT_memory_budget\0"u8;

    private bool _requested;
    private bool _enabled;

    public static string ExtensionName => Encoding.ASCII.GetString(ExtensionNameUtf8[..^1]);

    public void RequestEnable(Device device)
    {
        if (device.Handle != 0)
            throw new InvalidOperationException("Request Vulkan memory budget diagnostics before the first render.");
        _requested = true;
    }

    public bool ShouldEnableOnDevice(Vk vk, PhysicalDevice physicalDevice) =>
        _requested && SupportsExtension(vk, physicalDevice);

    public void MarkEnabled(bool enabled) => _enabled = enabled;

    public int QueryHeapBudgets(Vk vk, PhysicalDevice physicalDevice, Span<VulkanMemoryHeapBudget> destination)
    {
        if (!_enabled)
            return 0;

        var budget = new PhysicalDeviceMemoryBudgetPropertiesEXT
        {
            SType = StructureType.PhysicalDeviceMemoryBudgetPropertiesExt
        };
        var properties = new PhysicalDeviceMemoryProperties2
        {
            SType = StructureType.PhysicalDeviceMemoryProperties2,
            PNext = &budget
        };
        vk.GetPhysicalDeviceMemoryProperties2(physicalDevice, &properties);
        var heaps = properties.MemoryProperties;
        var count = (int)heaps.MemoryHeapCount;
        if (destination.Length < count)
            throw new ArgumentException("The destination must fit every Vulkan memory heap.", nameof(destination));

        for (var index = 0; index < count; index++)
        {
            var heap = heaps.MemoryHeaps[index];
            destination[index] = new VulkanMemoryHeapBudget(
                index,
                (heap.Flags & MemoryHeapFlags.DeviceLocalBit) != 0,
                heap.Size,
                budget.HeapBudget[index],
                budget.HeapUsage[index]);
        }

        return count;
    }

    /// <summary>
    /// Queries aggregated device-local VRAM budget and usage with zero heap allocations.
    /// Returns <see cref="VramBudgetSnapshot.Unavailable"/> when <c>VK_EXT_memory_budget</c> is not active.
    /// </summary>
    public VramBudgetSnapshot QueryDeviceLocalVramBudget(Vk vk, PhysicalDevice physicalDevice)
    {
        if (!_enabled)
            return VramBudgetSnapshot.Unavailable;

        Span<VulkanMemoryHeapBudget> heaps = stackalloc VulkanMemoryHeapBudget[MaximumMemoryHeaps];
        var count = QueryHeapBudgets(vk, physicalDevice, heaps);
        var totalBudget = 0UL;
        var totalUsage = 0UL;
        var hasDeviceLocal = false;
        for (var i = 0; i < count; i++)
        {
            if (!heaps[i].DeviceLocal)
                continue;
            hasDeviceLocal = true;
            totalBudget += heaps[i].BudgetBytes;
            totalUsage += heaps[i].UsageBytes;
        }

        return hasDeviceLocal
            ? new VramBudgetSnapshot(totalBudget, totalUsage, IsAvailable: true)
            : VramBudgetSnapshot.Unavailable;
    }

    private static bool SupportsExtension(Vk vk, PhysicalDevice physicalDevice)
    {
        if (vk.GetPhysicalDeviceProperties(physicalDevice).ApiVersion < Vk.Version11)
            return false;

        while (true)
        {
            uint count = 0;
            VulkanResult.EnsureSuccess(
                vk.EnumerateDeviceExtensionProperties(physicalDevice, (byte*)null, &count, null),
                "vkEnumerateDeviceExtensionProperties(count)");
            if (count == 0)
                return false;

            var extensions = new ExtensionProperties[count];
            fixed (ExtensionProperties* entries = extensions)
            {
                var result = vk.EnumerateDeviceExtensionProperties(physicalDevice, (byte*)null, &count, entries);
                if (result == Result.Incomplete)
                    continue;

                VulkanResult.EnsureSuccess(result, "vkEnumerateDeviceExtensionProperties");
                var name = ExtensionNameUtf8;
                for (var index = 0; index < count; index++)
                {
                    if (new ReadOnlySpan<byte>(entries[index].ExtensionName, name.Length).SequenceEqual(name))
                        return true;
                }
                return false;
            }
        }
    }
}
