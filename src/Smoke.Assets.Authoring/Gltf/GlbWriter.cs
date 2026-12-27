using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace Smoke.Assets.Gltf;

/// <summary>Writes glTF 2.0 binary (.glb) files from Smoke engine MeshData and textures without reflection or dynamic code.</summary>
public static class GlbWriter
{
    private const uint GlbMagic = 0x46546C67;
    private const uint JsonChunk = 0x4E4F534A;
    private const uint BinaryChunk = 0x004E4942;

    public static void Write(string outputPath, MeshData mesh, ReadOnlySpan<ImportedImage> images = default, ReadOnlySpan<MeshTexture> textures = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(mesh);

        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var bytes = Encode(mesh, images, textures);
        File.WriteAllBytes(outputPath, bytes);
    }

    public static byte[] Encode(MeshData mesh, ReadOnlySpan<ImportedImage> images = default, ReadOnlySpan<MeshTexture> textures = default)
    {
        ArgumentNullException.ThrowIfNull(mesh);

        var vertices = mesh.Vertices.Span;
        var indices = mesh.Indices.Span;
        var primitives = mesh.Primitives.Span;
        var materials = mesh.Materials.Span;

        var is16Bit = vertices.Length <= 65535;

        // Detect attributes present in the mesh
        var hasNormals = false;
        var hasUvs = false;
        var hasFoliageData = primitives.Length > 0;
        foreach (var primitive in primitives)
            hasFoliageData &= primitive.MaterialIndex < (uint)materials.Length && materials[(int)primitive.MaterialIndex].FoliageCard;
        var hasTangents = hasFoliageData;
        var hasColors = false;
        for (var i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            if (!hasNormals && (v.NX != 0f || v.NY != 0f || v.NZ != 0f)) hasNormals = true;
            if (!hasUvs && (v.U != 0f || v.V != 0f)) hasUvs = true;
            if (!hasTangents && (v.TX != 0f || v.TY != 0f || v.TZ != 0f)) hasTangents = true;
            if (!hasColors && (v.R != 1f || v.G != 1f || v.B != 1f)) hasColors = true;
            if (hasNormals && hasUvs && hasTangents && hasColors) break;
        }

        // Calculate binary sizes
        var indexByteLength = indices.Length * (is16Bit ? 2 : 4);
        var paddedIndexLength = (indexByteLength + 3) & ~3;

        var posByteLength = vertices.Length * 12;
        var normByteLength = hasNormals ? vertices.Length * 12 : 0;
        var uvByteLength = hasUvs ? vertices.Length * 8 : 0;
        var tanByteLength = hasTangents ? vertices.Length * 16 : 0;
        var colorByteLength = hasColors ? vertices.Length * 12 : 0;

        var totalBinLength = paddedIndexLength + posByteLength + normByteLength + uvByteLength + tanByteLength + colorByteLength;

        // Image byte lengths
        var imageOffsets = new int[images.Length];
        for (var i = 0; i < images.Length; i++)
        {
            imageOffsets[i] = totalBinLength;
            var len = images[i].Bytes.Length;
            var padded = (len + 3) & ~3;
            totalBinLength += padded;
        }

        // Allocate and fill binary chunk
        var binData = new byte[totalBinLength];
        var binSpan = binData.AsSpan();

        // 1. Indices
        var currentOffset = 0;
        var indexOffset = currentOffset;
        if (is16Bit)
        {
            for (var i = 0; i < indices.Length; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(binSpan.Slice(indexOffset + i * 2, 2), (ushort)indices[i]);
        }
        else
        {
            for (var i = 0; i < indices.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(binSpan.Slice(indexOffset + i * 4, 4), indices[i]);
        }
        currentOffset += paddedIndexLength;

        // 2. Positions
        var posOffset = currentOffset;
        var minPos = new Vector3(float.PositiveInfinity);
        var maxPos = new Vector3(float.NegativeInfinity);
        for (var i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            minPos = Vector3.Min(minPos, new Vector3(v.X, v.Y, v.Z));
            maxPos = Vector3.Max(maxPos, new Vector3(v.X, v.Y, v.Z));

            var o = posOffset + i * 12;
            BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o, 4), v.X);
            BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o + 4, 4), v.Y);
            BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o + 8, 4), v.Z);
        }
        currentOffset += posByteLength;

        // 3. Normals (optional)
        var normOffset = currentOffset;
        if (hasNormals)
        {
            for (var i = 0; i < vertices.Length; i++)
            {
                var v = vertices[i];
                var o = normOffset + i * 12;
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o, 4), v.NX);
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o + 4, 4), v.NY);
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o + 8, 4), v.NZ);
            }
            currentOffset += normByteLength;
        }

        // 4. UVs (optional)
        var uvOffset = currentOffset;
        if (hasUvs)
        {
            for (var i = 0; i < vertices.Length; i++)
            {
                var v = vertices[i];
                var o = uvOffset + i * 8;
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o, 4), v.U);
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o + 4, 4), v.V);
            }
            currentOffset += uvByteLength;
        }

        // 5. Tangents (optional)
        var tanOffset = currentOffset;
        if (hasTangents)
        {
            for (var i = 0; i < vertices.Length; i++)
            {
                var v = vertices[i];
                var o = tanOffset + i * 16;
                var tangent = new Vector3(v.TX, v.TY, v.TZ);
                var handedness = v.TW;
                if (!hasFoliageData && LimbSway.IsCoded(handedness))
                    throw new NotSupportedException("GLB output does not support solid meshes with _SMOKE_SWAY data.");
                if (!hasFoliageData && tangent == Vector3.Zero)
                {
                    // glTF requires a nonzero tangent at every vertex of a primitive with TANGENT.
                    var normal = new Vector3(v.NX, v.NY, v.NZ);
                    var axis = MathF.Abs(normal.Y) > MathF.Abs(normal.Z) ? Vector3.UnitZ : Vector3.UnitY;
                    tangent = normal == Vector3.Zero ? Vector3.UnitX : Vector3.Normalize(Vector3.Cross(axis, normal));
                    handedness = 1f;
                }
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o, 4), tangent.X);
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o + 4, 4), tangent.Y);
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o + 8, 4), tangent.Z);
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o + 12, 4), handedness);
            }
        }

        var colorOffset = tanOffset + tanByteLength;
        if (hasColors)
        {
            for (var i = 0; i < vertices.Length; i++)
            {
                var v = vertices[i];
                var o = colorOffset + i * 12;
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o, 4), Math.Clamp(v.R, 0f, 1f));
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o + 4, 4), Math.Clamp(v.G, 0f, 1f));
                BinaryPrimitives.WriteSingleLittleEndian(binSpan.Slice(o + 8, 4), Math.Clamp(v.B, 0f, 1f));
            }
        }

        // 7. Images
        for (var i = 0; i < images.Length; i++)
        {
            images[i].Bytes.Span.CopyTo(binSpan[imageOffsets[i]..]);
        }

        // Track bufferViews and accessors indices
        var nextBufferView = 0;
        var nextAccessor = 0;

        var indexBv = nextBufferView++;
        var posBv = nextBufferView++;
        var normBv = hasNormals ? nextBufferView++ : -1;
        var uvBv = hasUvs ? nextBufferView++ : -1;
        var tanBv = hasTangents ? nextBufferView++ : -1;
        var colorBv = hasColors ? nextBufferView++ : -1;

        var imageBvStart = nextBufferView;

        var posAccessor = nextAccessor++;
        var normAccessor = hasNormals ? nextAccessor++ : -1;
        var uvAccessor = hasUvs ? nextAccessor++ : -1;
        var tanAccessor = hasTangents ? nextAccessor++ : -1;
        var colorAccessor = hasColors ? nextAccessor++ : -1;

        var primitiveIndexAccessors = new int[primitives.Length];
        for (var p = 0; p < primitives.Length; p++)
            primitiveIndexAccessors[p] = nextAccessor++;

        // Build JSON document using Utf8JsonWriter
        using var jsonStream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(jsonStream))
        {
            writer.WriteStartObject();

            // asset
            writer.WriteStartObject("asset");
            writer.WriteString("version", "2.0");
            writer.WriteString("generator", "Smoke.Engine.GlbWriter");
            writer.WriteEndObject();

            var usesUnlit = false;
            var usesEmissiveStrength = false;
            foreach (var material in materials)
            {
                if (material.ShaderPreset == MaterialShaderPreset.UnlitEmissive)
                    usesUnlit = true;
                if (MathF.Max(material.EmissiveRed, MathF.Max(material.EmissiveGreen, material.EmissiveBlue)) > 1f)
                    usesEmissiveStrength = true;
            }
            if (usesUnlit || usesEmissiveStrength)
            {
                writer.WriteStartArray("extensionsUsed");
                if (usesUnlit)
                    writer.WriteStringValue("KHR_materials_unlit");
                if (usesEmissiveStrength)
                    writer.WriteStringValue("KHR_materials_emissive_strength");
                writer.WriteEndArray();
            }

            // scene & scenes
            writer.WriteNumber("scene", 0);
            writer.WriteStartArray("scenes");
            writer.WriteStartObject();
            writer.WriteString("name", "DefaultScene");
            writer.WriteStartArray("nodes");
            writer.WriteNumberValue(0);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();

            // nodes
            writer.WriteStartArray("nodes");
            writer.WriteStartObject();
            writer.WriteString("name", string.IsNullOrWhiteSpace(mesh.Name) ? "Model" : mesh.Name);
            writer.WriteNumber("mesh", 0);
            writer.WriteEndObject();
            writer.WriteEndArray();

            // meshes
            writer.WriteStartArray("meshes");
            writer.WriteStartObject();
            writer.WriteString("name", string.IsNullOrWhiteSpace(mesh.Name) ? "Mesh" : mesh.Name);
            writer.WriteStartArray("primitives");
            for (var p = 0; p < primitives.Length; p++)
            {
                var prim = primitives[p];
                writer.WriteStartObject();
                writer.WriteStartObject("attributes");
                writer.WriteNumber("POSITION", posAccessor);
                if (hasNormals) writer.WriteNumber("NORMAL", normAccessor);
                if (hasUvs) writer.WriteNumber("TEXCOORD_0", uvAccessor);
                if (hasTangents) writer.WriteNumber(hasFoliageData ? "_SMOKE_FOLIAGE" : "TANGENT", tanAccessor);
                if (hasColors) writer.WriteNumber("COLOR_0", colorAccessor);
                writer.WriteEndObject();
                writer.WriteNumber("indices", primitiveIndexAccessors[p]);
                if (prim.MaterialIndex < (uint)materials.Length)
                    writer.WriteNumber("material", (int)prim.MaterialIndex);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();

            // materials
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

                if (mat.BaseColorTextureIndex is { } baseTex && baseTex < textures.Length)
                {
                    writer.WriteStartObject("baseColorTexture");
                    writer.WriteNumber("index", baseTex);
                    writer.WriteEndObject();
                }

                if (mat.MetallicRoughnessTextureIndex is { } mrTex && mrTex < textures.Length)
                {
                    writer.WriteStartObject("metallicRoughnessTexture");
                    writer.WriteNumber("index", mrTex);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();

                if (mat.ShaderPreset is MaterialShaderPreset.Water or MaterialShaderPreset.FoliageWind or MaterialShaderPreset.UnlitEmissive || mat.BreaksUpTiling || mat.FoliageCard || mat.FoliageColors.HasValue)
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
                        WritePaletteColor(palette.ShadeA);
                        WritePaletteColor(palette.LightA);
                        WritePaletteColor(palette.ShadeB);
                        WritePaletteColor(palette.LightB);
                        writer.WriteEndArray();
                        if (palette.VertexShading)
                            writer.WriteBoolean("smokeFoliageVertexShading", true);
                    }
                    if (mat.BreaksUpTiling)
                        writer.WriteBoolean("smokeBreaksUpTiling", true);
                    writer.WriteEndObject();
                }

                void WritePaletteColor(Vector3 color)
                {
                    writer.WriteStartArray();
                    writer.WriteNumberValue(color.X);
                    writer.WriteNumberValue(color.Y);
                    writer.WriteNumberValue(color.Z);
                    writer.WriteEndArray();
                }

                if (mat.DoubleSided)
                    writer.WriteBoolean("doubleSided", true);

                if (mat.NormalTextureIndex is { } normTex && normTex < textures.Length)
                {
                    writer.WriteStartObject("normalTexture");
                    writer.WriteNumber("index", normTex);
                    writer.WriteNumber("scale", mat.NormalScale);
                    writer.WriteEndObject();
                }

                if (mat.OcclusionTextureIndex is { } occTex && occTex < textures.Length)
                {
                    writer.WriteStartObject("occlusionTexture");
                    writer.WriteNumber("index", occTex);
                    writer.WriteNumber("strength", mat.OcclusionStrength);
                    writer.WriteEndObject();
                }

                if (mat.EmissiveTextureIndex is { } emTex && emTex < textures.Length)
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

                if (mat.ShaderPreset == MaterialShaderPreset.UnlitEmissive || hasEmissiveStrength)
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

            // textures & images
            if (images.Length > 0)
            {
                writer.WriteStartArray("images");
                for (var i = 0; i < images.Length; i++)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("bufferView", imageBvStart + i);
                    writer.WriteString("mimeType", images[i].Format == ImportedImageFormat.Png ? "image/png" : "image/jpeg");
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WriteStartArray("samplers");
                foreach (var texture in textures)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("wrapS", WrapMode(texture.Sampler.WrapU));
                    writer.WriteNumber("wrapT", WrapMode(texture.Sampler.WrapV));
                    writer.WriteNumber("magFilter", texture.Sampler.MagFilter == TextureFilter.Nearest ? 9728 : 9729);
                    writer.WriteNumber("minFilter", texture.Sampler.MinFilter == TextureFilter.Nearest ? 9984 : 9987);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WriteStartArray("textures");
                for (var t = 0; t < textures.Length; t++)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("source", textures[t].ImageIndex);
                    writer.WriteNumber("sampler", t);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                static int WrapMode(TextureAddressMode mode) => mode switch
                {
                    TextureAddressMode.ClampToEdge => 33071,
                    TextureAddressMode.MirroredRepeat => 33648,
                    _ => 10497
                };
            }

            // bufferViews
            writer.WriteStartArray("bufferViews");

            // bufferView 0: indices
            writer.WriteStartObject();
            writer.WriteNumber("buffer", 0);
            writer.WriteNumber("byteOffset", indexOffset);
            writer.WriteNumber("byteLength", indexByteLength);
            writer.WriteNumber("target", 34963); // ELEMENT_ARRAY_BUFFER
            writer.WriteEndObject();

            // bufferView 1: positions
            writer.WriteStartObject();
            writer.WriteNumber("buffer", 0);
            writer.WriteNumber("byteOffset", posOffset);
            writer.WriteNumber("byteLength", posByteLength);
            writer.WriteNumber("target", 34962); // ARRAY_BUFFER
            writer.WriteEndObject();

            // bufferView 2: normals
            if (hasNormals)
            {
                writer.WriteStartObject();
                writer.WriteNumber("buffer", 0);
                writer.WriteNumber("byteOffset", normOffset);
                writer.WriteNumber("byteLength", normByteLength);
                writer.WriteNumber("target", 34962);
                writer.WriteEndObject();
            }

            // bufferView 3: uvs
            if (hasUvs)
            {
                writer.WriteStartObject();
                writer.WriteNumber("buffer", 0);
                writer.WriteNumber("byteOffset", uvOffset);
                writer.WriteNumber("byteLength", uvByteLength);
                writer.WriteNumber("target", 34962);
                writer.WriteEndObject();
            }

            // bufferView 4: tangents
            if (hasTangents)
            {
                writer.WriteStartObject();
                writer.WriteNumber("buffer", 0);
                writer.WriteNumber("byteOffset", tanOffset);
                writer.WriteNumber("byteLength", tanByteLength);
                writer.WriteNumber("target", 34962);
                writer.WriteEndObject();
            }

            if (hasColors)
            {
                writer.WriteStartObject();
                writer.WriteNumber("buffer", 0);
                writer.WriteNumber("byteOffset", colorOffset);
                writer.WriteNumber("byteLength", colorByteLength);
                writer.WriteNumber("target", 34962);
                writer.WriteEndObject();
            }

            // bufferViews for images
            for (var i = 0; i < images.Length; i++)
            {
                writer.WriteStartObject();
                writer.WriteNumber("buffer", 0);
                writer.WriteNumber("byteOffset", imageOffsets[i]);
                writer.WriteNumber("byteLength", images[i].Bytes.Length);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            // accessors
            writer.WriteStartArray("accessors");

            // Positions
            writer.WriteStartObject();
            writer.WriteNumber("bufferView", posBv);
            writer.WriteNumber("byteOffset", 0);
            writer.WriteNumber("componentType", 5126); // FLOAT
            writer.WriteNumber("count", vertices.Length);
            writer.WriteString("type", "VEC3");
            writer.WriteStartArray("min");
            writer.WriteNumberValue(minPos.X);
            writer.WriteNumberValue(minPos.Y);
            writer.WriteNumberValue(minPos.Z);
            writer.WriteEndArray();
            writer.WriteStartArray("max");
            writer.WriteNumberValue(maxPos.X);
            writer.WriteNumberValue(maxPos.Y);
            writer.WriteNumberValue(maxPos.Z);
            writer.WriteEndArray();
            writer.WriteEndObject();

            // Normals
            if (hasNormals)
            {
                writer.WriteStartObject();
                writer.WriteNumber("bufferView", normBv);
                writer.WriteNumber("byteOffset", 0);
                writer.WriteNumber("componentType", 5126);
                writer.WriteNumber("count", vertices.Length);
                writer.WriteString("type", "VEC3");
                writer.WriteEndObject();
            }

            // UVs
            if (hasUvs)
            {
                writer.WriteStartObject();
                writer.WriteNumber("bufferView", uvBv);
                writer.WriteNumber("byteOffset", 0);
                writer.WriteNumber("componentType", 5126);
                writer.WriteNumber("count", vertices.Length);
                writer.WriteString("type", "VEC2");
                writer.WriteEndObject();
            }

            // Tangents
            if (hasTangents)
            {
                writer.WriteStartObject();
                writer.WriteNumber("bufferView", tanBv);
                writer.WriteNumber("byteOffset", 0);
                writer.WriteNumber("componentType", 5126);
                writer.WriteNumber("count", vertices.Length);
                writer.WriteString("type", "VEC4");
                writer.WriteEndObject();
            }

            if (hasColors)
            {
                writer.WriteStartObject();
                writer.WriteNumber("bufferView", colorBv);
                writer.WriteNumber("byteOffset", 0);
                writer.WriteNumber("componentType", 5126);
                writer.WriteNumber("count", vertices.Length);
                writer.WriteString("type", "VEC3");
                writer.WriteEndObject();
            }

            // Primitive indices
            for (var p = 0; p < primitives.Length; p++)
            {
                var prim = primitives[p];
                writer.WriteStartObject();
                writer.WriteNumber("bufferView", indexBv);
                writer.WriteNumber("byteOffset", (int)(prim.FirstIndex * (is16Bit ? 2 : 4)));
                writer.WriteNumber("componentType", is16Bit ? 5123 : 5125);
                writer.WriteNumber("count", (int)prim.IndexCount);
                writer.WriteString("type", "SCALAR");
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            // buffers
            writer.WriteStartArray("buffers");
            writer.WriteStartObject();
            writer.WriteNumber("byteLength", totalBinLength);
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        var jsonBytes = jsonStream.ToArray();
        var paddedJsonLength = (jsonBytes.Length + 3) & ~3;

        // Compute total container length
        var totalGlbLength = 12 + 8 + paddedJsonLength + 8 + totalBinLength;
        var glbData = new byte[totalGlbLength];
        var glbSpan = glbData.AsSpan();

        // Write GLB Header (12 bytes)
        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan[..4], GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(8, 4), (uint)totalGlbLength);

        // Write Chunk 0 (JSON)
        var chunk0Offset = 12;
        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(chunk0Offset, 4), (uint)paddedJsonLength);
        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(chunk0Offset + 4, 4), JsonChunk);
        jsonBytes.CopyTo(glbSpan.Slice(chunk0Offset + 8, jsonBytes.Length));
        // Fill padding spaces (0x20)
        glbSpan.Slice(chunk0Offset + 8 + jsonBytes.Length, paddedJsonLength - jsonBytes.Length).Fill(0x20);

        // Write Chunk 1 (BIN)
        var chunk1Offset = chunk0Offset + 8 + paddedJsonLength;
        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(chunk1Offset, 4), (uint)totalBinLength);
        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(chunk1Offset + 4, 4), BinaryChunk);
        binSpan.CopyTo(glbSpan[(chunk1Offset + 8)..]);

        return glbData;
    }
}
