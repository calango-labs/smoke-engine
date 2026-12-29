using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace Smoke.Assets.Gltf;

/// <summary>Describes a node to write into a multi-node glTF 2.0 binary (.glb) scene.</summary>
public sealed record GlbSceneNodeSpec(
    string Name,
    int? ParentIndex = null,
    int? MeshIndex = null,
    Vector3? Translation = null,
    Quaternion? Rotation = null,
    Vector3? Scale = null,
    Matrix4x4? LocalMatrix = null,
    ImportedExtraProperty[]? Extras = null);

/// <summary>Describes a mesh to write into a multi-node glTF 2.0 binary (.glb) scene.</summary>
public sealed record GlbSceneMeshSpec(
    string Name,
    MeshVertex[] Vertices,
    uint[] Indices,
    MeshPrimitive[] Primitives);

/// <summary>Describes a complete multi-node glTF 2.0 scene for programmatic GLB authoring and tests.</summary>
public sealed record GlbSceneSpec(
    string SceneName,
    GlbSceneNodeSpec[] Nodes,
    GlbSceneMeshSpec[] Meshes,
    MeshMaterial[] Materials,
    ImportedImage[]? Images = null,
    MeshTexture[]? Textures = null);

/// <summary>
/// Writes valid glTF 2.0 binary (.glb) files preserving node hierarchy, empty nodes, TRS or matrix transforms,
/// shared mesh instances, node extras, materials, and embedded images. Native AOT compatible.
/// </summary>
public static class GlbSceneWriter
{
    private const uint GlbMagic = 0x46546C67;
    private const uint JsonChunk = 0x4E4F534A;
    private const uint BinaryChunk = 0x004E4942;

    public static void Write(string outputPath, GlbSceneSpec spec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(spec);

        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var bytes = Encode(spec);
        File.WriteAllBytes(outputPath, bytes);
    }

