using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Platform.Sdl;
using Smoke.Platform.Windows;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class P0RegressionTests
{
    [Fact]
    public void Win32MapKeyEventUsesPhysicalScanCodesWithVirtualKeyFallback()
    {
        // AZERTY reports 'Z','Q','S','D' as virtual keys for physical WASD scan codes 0x11, 0x1E, 0x1F, 0x20.
        Assert.Equal('W', WindowsNativeWindow.MapKeyEvent('Z', MakeKeyLParam(0x11)));
        Assert.Equal('A', WindowsNativeWindow.MapKeyEvent('Q', MakeKeyLParam(0x1E)));
        Assert.Equal('S', WindowsNativeWindow.MapKeyEvent('S', MakeKeyLParam(0x1F)));
        Assert.Equal('D', WindowsNativeWindow.MapKeyEvent('D', MakeKeyLParam(0x20)));

        // Extended scan codes distinguish right modifiers and navigation arrows.
        Assert.Equal(0xA3, WindowsNativeWindow.MapKeyEvent(0x11, MakeKeyLParam(0x1D, extended: true)));
        Assert.Equal(0xA2, WindowsNativeWindow.MapKeyEvent(0x11, MakeKeyLParam(0x1D, extended: false)));
        Assert.Equal(0xA5, WindowsNativeWindow.MapKeyEvent(0x12, MakeKeyLParam(0x38, extended: true)));
        Assert.Equal(0x26, WindowsNativeWindow.MapKeyEvent(0x26, MakeKeyLParam(0x48, extended: true)));
        Assert.Equal(0x6F, WindowsNativeWindow.MapKeyEvent(0x6F, MakeKeyLParam(0x35, extended: true)));

        // Synthetic key messages with scanCode == 0 fall back to virtual key normalization.
        Assert.Equal('W', WindowsNativeWindow.MapKeyEvent('W', 0));
        Assert.Equal(0xA3, WindowsNativeWindow.MapKeyEvent(0x11, (nint)(1L << 24)));
    }

    [Fact]
    public void SdlRumbleDurationHoldsUntilStopped()
    {
        Assert.Equal(0u, SdlGamepad.ComputeRumbleDurationMs(0, 0));
        Assert.True(SdlGamepad.ComputeRumbleDurationMs(1000, 0) >= 60_000u);
        Assert.True(SdlGamepad.ComputeRumbleDurationMs(0, ushort.MaxValue) >= 60_000u);
    }

    [Fact]
    public void ShaderHotReloadDefaultDirectoryPointsToExistingShadersFolder()
    {
        using var renderer = new VulkanViewportRenderer(0, 0, validation: false);
        var hotReload = (IViewportShaderHotReload)renderer;
        var directory = hotReload.DefaultShaderDirectory;
        Assert.NotNull(directory);
        Assert.True(Directory.Exists(directory), $"Expected shader directory to exist: {directory}");
        Assert.EndsWith(Path.Combine("src", "Smoke.Graphics.Vulkan", "Shaders"), directory);
    }

    private static nint MakeKeyLParam(int scanCode, bool extended = false) =>
        (nint)(((long)scanCode << 16) | (extended ? 1L << 24 : 0L));
}
