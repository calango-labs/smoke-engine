using Smoke.Graphics.Abstractions;
using Smoke.Graphics.Vulkan;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class RendererStartupTests
{
    [Fact]
    public void PipelineCacheFilesAreSeparatePerApplication()
    {
        var identity = new VulkanPipelineCacheIdentity { VendorId = 0x1002, DeviceId = 0x1638 };
        var first = VulkanPipelineCacheStore.GetCacheFilePath("cache", "First", in identity);
        var second = VulkanPipelineCacheStore.GetCacheFilePath("cache", "Second", in identity);

        Assert.NotEqual(first, second);
        Assert.Equal("cache", Path.GetDirectoryName(first));
        Assert.Equal("cache", Path.GetDirectoryName(VulkanPipelineCacheStore.GetCacheFilePath("cache", "a/b", in identity)));
    }

    [Fact]
    public void BrdfTableMatchesTheScalarIntegral()
    {
        const int resolution = 32;
        var table = new Half[resolution * resolution * 2];
        BrdfLutBuilder.GenerateR16G16Sfloat(table, resolution);

        for (var y = 0; y < resolution; y++)
        {
            for (var x = 0; x < resolution; x++)
            {
                var (scale, bias) = IntegrateReference((x + 0.5f) / resolution, MathF.Max((y + 0.5f) / resolution, 0.02f));
                var offset = (y * resolution + x) * 2;
                Assert.Equal(scale, (float)table[offset], 0.001f);
                Assert.Equal(bias, (float)table[offset + 1], 0.001f);
            }
        }
    }

    [Fact]
    public void MemoryBlocksStartSmallAndGrowToTheLimit()
    {
        const ulong mebibyte = 1024 * 1024;
        const ulong limit = 32 * mebibyte;

        Assert.Equal(VulkanMemoryBlockPool.MinBlockSize, VulkanMemoryBlockPool.NextBlockSize(0, 256, limit));
        // A request larger than the minimum always fits in the block created for it.
        Assert.Equal(4 * mebibyte, VulkanMemoryBlockPool.NextBlockSize(mebibyte, 3 * mebibyte, limit));

        ulong reserved = 0;
        var blocks = 0;
        while (VulkanMemoryBlockPool.NextBlockSize(reserved, 256, limit) < limit)
        {
            reserved += VulkanMemoryBlockPool.NextBlockSize(reserved, 256, limit);
            blocks++;
        }

        // Large scenes pay for a few extra allocations, and blocks never pass the limit.
        Assert.InRange(blocks, 1, 6);
        Assert.Equal(limit, VulkanMemoryBlockPool.NextBlockSize(40 * limit, 256, limit));
    }

    // Split-sum GGX with 64 Hammersley samples, one sample at a time.
    private static (float Scale, float Bias) IntegrateReference(float nDotV, float roughness)
    {
        const int samples = 64;
        var view = new Vector3(MathF.Sqrt(1f - nDotV * nDotV), 0f, nDotV);
        var alpha = roughness * roughness;
        var k = alpha * 0.5f;
        float a = 0f, b = 0f;
        for (uint i = 0; i < samples; i++)
        {
            var phi = MathF.Tau * i / samples;
            var u = 0f;
            for (var bit = 0; bit < 32; bit++)
                u += (i >> bit & 1) * MathF.Pow(2f, -bit - 1);
            var cosTheta = MathF.Sqrt((1f - u) / (1f + (alpha * alpha - 1f) * u));
            var sinTheta = MathF.Sqrt(MathF.Max(1f - cosTheta * cosTheta, 0f));
            var half = new Vector3(MathF.Cos(phi) * sinTheta, MathF.Sin(phi) * sinTheta, cosTheta);
            var vDotH = Vector3.Dot(view, half);
            var nDotL = 2f * vDotH * half.Z - view.Z;
            if (nDotL <= 0f)
                continue;
            vDotH = MathF.Max(vDotH, 0f);
            var visibility = nDotV / (nDotV * (1f - k) + k) * (nDotL / (nDotL * (1f - k) + k)) *
                vDotH / MathF.Max(half.Z * nDotV, 1e-5f);
            var fresnel = MathF.Pow(1f - vDotH, 5f);
            a += (1f - fresnel) * visibility;
            b += fresnel * visibility;
        }
        return (Math.Clamp(a / samples, 0f, 1f), Math.Clamp(b / samples, 0f, 1f));
    }
}