    public static byte[] Encode(GlbSceneSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var images = spec.Images ?? [];
        var textures = spec.Textures ?? [];

        var childrenByNode = new List<int>[spec.Nodes.Length];
        var rootNodes = new List<int>();
        for (var i = 0; i < spec.Nodes.Length; i++)
            childrenByNode[i] = [];

        for (var i = 0; i < spec.Nodes.Length; i++)
        {
            var parent = spec.Nodes[i].ParentIndex;
            if (parent is int p)
            {
                if ((uint)p >= (uint)spec.Nodes.Length || p == i)
                    throw new ArgumentOutOfRangeException(nameof(spec), $"Node {i} has invalid parent index {p}.");
                childrenByNode[p].Add(i);
            }
            else
            {
                rootNodes.Add(i);
            }
        }

        // Layout binary buffer for all meshes and embedded images.
        using var binStream = new MemoryStream();
        var bufferViews = new List<(int Offset, int Length, int? Target)>();
        var accessors = new List<AccessorSpec>();
        var meshAccessors = new MeshAccessorLayout[spec.Meshes.Length];

        for (var m = 0; m < spec.Meshes.Length; m++)
        {
            var mesh = spec.Meshes[m];
            var vertices = mesh.Vertices;
            var indices = mesh.Indices;
            var primitives = mesh.Primitives;
            var is16Bit = vertices.Length <= 65535;

            var hasNormals = false;
            var hasUvs = false;
            var hasColors = false;
            for (var i = 0; i < vertices.Length; i++)
            {
                var v = vertices[i];
                if (!hasNormals && (v.NX != 0f || v.NY != 0f || v.NZ != 0f)) hasNormals = true;
                if (!hasUvs && (v.U != 0f || v.V != 0f)) hasUvs = true;
                if (!hasColors && (v.R != 1f || v.G != 1f || v.B != 1f)) hasColors = true;
                if (hasNormals && hasUvs && hasColors) break;
            }

            // Indices
            Align4(binStream);
            var indexOffset = checked((int)binStream.Position);
            var indexByteLength = indices.Length * (is16Bit ? 2 : 4);
            var indexBytes = new byte[indexByteLength];
            if (is16Bit)
            {
                for (var i = 0; i < indices.Length; i++)
                    BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(i * 2, 2), (ushort)indices[i]);
            }
            else
            {
                for (var i = 0; i < indices.Length; i++)
                    BinaryPrimitives.WriteUInt32LittleEndian(indexBytes.AsSpan(i * 4, 4), indices[i]);
            }
            binStream.Write(indexBytes);
            var indexBv = bufferViews.Count;
            bufferViews.Add((indexOffset, indexByteLength, 34963));

            // Positions
            Align4(binStream);
            var posOffset = checked((int)binStream.Position);
            var posBytes = new byte[vertices.Length * 12];
            var minPos = new Vector3(float.PositiveInfinity);
            var maxPos = new Vector3(float.NegativeInfinity);
            for (var i = 0; i < vertices.Length; i++)
            {
                var v = vertices[i];
                minPos = Vector3.Min(minPos, new Vector3(v.X, v.Y, v.Z));
                maxPos = Vector3.Max(maxPos, new Vector3(v.X, v.Y, v.Z));
                var o = i * 12;
                BinaryPrimitives.WriteSingleLittleEndian(posBytes.AsSpan(o, 4), v.X);
                BinaryPrimitives.WriteSingleLittleEndian(posBytes.AsSpan(o + 4, 4), v.Y);
                BinaryPrimitives.WriteSingleLittleEndian(posBytes.AsSpan(o + 8, 4), v.Z);
            }
            if (vertices.Length == 0)
            {
                minPos = Vector3.Zero;
                maxPos = Vector3.Zero;
            }
            binStream.Write(posBytes);
            var posBv = bufferViews.Count;
            bufferViews.Add((posOffset, posBytes.Length, 34962));
            var posAccessor = accessors.Count;
            accessors.Add(new AccessorSpec(posBv, 0, 5126, vertices.Length, "VEC3", minPos, maxPos));

            // Normals
            var normAccessor = -1;
            if (hasNormals)
            {
                Align4(binStream);
                var normOffset = checked((int)binStream.Position);
                var normBytes = new byte[vertices.Length * 12];
                for (var i = 0; i < vertices.Length; i++)
                {
                    var v = vertices[i];
                    var o = i * 12;
                    BinaryPrimitives.WriteSingleLittleEndian(normBytes.AsSpan(o, 4), v.NX);
                    BinaryPrimitives.WriteSingleLittleEndian(normBytes.AsSpan(o + 4, 4), v.NY);
                    BinaryPrimitives.WriteSingleLittleEndian(normBytes.AsSpan(o + 8, 4), v.NZ);
                }
                binStream.Write(normBytes);
                var normBv = bufferViews.Count;
                bufferViews.Add((normOffset, normBytes.Length, 34962));
                normAccessor = accessors.Count;
                accessors.Add(new AccessorSpec(normBv, 0, 5126, vertices.Length, "VEC3", null, null));
            }

            // UVs
            var uvAccessor = -1;
            if (hasUvs)
            {
                Align4(binStream);
                var uvOffset = checked((int)binStream.Position);
                var uvBytes = new byte[vertices.Length * 8];
                for (var i = 0; i < vertices.Length; i++)
                {
                    var v = vertices[i];
                    var o = i * 8;
                    BinaryPrimitives.WriteSingleLittleEndian(uvBytes.AsSpan(o, 4), v.U);
                    BinaryPrimitives.WriteSingleLittleEndian(uvBytes.AsSpan(o + 4, 4), v.V);
                }
                binStream.Write(uvBytes);
                var uvBv = bufferViews.Count;
                bufferViews.Add((uvOffset, uvBytes.Length, 34962));
                uvAccessor = accessors.Count;
                accessors.Add(new AccessorSpec(uvBv, 0, 5126, vertices.Length, "VEC2", null, null));
            }

            // Colors
            var colorAccessor = -1;
            if (hasColors)
            {
                Align4(binStream);
                var colorOffset = checked((int)binStream.Position);
                var colorBytes = new byte[vertices.Length * 12];
                for (var i = 0; i < vertices.Length; i++)
                {
                    var v = vertices[i];
                    var o = i * 12;
                    BinaryPrimitives.WriteSingleLittleEndian(colorBytes.AsSpan(o, 4), Math.Clamp(v.R, 0f, 1f));
                    BinaryPrimitives.WriteSingleLittleEndian(colorBytes.AsSpan(o + 4, 4), Math.Clamp(v.G, 0f, 1f));
                    BinaryPrimitives.WriteSingleLittleEndian(colorBytes.AsSpan(o + 8, 4), Math.Clamp(v.B, 0f, 1f));
                }
                binStream.Write(colorBytes);
                var colorBv = bufferViews.Count;
                bufferViews.Add((colorOffset, colorBytes.Length, 34962));
                colorAccessor = accessors.Count;
                accessors.Add(new AccessorSpec(colorBv, 0, 5126, vertices.Length, "VEC3", null, null));
            }

            var primIndexAccessors = new int[primitives.Length];
            for (var p = 0; p < primitives.Length; p++)
            {
                var prim = primitives[p];
                primIndexAccessors[p] = accessors.Count;
                accessors.Add(new AccessorSpec(
                    indexBv,
                    checked((int)(prim.FirstIndex * (is16Bit ? 2 : 4))),
                    is16Bit ? 5123 : 5125,
                    checked((int)prim.IndexCount),
                    "SCALAR",
                    null,
                    null));
            }

            meshAccessors[m] = new MeshAccessorLayout(posAccessor, normAccessor, uvAccessor, colorAccessor, primIndexAccessors);
        }

