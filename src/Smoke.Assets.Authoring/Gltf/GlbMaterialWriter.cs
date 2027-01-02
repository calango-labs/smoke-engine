using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Text.Json;

namespace Smoke.Assets.Gltf;

/// <summary>Writes the glTF materials that <see cref="GlbMeshImporter"/> reads back, including the engine fields kept in <c>extras</c>.</summary>
internal static class GlbMaterialWriter
{
    public static void WriteExtensionsUsed(Utf8JsonWriter writer, ReadOnlySpan<MeshMaterial> materials)
    {
        var usesUnlit = false;
        var usesEmissiveStrength = false;
        var usesAnisotropy = false;
        foreach (var material in materials)
        {
            if (material.ShaderPreset == MaterialShaderPreset.UnlitEmissive)
                usesUnlit = true;
            if (MathF.Max(material.EmissiveRed, MathF.Max(material.EmissiveGreen, material.EmissiveBlue)) > 1f)
                usesEmissiveStrength = true;
            if (material.AnisotropyStrength != 0f)
                usesAnisotropy = true;
        }
        if (usesUnlit || usesEmissiveStrength || usesAnisotropy)
        {
            writer.WriteStartArray("extensionsUsed");
            if (usesUnlit)
                writer.WriteStringValue("KHR_materials_unlit");
            if (usesEmissiveStrength)
                writer.WriteStringValue("KHR_materials_emissive_strength");
            if (usesAnisotropy)
                writer.WriteStringValue("KHR_materials_anisotropy");
            writer.WriteEndArray();
        }
    }

