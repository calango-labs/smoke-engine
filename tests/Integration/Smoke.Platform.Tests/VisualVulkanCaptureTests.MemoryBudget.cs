using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using Smoke.Platform.Windows;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class VisualVulkanCaptureTests
{
    [Fact]
    public void MemoryBudgetQueriesReportHeapsAndRecoverAcrossLoadCycles()
    {
        EnsureVulkanOrSkipOrFail();
        if (!OperatingSystem.IsWindows())
            return;

        using var window = new WindowsApplicationWindow("Smoke Memory Budget Probe", 640, 360, resizable: false);
        using var renderer = new VulkanViewportRenderer(
            VulkanSurfaceTarget.Win32(window.Handle, window.ModuleHandle),
            validation: Environment.GetEnvironmentVariable("SMOKE_VULKAN_VALIDATION") == "1");
        var diagnostics = (IViewportRendererDiagnostics)renderer;
        diagnostics.EnableMemoryBudgetDiagnostics();

        for (var i = 0; i < 3; i++)
            renderer.RenderFrame(640, 360);

        Span<ViewportMemoryHeapBudget> baselineHeaps = stackalloc ViewportMemoryHeapBudget[diagnostics.MaximumMemoryHeaps];
        var heapCount = diagnostics.QueryMemoryHeapBudgets(baselineHeaps);
        if (heapCount == 0)
            return; // Adapter does not expose VK_EXT_memory_budget.

        var baselineSnapshot = diagnostics.GetMemorySnapshot();
        Assert.True(heapCount > 0);
        for (var i = 0; i < heapCount; i++)
        {
            Assert.Equal(i, baselineHeaps[i].HeapIndex);
            Assert.True(baselineHeaps[i].CapacityBytes > 0);
        }

        // Build a synthetic textured mesh batch (~21 MiB with mips per batch) and run 2 load/retire cycles.
        var quad = ParticleSystem.CreateBillboardQuadMesh();
        var material = quad.Materials.Span[0] with { BaseColorTextureIndex = 0 };
        var mesh = new MeshData("budget-probe", quad.Vertices.ToArray(), quad.Indices.ToArray(), quad.Primitives.ToArray(), [material]);
        var pixels = new byte[1024 * 1024 * 4];
        Array.Fill(pixels, (byte)128);
        var image = new RgbaTextureImage(1024, 1024, pixels, TextureColorSpace.Srgb);
        var texture = new MeshTexture(0, default);
        var pose = new ViewportMeshInstance(Vector3.Zero, Quaternion.Identity, Vector3.One);

        Span<ViewportMemoryHeapBudget> duringHeaps = stackalloc ViewportMemoryHeapBudget[diagnostics.MaximumMemoryHeaps];
        Span<ViewportMemoryHeapBudget> afterHeaps = stackalloc ViewportMemoryHeapBudget[diagnostics.MaximumMemoryHeaps];

        for (var cycle = 0; cycle < 2; cycle++)
        {
            var h0 = renderer.AddMeshBatch(mesh, [pose], new[] { image }, new[] { texture });
            var h1 = renderer.AddMeshBatch(mesh, [pose], new[] { image }, new[] { texture });
            for (var f = 0; f < 3; f++)
                renderer.RenderFrame(640, 360);

            var duringSnap = diagnostics.GetMemorySnapshot();
            Assert.True(duringSnap.RetainedDeviceLocalBytes > baselineSnapshot.RetainedDeviceLocalBytes);
            Assert.Equal(heapCount, diagnostics.QueryMemoryHeapBudgets(duringHeaps));

            renderer.RemoveMeshBatch(h0);
            renderer.RemoveMeshBatch(h1);
            for (var f = 0; f < 6; f++)
                renderer.RenderFrame(640, 360);
            diagnostics.TrimTransientMemory();
            for (var f = 0; f < 2; f++)
                renderer.RenderFrame(640, 360);

            var afterSnap = diagnostics.GetMemorySnapshot();
            Assert.Equal(baselineSnapshot.RetainedDeviceLocalBytes, afterSnap.RetainedDeviceLocalBytes);
            Assert.Equal(heapCount, diagnostics.QueryMemoryHeapBudgets(afterHeaps));
            for (var i = 0; i < heapCount; i++)
            {
                if (afterHeaps[i].DeviceLocal)
                {
                    // Allow minor driver alignment/allocator slack, but verify no cumulative leak across cycles.
                    Assert.True(afterHeaps[i].UsageBytes <= baselineHeaps[i].UsageBytes + 32UL * 1024UL * 1024UL,
                        $"Cycle {cycle} heap {i} did not recover: baseline={baselineHeaps[i].UsageBytes}, after={afterHeaps[i].UsageBytes}.");
                }
            }
        }
    }
}
