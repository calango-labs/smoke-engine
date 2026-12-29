using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Caches Vulkan <see cref="Sampler"/> instances by portable <see cref="MeshSampler"/> descriptor
/// and owns their destruction on device teardown.
/// </summary>
internal sealed unsafe class VulkanSamplerCache(IVulkanPassHost host)
{
    private readonly record struct SamplerKey(MeshSampler Sampler, int MinLodQuarter);

    private readonly Dictionary<SamplerKey, Sampler> _cache = [];

    public bool AnisotropyEnabled { get; set; }
    public float MaxAnisotropy { get; set; } = 1f;

    public Sampler GetOrCreate(MeshSampler sampler, float minLod = 0f)
    {
        var clampedMinLod = Math.Clamp(minLod, 0f, 16f);
        var minLodQuarter = (int)MathF.Round(clampedMinLod * 4f);
        var key = new SamplerKey(sampler, minLodQuarter);
        if (_cache.TryGetValue(key, out var cached))
            return cached;

        var samplerInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = ToVulkan(sampler.MagFilter),
            MinFilter = ToVulkan(sampler.MinFilter),
            MipmapMode = sampler.MinFilter == TextureFilter.Linear ? SamplerMipmapMode.Linear : SamplerMipmapMode.Nearest,
            AddressModeU = ToVulkan(sampler.WrapU),
            AddressModeV = ToVulkan(sampler.WrapV),
            AddressModeW = SamplerAddressMode.Repeat,
            AnisotropyEnable = AnisotropyEnabled && sampler.MinFilter == TextureFilter.Linear,
            MaxAnisotropy = AnisotropyEnabled ? MathF.Min(8f, MaxAnisotropy) : 1f,
            MinLod = minLodQuarter * 0.25f,
            MaxLod = 16f
        };
        VulkanResult.EnsureSuccess(
            host.Vk.CreateSampler(host.Device, &samplerInfo, null, out var created),
            "vkCreateSampler(cached)");
        _cache.Add(key, created);
        return created;
    }

    public void DestroyAll()
    {
        var vk = host.Vk;
        var device = host.Device;
        foreach (var sampler in _cache.Values)
        {
            if (sampler.Handle != 0)
                vk.DestroySampler(device, sampler, null);
        }
        _cache.Clear();
    }

    private static Filter ToVulkan(TextureFilter filter) => filter switch
    {
        TextureFilter.Linear => Filter.Linear,
        TextureFilter.Nearest => Filter.Nearest,
        _ => throw new ArgumentOutOfRangeException(nameof(filter))
    };

    private static SamplerAddressMode ToVulkan(TextureAddressMode mode) => mode switch
    {
        TextureAddressMode.Repeat => SamplerAddressMode.Repeat,
        TextureAddressMode.ClampToEdge => SamplerAddressMode.ClampToEdge,
        TextureAddressMode.MirroredRepeat => SamplerAddressMode.MirroredRepeat,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}