        // Embedded images
        var imageBvs = new int[images.Length];
        for (var i = 0; i < images.Length; i++)
        {
            Align4(binStream);
            var offset = checked((int)binStream.Position);
            binStream.Write(images[i].Bytes.Span);
            imageBvs[i] = bufferViews.Count;
            bufferViews.Add((offset, images[i].Bytes.Length, null));
        }

        var declaredBinLength = checked((int)binStream.Length);
        Align4(binStream);
        var binData = binStream.ToArray();
        var hasBinary = declaredBinLength > 0;

        using var jsonStream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(jsonStream))
        {
            writer.WriteStartObject();

            writer.WriteStartObject("asset");
            writer.WriteString("version", "2.0");
            writer.WriteString("generator", "Smoke.Engine.GlbSceneWriter");
            writer.WriteEndObject();

            writer.WriteNumber("scene", 0);
            writer.WriteStartArray("scenes");
            writer.WriteStartObject();
            writer.WriteString("name", string.IsNullOrWhiteSpace(spec.SceneName) ? "Scene" : spec.SceneName);
            writer.WriteStartArray("nodes");
            foreach (var rootIndex in rootNodes)
                writer.WriteNumberValue(rootIndex);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartArray("nodes");
            for (var i = 0; i < spec.Nodes.Length; i++)
            {
                var node = spec.Nodes[i];
                writer.WriteStartObject();
                writer.WriteString("name", string.IsNullOrWhiteSpace(node.Name) ? $"Node_{i}" : node.Name);
                if (node.MeshIndex is int meshIdx)
                    writer.WriteNumber("mesh", meshIdx);
                if (childrenByNode[i].Count > 0)
                {
                    writer.WriteStartArray("children");
                    foreach (var child in childrenByNode[i])
                        writer.WriteNumberValue(child);
                    writer.WriteEndArray();
                }

                if (node.LocalMatrix is { } mat)
                {
                    writer.WriteStartArray("matrix");
                    writer.WriteNumberValue(mat.M11); writer.WriteNumberValue(mat.M12); writer.WriteNumberValue(mat.M13); writer.WriteNumberValue(mat.M14);
                    writer.WriteNumberValue(mat.M21); writer.WriteNumberValue(mat.M22); writer.WriteNumberValue(mat.M23); writer.WriteNumberValue(mat.M24);
                    writer.WriteNumberValue(mat.M31); writer.WriteNumberValue(mat.M32); writer.WriteNumberValue(mat.M33); writer.WriteNumberValue(mat.M34);
                    writer.WriteNumberValue(mat.M41); writer.WriteNumberValue(mat.M42); writer.WriteNumberValue(mat.M43); writer.WriteNumberValue(mat.M44);
                    writer.WriteEndArray();
                }
                else
                {
                    if (node.Translation is { } t && t != Vector3.Zero)
                    {
                        writer.WriteStartArray("translation");
                        writer.WriteNumberValue(t.X);
                        writer.WriteNumberValue(t.Y);
                        writer.WriteNumberValue(t.Z);
                        writer.WriteEndArray();
                    }
                    if (node.Rotation is { } r && r != Quaternion.Identity)
                    {
                        var rn = Quaternion.Normalize(r);
                        writer.WriteStartArray("rotation");
                        writer.WriteNumberValue(rn.X);
                        writer.WriteNumberValue(rn.Y);
                        writer.WriteNumberValue(rn.Z);
                        writer.WriteNumberValue(rn.W);
                        writer.WriteEndArray();
                    }
                    if (node.Scale is { } s && s != Vector3.One)
                    {
                        writer.WriteStartArray("scale");
                        writer.WriteNumberValue(s.X);
                        writer.WriteNumberValue(s.Y);
                        writer.WriteNumberValue(s.Z);
                        writer.WriteEndArray();
                    }
                }

                if (node.Extras is { Length: > 0 } extras)
                {
                    writer.WriteStartObject("extras");
                    foreach (var prop in extras)
                    {
                        switch (prop.Kind)
                        {
                            case ImportedExtraValueKind.String:
                                writer.WriteString(prop.Key, prop.StringValue ?? string.Empty);
                                break;
                            case ImportedExtraValueKind.Number:
                                writer.WriteNumber(prop.Key, prop.NumberValue);
                                break;
                            case ImportedExtraValueKind.Boolean:
                                writer.WriteBoolean(prop.Key, prop.BooleanValue);
                                break;
                            case ImportedExtraValueKind.Vector3:
                                writer.WriteStartArray(prop.Key);
                                writer.WriteNumberValue(prop.Vector3Value.X);
                                writer.WriteNumberValue(prop.Vector3Value.Y);
                                writer.WriteNumberValue(prop.Vector3Value.Z);
                                writer.WriteEndArray();
                                break;
                        }
                    }
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            if (spec.Meshes.Length > 0)
            {
                writer.WriteStartArray("meshes");
                for (var m = 0; m < spec.Meshes.Length; m++)
                {
                    var mesh = spec.Meshes[m];
                    var layout = meshAccessors[m];
                    writer.WriteStartObject();
                    writer.WriteString("name", string.IsNullOrWhiteSpace(mesh.Name) ? $"Mesh_{m}" : mesh.Name);
                    writer.WriteStartArray("primitives");
                    for (var p = 0; p < mesh.Primitives.Length; p++)
                    {
                        var prim = mesh.Primitives[p];
                        writer.WriteStartObject();
                        writer.WriteStartObject("attributes");
                        writer.WriteNumber("POSITION", layout.PositionAccessor);
                        if (layout.NormalAccessor >= 0) writer.WriteNumber("NORMAL", layout.NormalAccessor);
                        if (layout.UvAccessor >= 0) writer.WriteNumber("TEXCOORD_0", layout.UvAccessor);
                        if (layout.ColorAccessor >= 0) writer.WriteNumber("COLOR_0", layout.ColorAccessor);
                        writer.WriteEndObject();
                        writer.WriteNumber("indices", layout.PrimitiveIndexAccessors[p]);
                        if (prim.MaterialIndex < (uint)spec.Materials.Length)
                            writer.WriteNumber("material", (int)prim.MaterialIndex);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            if (spec.Materials.Length > 0)
            {
                writer.WriteStartArray("materials");
                for (var m = 0; m < spec.Materials.Length; m++)
                {
                    var mat = spec.Materials[m];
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
                    writer.WriteEndObject();
                    if (mat.DoubleSided)
                        writer.WriteBoolean("doubleSided", true);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            if (images.Length > 0)
            {
                writer.WriteStartArray("images");
                for (var i = 0; i < images.Length; i++)
                {
                    writer.WriteStartObject();
                    if (!string.IsNullOrWhiteSpace(images[i].Name))
                        writer.WriteString("name", images[i].Name);
                    writer.WriteNumber("bufferView", imageBvs[i]);
                    writer.WriteString("mimeType", images[i].Format == ImportedImageFormat.Png ? "image/png" : "image/jpeg");
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WriteStartArray("samplers");
                for (var t = 0; t < textures.Length; t++)
                {
                    var sampler = textures[t].Sampler;
                    writer.WriteStartObject();
                    writer.WriteNumber("wrapS", WrapMode(sampler.WrapU));
                    writer.WriteNumber("wrapT", WrapMode(sampler.WrapV));
                    writer.WriteNumber("magFilter", sampler.MagFilter == TextureFilter.Nearest ? 9728 : 9729);
                    writer.WriteNumber("minFilter", sampler.MinFilter == TextureFilter.Nearest ? 9984 : 9987);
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
            }

            if (bufferViews.Count > 0)
            {
                writer.WriteStartArray("bufferViews");
                foreach (var bv in bufferViews)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("buffer", 0);
                    writer.WriteNumber("byteOffset", bv.Offset);
                    writer.WriteNumber("byteLength", bv.Length);
                    if (bv.Target is int target)
                        writer.WriteNumber("target", target);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            if (accessors.Count > 0)
            {
                writer.WriteStartArray("accessors");
                foreach (var acc in accessors)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("bufferView", acc.BufferView);
                    writer.WriteNumber("byteOffset", acc.ByteOffset);
                    writer.WriteNumber("componentType", acc.ComponentType);
                    writer.WriteNumber("count", acc.Count);
                    writer.WriteString("type", acc.Type);
                    if (acc.Min is { } min && acc.Max is { } max)
                    {
                        writer.WriteStartArray("min");
                        writer.WriteNumberValue(min.X);
                        writer.WriteNumberValue(min.Y);
                        writer.WriteNumberValue(min.Z);
                        writer.WriteEndArray();
                        writer.WriteStartArray("max");
                        writer.WriteNumberValue(max.X);
                        writer.WriteNumberValue(max.Y);
                        writer.WriteNumberValue(max.Z);
                        writer.WriteEndArray();
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            if (hasBinary)
            {
                writer.WriteStartArray("buffers");
                writer.WriteStartObject();
                writer.WriteNumber("byteLength", declaredBinLength);
                writer.WriteEndObject();
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        var jsonBytes = jsonStream.ToArray();
        var paddedJsonLength = (jsonBytes.Length + 3) & ~3;
        var totalGlbLength = 12 + 8 + paddedJsonLength + (hasBinary ? 8 + binData.Length : 0);
        var glbData = new byte[totalGlbLength];
        var glbSpan = glbData.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan[..4], GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(8, 4), (uint)totalGlbLength);

        var chunk0Offset = 12;
        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(chunk0Offset, 4), (uint)paddedJsonLength);
        BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(chunk0Offset + 4, 4), JsonChunk);
        jsonBytes.CopyTo(glbSpan.Slice(chunk0Offset + 8, jsonBytes.Length));
        glbSpan.Slice(chunk0Offset + 8 + jsonBytes.Length, paddedJsonLength - jsonBytes.Length).Fill(0x20);

        if (hasBinary)
        {
            var chunk1Offset = chunk0Offset + 8 + paddedJsonLength;
            BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(chunk1Offset, 4), (uint)binData.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(glbSpan.Slice(chunk1Offset + 4, 4), BinaryChunk);
            binData.CopyTo(glbSpan[(chunk1Offset + 8)..]);
        }

        return glbData;
    }

    private static void Align4(MemoryStream stream)
    {
        var rem = (int)(stream.Position & 3);
        if (rem == 0)
            return;
        var pad = 4 - rem;
        for (var i = 0; i < pad; i++)
            stream.WriteByte(0);
    }

    private static int WrapMode(TextureAddressMode mode) => mode switch
    {
        TextureAddressMode.ClampToEdge => 33071,
        TextureAddressMode.MirroredRepeat => 33648,
        _ => 10497
    };

    private readonly record struct AccessorSpec(
        int BufferView,
        int ByteOffset,
        int ComponentType,
        int Count,
        string Type,
        Vector3? Min,
        Vector3? Max);

    private readonly record struct MeshAccessorLayout(
        int PositionAccessor,
        int NormalAccessor,
        int UvAccessor,
        int ColorAccessor,
        int[] PrimitiveIndexAccessors);
}
