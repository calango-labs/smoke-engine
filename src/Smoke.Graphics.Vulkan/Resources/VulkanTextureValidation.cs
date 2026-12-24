using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

/// <summary>Validation and Vulkan format mapping helpers for uploaded PBR textures and material uniforms.</summary>
internal static class VulkanTextureValidation
{
    public static void ValidateBindings(MeshData mesh, ReadOnlySpan<RgbaTextureImage> images, ReadOnlySpan<MeshTexture> textures)
    {
        foreach (var image in images)
        {
            if (image.Width is <= 0 or > 4096 || image.Height is <= 0 or > 4096 || image.MipCount <= 0 ||
                image.LayerCount is <= 0 or > MaxTextureArrayLayers ||
                !Enum.IsDefined(image.PixelFormat) ||
                image.Pixels.Length != image.ExpectedByteSize)
            {
                throw new ArgumentException(
                    $"Preview images must match their pixel format, mip-chain dimensions and layer count within 4096×4096 and {MaxTextureArrayLayers} layers.",
                    nameof(images));
            }
        }
        foreach (var texture in textures)
        {
            if ((uint)texture.ImageIndex >= (uint)images.Length)
                throw new ArgumentException($"Texture references missing image {texture.ImageIndex}.", nameof(textures));
        }
        foreach (var material in mesh.Materials.Span)
        {
            CheckTextureIndex(material.Name, "base-color", material.BaseColorTextureIndex, textures.Length);
            CheckTextureIndex(material.Name, "normal", material.NormalTextureIndex, textures.Length);
            CheckTextureIndex(material.Name, "metallic-roughness", material.MetallicRoughnessTextureIndex, textures.Length);
            CheckTextureIndex(material.Name, "occlusion", material.OcclusionTextureIndex, textures.Length);
            CheckTextureIndex(material.Name, "emissive", material.EmissiveTextureIndex, textures.Length);
            CheckTextureIndex(material.Name, "splat albedo array", material.SplatAlbedoTextureIndex, textures.Length);
            CheckTextureIndex(material.Name, "splat normal array", material.SplatNormalTextureIndex, textures.Length);
            CheckTextureIndex(material.Name, "splat control", material.SplatControlTextureIndex, textures.Length);
            CheckSplatArrays(material, images, textures);
        }

        static void CheckTextureIndex(string materialName, string slot, int? index, int count)
        {
            if (index is int value && (uint)value >= (uint)count)
                throw new ArgumentException($"Material '{materialName}' references missing {slot} texture {value}.", nameof(textures));
        }

        // A terrain splat sets all three textures, its images have the layout the shader samples, and every layer has a tile size.
        static void CheckSplatArrays(in MeshMaterial material, ReadOnlySpan<RgbaTextureImage> images, ReadOnlySpan<MeshTexture> textures)
        {
            var set = (material.SplatAlbedoTextureIndex.HasValue ? 1 : 0) + (material.SplatNormalTextureIndex.HasValue ? 1 : 0) +
                (material.SplatControlTextureIndex.HasValue ? 1 : 0);
            if (set == 0 && !material.TerrainSplat)
                return;
            if (set != 3 || !material.TerrainSplat)
                throw new ArgumentException(
                    $"Material '{material.Name}' must set TerrainSplat and the splat albedo, normal and control textures together.",
                    nameof(textures));
            var albedo = images[textures[material.SplatAlbedoTextureIndex!.Value].ImageIndex];
            var normal = images[textures[material.SplatNormalTextureIndex!.Value].ImageIndex];
            var control = images[textures[material.SplatControlTextureIndex!.Value].ImageIndex];
            if (albedo.LayerCount < 2 || albedo.LayerCount != normal.LayerCount || albedo.LayerCount > MaxSplatLayers ||
                albedo.Width != normal.Width || albedo.Height != normal.Height || control.LayerCount != 1 ||
                control.PixelFormat != TexturePixelFormat.Rgba8 ||
                material.ControlRect.SizeX <= 0f || material.ControlRect.SizeZ <= 0f)
                throw new ArgumentException(
                    $"Material '{material.Name}' needs matching splat albedo and normal arrays of 2 to {MaxSplatLayers} layers, an RGBA8 control map and a non-empty control rectangle.",
                    nameof(textures));
            for (var layer = 0; layer < albedo.LayerCount; layer++)
            {
                var meters = layer < 4 ? material.SplatLayerMetersA[layer] : material.SplatLayerMetersB[layer - 4];
                if (!(meters > 0f) || !float.IsFinite(meters))
                    throw new ArgumentException(
                        $"Material '{material.Name}' needs a positive tile size in SplatLayerMeters for splat layer {layer}.", nameof(textures));
            }
        }
    }

    // Vulkan guarantees at least 256 array layers; terrain layer sets stay far below that and below the shader's table.
    public const int MaxTextureArrayLayers = 64;
    public const int MaxSplatLayers = 8;

    public static ulong AlignUp(ulong value, ulong alignment) =>
        alignment <= 1 ? value : (value + alignment - 1) / alignment * alignment;

    public static Format ToVulkanFormat(TexturePixelFormat pixelFormat, TextureColorSpace colorSpace) =>
        (pixelFormat, colorSpace) switch
        {
            (TexturePixelFormat.Rgba8, TextureColorSpace.Srgb) => Format.R8G8B8A8Srgb,
            (TexturePixelFormat.Rgba8, TextureColorSpace.Linear) => Format.R8G8B8A8Unorm,
            (TexturePixelFormat.Bc1Rgba, TextureColorSpace.Srgb) => Format.BC1RgbaSrgbBlock,
            (TexturePixelFormat.Bc1Rgba, TextureColorSpace.Linear) => Format.BC1RgbaUnormBlock,
            (TexturePixelFormat.Bc3Rgba, TextureColorSpace.Srgb) => Format.BC3SrgbBlock,
            (TexturePixelFormat.Bc3Rgba, TextureColorSpace.Linear) => Format.BC3UnormBlock,
            (TexturePixelFormat.Bc4R, _) => Format.BC4UnormBlock,
            (TexturePixelFormat.Bc5Rg, _) => Format.BC5UnormBlock,
            (TexturePixelFormat.Bc7Rgba, TextureColorSpace.Srgb) => Format.BC7SrgbBlock,
            (TexturePixelFormat.Bc7Rgba, TextureColorSpace.Linear) => Format.BC7UnormBlock,
            _ => throw new NotSupportedException($"Unsupported texture format {pixelFormat} ({colorSpace}).")
        };
}