    public static void WriteMaterials(Utf8JsonWriter writer, ReadOnlySpan<MeshMaterial> materials, int textureCount)
    {
        writer.WriteStartArray("materials");
        for (var m = 0; m < materials.Length; m++)
        {
            var mat = materials[m];
            writer.WriteStartObject();
            writer.WriteString("name", string.IsNullOrWhiteSpace(mat.Name) ? $"Material_{m}" : mat.Name);

            writer.WriteStartObject("pbrMetallicRoughness");
            writer.WriteStartArray("baseColorFactor");
            writer.WriteNumberValue(mat.Red);
            writer.WriteNumberValue(mat.Green);
            writer.WriteNumberValue(mat.Blue);
            writer.WriteNumberValue(mat.Alpha);
            writer.WriteEndArray();
            writer.WriteNumber("metallicFactor", mat.Metallic);
            writer.WriteNumber("roughnessFactor", mat.Roughness);

            if (mat.BaseColorTextureIndex is { } baseTex && baseTex < textureCount)
            {
                writer.WriteStartObject("baseColorTexture");
                writer.WriteNumber("index", baseTex);
                writer.WriteEndObject();
            }

            if (mat.MetallicRoughnessTextureIndex is { } mrTex && mrTex < textureCount)
            {
                writer.WriteStartObject("metallicRoughnessTexture");
                writer.WriteNumber("index", mrTex);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();

            var hasSubsurface = mat.SubsurfaceStrength > 0f || mat.SubsurfaceColor != Vector3.One || mat.SubsurfaceWrap != SubsurfaceProfile.DefaultWrap;
            if (mat.ShaderPreset is MaterialShaderPreset.Water or MaterialShaderPreset.FoliageWind or MaterialShaderPreset.UnlitEmissive ||
                mat.BreaksUpTiling || mat.FoliageCard || mat.FoliageColors.HasValue || hasSubsurface)
            {
                writer.WriteStartObject("extras");
                if (mat.ShaderPreset == MaterialShaderPreset.Water)
                    writer.WriteString("smokeShader", "water");
                if (mat.ShaderPreset == MaterialShaderPreset.FoliageWind)
                    writer.WriteString("smokeShader", "foliageWind");
                if (mat.ShaderPreset == MaterialShaderPreset.UnlitEmissive)
                    writer.WriteString("smokeShader", "unlit");
                if (mat.FoliageCard)
                    writer.WriteBoolean("smokeFoliageCard", true);
                if (mat.FoliageColors is { } palette)
                {
                    writer.WriteStartArray("smokeFoliagePalette");
                    WriteColor(palette.ShadeA);
                    WriteColor(palette.LightA);
                    WriteColor(palette.ShadeB);
                    WriteColor(palette.LightB);
                    writer.WriteEndArray();
                    if (palette.VertexShading)
                        writer.WriteBoolean("smokeFoliageVertexShading", true);
                }
                if (mat.BreaksUpTiling)
                    writer.WriteBoolean("smokeBreaksUpTiling", true);
                if (hasSubsurface)
                {
                    writer.WriteStartObject("smokeSubsurface");
                    writer.WriteNumber("strength", mat.SubsurfaceStrength);
                    writer.WritePropertyName("color");
                    WriteColor(mat.SubsurfaceColor);
                    writer.WriteNumber("wrap", mat.SubsurfaceWrap);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }

            void WriteColor(Vector3 color)
            {
                writer.WriteStartArray();
                writer.WriteNumberValue(color.X);
                writer.WriteNumberValue(color.Y);
                writer.WriteNumberValue(color.Z);
                writer.WriteEndArray();
            }

            if (mat.DoubleSided)
                writer.WriteBoolean("doubleSided", true);

            if (mat.NormalTextureIndex is { } normTex && normTex < textureCount)
            {
                writer.WriteStartObject("normalTexture");
                writer.WriteNumber("index", normTex);
                writer.WriteNumber("scale", mat.NormalScale);
                writer.WriteEndObject();
            }

            if (mat.OcclusionTextureIndex is { } occTex && occTex < textureCount)
            {
                writer.WriteStartObject("occlusionTexture");
                writer.WriteNumber("index", occTex);
                writer.WriteNumber("strength", mat.OcclusionStrength);
                writer.WriteEndObject();
            }

            if (mat.EmissiveTextureIndex is { } emTex && emTex < textureCount)
            {
                writer.WriteStartObject("emissiveTexture");
                writer.WriteNumber("index", emTex);
                writer.WriteEndObject();
            }

            var maxEmissive = MathF.Max(mat.EmissiveRed, MathF.Max(mat.EmissiveGreen, mat.EmissiveBlue));
            var hasEmissiveStrength = maxEmissive > 1f;
            if (mat.EmissiveRed > 0f || mat.EmissiveGreen > 0f || mat.EmissiveBlue > 0f)
            {
                var invMax = hasEmissiveStrength ? 1f / maxEmissive : 1f;
                writer.WriteStartArray("emissiveFactor");
                writer.WriteNumberValue(Math.Clamp(mat.EmissiveRed * invMax, 0f, 1f));
                writer.WriteNumberValue(Math.Clamp(mat.EmissiveGreen * invMax, 0f, 1f));
                writer.WriteNumberValue(Math.Clamp(mat.EmissiveBlue * invMax, 0f, 1f));
                writer.WriteEndArray();
            }

            if (mat.ShaderPreset == MaterialShaderPreset.UnlitEmissive || hasEmissiveStrength || mat.AnisotropyStrength != 0f)
            {
                writer.WriteStartObject("extensions");
                if (mat.ShaderPreset == MaterialShaderPreset.UnlitEmissive)
                {
                    writer.WriteStartObject("KHR_materials_unlit");
                    writer.WriteEndObject();
                }
                if (hasEmissiveStrength)
                {
                    writer.WriteStartObject("KHR_materials_emissive_strength");
                    writer.WriteNumber("emissiveStrength", maxEmissive);
                    writer.WriteEndObject();
                }
                if (mat.AnisotropyStrength != 0f)
                {
                    writer.WriteStartObject("KHR_materials_anisotropy");
                    writer.WriteNumber("anisotropyStrength", MathF.Abs(mat.AnisotropyStrength));
                    if (mat.AnisotropyStrength < 0f)
                        writer.WriteNumber("anisotropyRotation", MathF.PI / 2f);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }

            if (mat.AlphaMode == MaterialAlphaMode.Mask)
            {
                writer.WriteString("alphaMode", "MASK");
                writer.WriteNumber("alphaCutoff", mat.AlphaCutoff);
            }
            else if (mat.AlphaMode == MaterialAlphaMode.Blend)
            {
                writer.WriteString("alphaMode", "BLEND");
            }

            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }
}
