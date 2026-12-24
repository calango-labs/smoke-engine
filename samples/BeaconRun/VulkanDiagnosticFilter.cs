using System;

namespace Smoke.Runtime.Validation;

/// <summary>Shared by Native AOT pixel probes, the scripted host and the Win32 validation script.</summary>
public static class VulkanDiagnosticFilter
{
    public static bool HasFailure(string output)
    {
        foreach (var line in output.AsSpan().EnumerateLines())
        {
            if (line.StartsWith("Vulkan validation layer unavailable", StringComparison.Ordinal) ||
                line.Contains("VUID-", StringComparison.Ordinal) ||
                line.Contains("Validation Error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Validation Warning", StringComparison.OrdinalIgnoreCase))
                return true;

            if (line.StartsWith("Vulkan ERROR: loader_get_json: Failed to open JSON file ", StringComparison.Ordinal) &&
                (line.EndsWith(@"\EOSOverlayVkLayer-Win32.json", StringComparison.OrdinalIgnoreCase) ||
                 line.EndsWith(@"\EOSOverlayVkLayer-Win64.json", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (line.StartsWith("Vulkan WARNING: Layer VK_LAYER_AMD_switchable_graphics uses API version ", StringComparison.Ordinal) &&
                line.Contains("older than the application specified API version", StringComparison.Ordinal))
                continue;
            if (line.Contains("Vulkan ERROR:", StringComparison.Ordinal) ||
                line.Contains("Vulkan WARNING:", StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
