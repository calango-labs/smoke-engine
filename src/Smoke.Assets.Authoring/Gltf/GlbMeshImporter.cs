using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Smoke.Assets.Gltf;

/// <summary>Imports the selected static scene from a GLB 2.0 file.</summary>
public static partial class GlbMeshImporter
{
    private const uint GlbMagic = 0x46546C67;
    private const uint JsonChunk = 0x4E4F534A;
    private const uint BinaryChunk = 0x004E4942;
    private const int MaximumFileBytes = 512 * 1024 * 1024;

    private readonly record struct AccessorData(int Count, int Offset, int Stride, int Components, int ComponentType);

    private enum AccessorUse { Default, TextureCoordinate, Color, Joints, Weights }

    public static MeshData Load(string path) => LoadScene(path).CreatePreviewMesh();

    public static MeshData Load(ReadOnlyMemory<byte> file, string name = "GLB mesh") =>
        LoadScene(file, name).CreatePreviewMesh();

    /// <summary>Imports a GLB. Its images can also be files that it names relative to its own folder.</summary>
    public static ImportedScene LoadScene(string path) =>
        LoadSceneCore(ReadFile(path), Path.GetFileNameWithoutExtension(path), requestedSceneIndex: null, allowEmptyMeshes: false,
            directory: GetDirectory(path));

    /// <summary>Returns the full paths of the image files that a GLB names, without reading them.</summary>
    /// <exception cref="NotSupportedException">An image is a data URI, an absolute path or an address.</exception>
    public static string[] GetImageFiles(string path)
    {
        var (json, _) = ReadChunks(ReadFile(path), allowMissingBinaryChunk: true);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
            return [];
        var directory = GetDirectory(path);
        return [.. images.EnumerateArray()
            .Select((image, index) => image.TryGetProperty("uri", out var uri) ? ResolveImageFile(directory, uri, index) : null)
            .OfType<string>().Distinct()];
    }

    private static string GetDirectory(string path) => Path.GetDirectoryName(Path.GetFullPath(path))!;

    private static string ResolveImageFile(string directory, JsonElement uri, int sourceIndex)
    {
        var relative = uri.ValueKind == JsonValueKind.String ? Uri.UnescapeDataString(uri.GetString()!) : "";
        if (relative.Length == 0 || relative.Contains(':') || relative[0] is '/' or '\\')
            throw new NotSupportedException($"Image {sourceIndex} must be embedded in a buffer view or name a file relative to the GLB.");
        return Path.GetFullPath(relative, directory);
    }

    private static byte[] ReadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var file = new FileInfo(path);
        if (!file.Exists)
            throw new FileNotFoundException("The GLB asset does not exist.", path);
        if (file.Length is < 20 or > MaximumFileBytes)
            throw new InvalidDataException($"GLB file size must be between 20 bytes and {MaximumFileBytes} bytes.");
        return File.ReadAllBytes(path);
    }

    public static ImportedScene LoadScene(ReadOnlyMemory<byte> file, string name = "GLB mesh") =>
        LoadSceneCore(file, name, requestedSceneIndex: null, allowEmptyMeshes: false);

    /// <summary>Imports a GLB scene, optionally allowing scenes with only empty marker nodes (e.g. world index GLBs).</summary>
    public static ImportedScene LoadScene(ReadOnlyMemory<byte> file, string name, bool allowEmptyMeshes) =>
        LoadSceneCore(file, name, requestedSceneIndex: null, allowEmptyMeshes);

    /// <summary>Imports a GLB for its clips. A file without meshes keeps its skeleton, which other imports ignore.</summary>
    internal static ImportedScene LoadAnimationScene(string path) =>
        LoadSceneCore(ReadFile(path), Path.GetFileNameWithoutExtension(path), requestedSceneIndex: null, allowEmptyMeshes: true, readsSkeleton: true,
            directory: GetDirectory(path));

    internal static ImportedScene LoadSceneCore(
        ReadOnlyMemory<byte> file,
        string name,
        int? requestedSceneIndex,
        bool allowEmptyMeshes,
        bool readsSkeleton = false,
        string? directory = null)
    {
        var (jsonChunk, binaryChunk) = ReadChunks(file, allowMissingBinaryChunk: allowEmptyMeshes);
        using var document = JsonDocument.Parse(jsonChunk);
        var root = document.RootElement;
        if (root.TryGetProperty("extensionsRequired", out _))
        {
            var extensions = RequiredArray(root, "extensionsRequired");
            foreach (var extension in extensions.EnumerateArray())
            {
                var extensionName = extension.ValueKind == JsonValueKind.String ? extension.GetString() : null;
                if (extensionName is not ("KHR_materials_unlit" or "KHR_materials_emissive_strength" or
                    "KHR_materials_anisotropy" or "KHR_materials_diffuse_transmission"))
                    throw new NotSupportedException($"Required glTF extension '{extension}' is unsupported in the preview.");
            }
        }

        var meshes = root.TryGetProperty("meshes", out var meshesElement) && meshesElement.ValueKind == JsonValueKind.Array
            ? ToElementArray(meshesElement)
            : [];
        if (meshes.Length == 0 && !allowEmptyMeshes)
            throw new InvalidDataException("The GLB contains no meshes.");

        var sourceMeshIndices = new List<int>();
        var sourceNodeIndices = new Dictionary<int, int>();
        var nodes = ReadSceneNodes(root, meshes, sourceMeshIndices, sourceNodeIndices, name, requestedSceneIndex, allowEmptyMeshes, out var sceneName);
        if (sourceMeshIndices.Count == 0 && !allowEmptyMeshes)
            throw new InvalidDataException("The selected glTF scene contains no mesh instances.");

        if (sourceMeshIndices.Count == 0)
        {
            ImportedSkin[] skeletons = [];
            ImportedAnimation[] clips = [];
            if (readsSkeleton && nodes.Count != 0 && root.TryGetProperty("animations", out _))
                (skeletons, clips) = ReadSkeletonWithoutMeshes(root, nodes, sourceNodeIndices, ReadEmbeddedBuffer(root, binaryChunk).Span);
            return new ImportedScene(sceneName, nodes.ToArray(), [], [MeshMaterial.PreviewDefault], [], [], skeletons, clips);
        }

        var buffer = ReadEmbeddedBuffer(root, binaryChunk);
        var views = ToElementArray(RequiredArray(root, "bufferViews"));
        var accessors = ToElementArray(RequiredArray(root, "accessors"));
        var textureReader = new TextureReader(root, views, buffer, directory);
        var materials = new List<MeshMaterial> { MeshMaterial.PreviewDefault };
        var importedMaterials = new Dictionary<int, uint>();
        var sourceMaterials = root.TryGetProperty("materials", out var materialArray) && materialArray.ValueKind == JsonValueKind.Array
            ? ToElementArray(materialArray)
            : [];

        var importedMeshes = new ImportedMesh[sourceMeshIndices.Count];
        var vertexCount = 0L;
        var indexCount = 0L;
        for (var index = 0; index < importedMeshes.Length; index++)
        {
            var sourceIndex = sourceMeshIndices[index];
            var meshName = ReadName(meshes[sourceIndex], index == 0 ? name : $"Mesh {sourceIndex}");
            importedMeshes[index] = ReadMesh(meshes[sourceIndex], meshName, views, accessors, buffer.Span,
                sourceMaterials, materials, importedMaterials, textureReader, ref vertexCount, ref indexCount);
        }

        var skins = ReadSkins(root, nodes, sourceNodeIndices, importedMeshes, views, accessors, buffer.Span);
        var animations = ReadAnimations(root, sourceNodeIndices, views, accessors, buffer.Span);
        return new ImportedScene(sceneName, nodes.ToArray(), importedMeshes, materials.ToArray(),
            textureReader.Images.ToArray(), textureReader.Textures.ToArray(), skins, animations);
    }

    /// <summary>Reads a named GLB image independently of the meshes and their material bindings.</summary>
    public static ImportedImage? LoadEmbeddedImage(string path, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var (jsonChunk, binaryChunk) = ReadChunks(ReadFile(path));
        using var document = JsonDocument.Parse(jsonChunk);
        var root = document.RootElement;
        if (!root.TryGetProperty("images", out var images))
            return null;

        var index = 0;
        foreach (var image in images.EnumerateArray())
        {
            if (string.Equals(ReadName(image, ""), name, StringComparison.Ordinal))
            {
                var views = ToElementArray(RequiredArray(root, "bufferViews"));
                var reader = new TextureReader(root, views, ReadEmbeddedBuffer(root, binaryChunk));
                return reader.ReadNamedImage(index);
            }
            index++;
        }
        return null;
    }

    /// <summary>Reads the contiguous bytes of a named view in the GLB's embedded buffer.</summary>
    public static ReadOnlyMemory<byte>? LoadEmbeddedBufferView(string path, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var (jsonChunk, binaryChunk) = ReadChunks(ReadFile(path));
        using var document = JsonDocument.Parse(jsonChunk);
        var root = document.RootElement;
        foreach (var view in RequiredArray(root, "bufferViews").EnumerateArray())
        {
            if (!string.Equals(ReadName(view, ""), name, StringComparison.Ordinal))
                continue;

            var buffer = ReadEmbeddedBuffer(root, binaryChunk);
            var offset = OptionalInt32(view, "byteOffset", 0);
            var length = RequiredInt32(view, "byteLength");
            if (RequiredInt32(view, "buffer") != 0 || view.TryGetProperty("byteStride", out _) ||
                offset < 0 || length <= 0 || (long)offset + length > buffer.Length)
                throw new InvalidDataException($"The GLB buffer view '{name}' has an invalid range or layout.");
            return buffer.Slice(offset, length);
        }
        return null;
    }

    private static (ReadOnlyMemory<byte> Json, ReadOnlyMemory<byte> Binary) ReadChunks(
        ReadOnlyMemory<byte> file,
        bool allowMissingBinaryChunk = false)
    {
        if (file.Length is < 20 or > MaximumFileBytes)
            throw new InvalidDataException($"GLB file size must be between 20 bytes and {MaximumFileBytes} bytes.");
        var data = file.Span;
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != GlbMagic)
            throw new InvalidDataException("The file does not have a valid GLB header.");
        if (BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != 2)
            throw new InvalidDataException("Only GLB container version 2 is supported.");
        if (BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) != data.Length)
            throw new InvalidDataException("The GLB declared length does not match the file length.");

        ReadOnlyMemory<byte> jsonChunk = default;
        ReadOnlyMemory<byte> binaryChunk = default;
        var offset = 12;
        var chunkNumber = 0;
        while (offset < data.Length)
        {
            if (data.Length - offset < 8)
                throw new InvalidDataException("The GLB ends inside a chunk header.");
            var chunkLength = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
            var chunkType = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 4)..]);
            offset += 8;
            if (chunkLength > data.Length - offset || (chunkLength & 3) != 0)
                throw new InvalidDataException("A GLB chunk has an invalid length or alignment.");
            var chunk = file.Slice(offset, checked((int)chunkLength));
            if (chunkNumber == 0 && chunkType != JsonChunk)
                throw new InvalidDataException("The first GLB chunk must contain JSON.");
            if (chunkType == JsonChunk)
            {
                if (chunkNumber != 0 || !jsonChunk.IsEmpty)
                    throw new InvalidDataException("The GLB contains an unexpected JSON chunk.");
                jsonChunk = chunk;
            }
            else if (chunkType == BinaryChunk)
            {
                if (!binaryChunk.IsEmpty)
                    throw new InvalidDataException("Multiple GLB binary chunks are not supported.");
                binaryChunk = chunk;
            }
            offset += checked((int)chunkLength);
            chunkNumber++;
        }
        if (jsonChunk.IsEmpty || (!allowMissingBinaryChunk && binaryChunk.IsEmpty))
            throw new InvalidDataException("The GLB must contain a JSON chunk and an embedded binary chunk.");

        return (jsonChunk, binaryChunk);
    }

    private static ReadOnlyMemory<byte> ReadEmbeddedBuffer(JsonElement root, ReadOnlyMemory<byte> binaryChunk)
    {
        var buffers = RequiredArray(root, "buffers");
        if (buffers.GetArrayLength() != 1 || buffers[0].TryGetProperty("uri", out _))
            throw new NotSupportedException("The preview importer supports one GLB-embedded buffer and no external buffer URIs.");
        var declaredBufferLength = RequiredInt32(buffers[0], "byteLength");
        if (declaredBufferLength < 0 || declaredBufferLength > binaryChunk.Length || binaryChunk.Length - declaredBufferLength > 3)
            throw new InvalidDataException("The GLB BIN chunk does not match the embedded buffer length.");
        return binaryChunk[..declaredBufferLength];
    }

    private static ImportedMesh ReadMesh(JsonElement mesh, string name, JsonElement[] views, JsonElement[] accessors,
        ReadOnlySpan<byte> buffer, JsonElement[] sourceMaterials, List<MeshMaterial> materials,
        Dictionary<int, uint> importedMaterials, TextureReader textureReader, ref long vertexCount, ref long indexCount)
    {
        var vertices = new List<MeshVertex>();
        var indices = new List<uint>();
        var primitives = new List<MeshPrimitive>();
        var skinWeights = new List<MeshSkinWeights>();
        bool? skinned = null;
        var maximumJoint = -1;
        int? morphTargetCount = null;
        List<(int VertexOffset, MorphTargetDelta[][] Targets)>? primitiveMorphTargets = null;
        float[]? defaultMorphWeights = null;
        if (mesh.TryGetProperty("weights", out var weightsArrayElement))
        {
            if (weightsArrayElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"Mesh '{name}' property 'weights' must be an array.");
            var weightCount = weightsArrayElement.GetArrayLength();
            if (weightCount > MorphTargetSet.MaximumTargets)
                throw new NotSupportedException($"Mesh '{name}' declares {weightCount} morph weights; maximum supported is {MorphTargetSet.MaximumTargets}.");
            defaultMorphWeights = new float[weightCount];
            var wIndex = 0;
            foreach (var weightElement in weightsArrayElement.EnumerateArray())
                defaultMorphWeights[wIndex++] = ReadFiniteFloat(weightElement);
        }
        string[]? targetNames = null;
        if (mesh.TryGetProperty("extras", out var extrasElement) && extrasElement.ValueKind == JsonValueKind.Object &&
            extrasElement.TryGetProperty("targetNames", out var targetNamesElement) && targetNamesElement.ValueKind == JsonValueKind.Array)
        {
            targetNames = new string[targetNamesElement.GetArrayLength()];
            var nIndex = 0;
            foreach (var nameElement in targetNamesElement.EnumerateArray())
            {
                var targetName = nameElement.ValueKind == JsonValueKind.String ? nameElement.GetString() : null;
                targetNames[nIndex] = string.IsNullOrWhiteSpace(targetName) ? $"Target {nIndex}" : targetName;
                nIndex++;
            }
        }
        foreach (var primitive in RequiredArray(mesh, "primitives").EnumerateArray())
        {
            var mode = primitive.TryGetProperty("mode", out var modeElement) ? modeElement.GetInt32() : 4;
            if (mode != 4)
                throw new NotSupportedException("Only triangle-list glTF primitives are supported by the preview importer.");
            var hasTargets = primitive.TryGetProperty("targets", out var targetsElement);
            var primitiveTargetCount = 0;
            if (hasTargets)
            {
                if (targetsElement.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException($"Mesh '{name}' primitive 'targets' must be an array.");
                primitiveTargetCount = targetsElement.GetArrayLength();
                if (primitiveTargetCount > MorphTargetSet.MaximumTargets)
                    throw new NotSupportedException($"Mesh '{name}' declares {primitiveTargetCount} morph targets; maximum supported is {MorphTargetSet.MaximumTargets}.");
            }
            if (morphTargetCount is { } expectedTargetCount && expectedTargetCount != primitiveTargetCount)
                throw new InvalidDataException($"Mesh '{name}' primitives must declare the same number of morph targets.");
            morphTargetCount = primitiveTargetCount;
            var attributes = primitive.GetProperty("attributes");
            if (attributes.TryGetProperty("JOINTS_1", out _) || attributes.TryGetProperty("WEIGHTS_1", out _))
                throw new NotSupportedException($"Mesh '{name}' uses more than one JOINTS/WEIGHTS set. Skinning supports at most four influences per vertex.");
            var hasJoints = attributes.TryGetProperty("JOINTS_0", out var jointsElement);
            var hasWeights = attributes.TryGetProperty("WEIGHTS_0", out var weightsElement);
            if (hasJoints != hasWeights)
                throw new InvalidDataException($"Mesh '{name}' must provide JOINTS_0 and WEIGHTS_0 together.");
            if (skinned is { } meshSkinned && meshSkinned != hasJoints)
                throw new NotSupportedException($"Mesh '{name}' mixes skinned and static primitives.");
            skinned = hasJoints;
            var positionsIndex = RequiredInt32(attributes, "POSITION");
            var positions = GetAccessor(accessors, views, positionsIndex, "VEC3", 5126, buffer);
            var baseVertex = checked((uint)vertices.Count);
            var firstIndex = checked((uint)indices.Count);
            var materialIndex = 0u;
            if (primitive.TryGetProperty("material", out var materialElement))
            {
                var sourceMaterialIndex = ReadInt32(materialElement, "material");
                if ((uint)sourceMaterialIndex >= (uint)sourceMaterials.Length)
                    throw new InvalidDataException($"Material index {sourceMaterialIndex} is out of range.");
                if (!importedMaterials.TryGetValue(sourceMaterialIndex, out materialIndex))
                {
                    materialIndex = checked((uint)materials.Count);
                    materials.Add(ReadMaterial(sourceMaterials[sourceMaterialIndex], sourceMaterialIndex, textureReader));
                    importedMaterials.Add(sourceMaterialIndex, materialIndex);
                }
            }
            vertexCount += positions.Count;
            if (vertexCount > ImportedScene.MaximumVertices)
                throw new InvalidDataException("The scene exceeds the imported vertex limit.");
            vertices.EnsureCapacity(vertices.Count + positions.Count);

            var mat = materials[(int)materialIndex];
            var hasTexture = mat.BaseColorTextureIndex.HasValue || mat.NormalTextureIndex.HasValue ||
                mat.MetallicRoughnessTextureIndex.HasValue || mat.OcclusionTextureIndex.HasValue ||
                mat.EmissiveTextureIndex.HasValue;
            AccessorData coordinates = default;
            var hasCoordinates = attributes.TryGetProperty("TEXCOORD_0", out var coordinateIndex);
            if (hasCoordinates)
            {
                coordinates = GetAccessor(accessors, views, coordinateIndex.GetInt32(), "VEC2", null, buffer, AccessorUse.TextureCoordinate);
                if (coordinates.Count != positions.Count)
                    throw new InvalidDataException("TEXCOORD_0 must have the same vertex count as POSITION.");
            }
            else if (hasTexture)
            {
                throw new InvalidDataException("A primitive with a texture must provide TEXCOORD_0.");
            }

            AccessorData colors = default;
            var hasColors = attributes.TryGetProperty("COLOR_0", out var colorIndexElement);
            if (hasColors)
            {
                colors = GetAccessor(accessors, views, colorIndexElement.GetInt32(), null, null, buffer, AccessorUse.Color);
                if (colors.Components is not (3 or 4) || colors.Count != positions.Count)
                    throw new InvalidDataException("COLOR_0 must be a VEC3 or VEC4 with the same vertex count as POSITION.");
            }

            if (hasJoints)
            {
                skinWeights.EnsureCapacity(skinWeights.Count + positions.Count);
                ReadSkinInfluences(accessors, views, buffer, jointsElement, weightsElement, positions.Count, skinWeights, ref maximumJoint);
            }

            AccessorData normals = default;
            var hasNormals = attributes.TryGetProperty("NORMAL", out var normalIndexElement);
            if (hasNormals)
            {
                normals = GetAccessor(accessors, views, normalIndexElement.GetInt32(), "VEC3", 5126, buffer);
                if (normals.Count != positions.Count)
                    throw new InvalidDataException("NORMAL must have the same vertex count as POSITION.");
            }

            AccessorData tangents = default;
            var hasFoliageData = attributes.TryGetProperty("_SMOKE_FOLIAGE", out var foliageIndexElement);
            var hasTangents = attributes.TryGetProperty("TANGENT", out var tangentIndexElement);
            if (hasFoliageData && (!mat.FoliageCard || hasTangents))
                throw new InvalidDataException("_SMOKE_FOLIAGE requires a foliage card material and a free tangent channel.");
            if (hasFoliageData)
                tangentIndexElement = foliageIndexElement;
            if (hasTangents || hasFoliageData)
            {
                tangents = GetAccessor(accessors, views, tangentIndexElement.GetInt32(), "VEC4", 5126, buffer);
                if (tangents.Count != positions.Count)
                    throw new InvalidDataException("TANGENT must have the same vertex count as POSITION.");
            }

            var positionOffset = positions.Offset;
            var normalOffset = normals.Offset;
            var tangentOffset = tangents.Offset;
            for (var vertex = 0; vertex < positions.Count; vertex++)
            {
                var p = positionOffset + vertex * positions.Stride;
                var position = ReadFloatVector3(buffer, p);
                var r = 1f;
                var g = 1f;
                var b = 1f;
                if (hasColors)
                    (r, g, b) = ReadColor(buffer, colors, vertex);
                var normal = hasNormals
                    ? ReadFloatVector3(buffer, normalOffset + vertex * normals.Stride)
                    : Vector3.Zero;
                if (hasNormals && normal == Vector3.Zero)
                    throw new InvalidDataException("NORMAL contains a zero-length vector.");
                var uv = hasCoordinates ? ReadTextureCoordinate(buffer, coordinates, vertex) : Vector2.Zero;
                var tangent = Vector4.UnitW;
                if (hasFoliageData)
                {
                    var offset = tangentOffset + vertex * tangents.Stride;
                    tangent = new Vector4(ReadFloatVector3(buffer, offset), ReadFloat(buffer, offset + 3 * sizeof(float)));
                }
                else if (hasTangents)
                {
                    var t = tangentOffset + vertex * tangents.Stride;
                    var tx = ReadFloat(buffer, t);
                    var ty = ReadFloat(buffer, t + sizeof(float));
                    var tz = ReadFloat(buffer, t + 2 * sizeof(float));
                    var tw = ReadFloat(buffer, t + 3 * sizeof(float));
                    var tVec = new Vector3(tx, ty, tz);
                    var tLenSq = tVec.LengthSquared();
                    if (tLenSq < 1e-12f)
                    {
                        var axis = MathF.Abs(normal.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
                        var fallback = Vector3.Cross(normal, axis);
                        var fLenSq = fallback.LengthSquared();
                        tVec = fLenSq >= 1e-12f ? fallback / MathF.Sqrt(fLenSq) : Vector3.UnitX;
                    }
                    else
                    {
                        tVec /= MathF.Sqrt(tLenSq);
                    }
                    if (MathF.Abs(MathF.Abs(tw) - 1f) > 1e-3f)
                        throw new InvalidDataException("TANGENT.w handedness must be +1 or -1.");
                    tangent = new Vector4(tVec, tw >= 0f ? 1f : -1f);
                }
                vertices.Add(new MeshVertex(position.X, position.Y, position.Z, r, g, b,
                    normal.X, normal.Y, normal.Z, uv.X, uv.Y, tangent.X, tangent.Y, tangent.Z, tangent.W));
            }

            if (primitiveTargetCount > 0)
            {
                primitiveMorphTargets ??= [];
                var perTarget = ReadPrimitiveMorphTargets(targetsElement, name, positions.Count, accessors, views, buffer);
                primitiveMorphTargets.Add(((int)baseVertex, perTarget));
            }

            if (primitive.TryGetProperty("indices", out var indexElement))
            {
                var indexData = GetAccessor(accessors, views, indexElement.GetInt32(), "SCALAR", null, buffer);
                if (indexData.Count % 3 != 0)
                    throw new InvalidDataException("Triangle-list primitive index count must be divisible by three.");
                CheckIndexBudget(ref indexCount, indexData.Count);
                indices.EnsureCapacity(indices.Count + indexData.Count);
                for (var item = 0; item < indexData.Count; item++)
                {
                    var localIndex = ReadIndex(buffer, indexData.Offset + item * indexData.Stride, indexData.ComponentType);
                    if (localIndex >= positions.Count)
                        throw new InvalidDataException("A primitive index references a vertex outside its POSITION accessor.");
                    indices.Add(checked(baseVertex + localIndex));
                }
            }
            else
            {
                if (positions.Count % 3 != 0)
                    throw new InvalidDataException("Non-indexed triangle-list vertex count must be divisible by three.");
                CheckIndexBudget(ref indexCount, positions.Count);
                indices.EnsureCapacity(indices.Count + positions.Count);
                for (uint index = 0; index < positions.Count; index++)
                    indices.Add(baseVertex + index);
            }
            if (!hasTangents && !hasFoliageData && hasNormals && hasCoordinates && mat.NormalTextureIndex.HasValue)
                GenerateLengyelTangents(vertices, indices, (int)baseVertex, positions.Count, (int)firstIndex, indices.Count);
            if (attributes.TryGetProperty("_SMOKE_SWAY", out var swayIndexElement))
            {
                if (mat.FoliageCard)
                    throw new InvalidDataException("Foliage cards store the limb sway code in _SMOKE_FOLIAGE.z, not in _SMOKE_SWAY.");
                var sway = GetAccessor(accessors, views, swayIndexElement.GetInt32(), "SCALAR", 5126, buffer);
                if (sway.Count != positions.Count)
                    throw new InvalidDataException("_SMOKE_SWAY must have the same vertex count as POSITION.");
                ApplyLimbSway(CollectionsMarshal.AsSpan(vertices).Slice((int)baseVertex, positions.Count), buffer, sway);
            }
            primitives.Add(new MeshPrimitive(firstIndex, checked((uint)indices.Count - firstIndex), materialIndex, hasNormals));
        }

        if (primitives.Count == 0)
            throw new InvalidDataException($"Mesh '{name}' contains no triangle geometry.");

        MorphTargetSet? morphTargets = null;
        var totalTargets = morphTargetCount ?? 0;
        if (defaultMorphWeights is not null && defaultMorphWeights.Length != totalTargets)
            throw new InvalidDataException($"Mesh '{name}' declares {defaultMorphWeights.Length} morph weights, expected {totalTargets}.");
        if (totalTargets > 0 && primitiveMorphTargets is not null)
        {
            var targetArray = new MorphTarget[totalTargets];
            for (var t = 0; t < totalTargets; t++)
            {
                var deltas = new MorphTargetDelta[vertices.Count];
                foreach (var (vertexOffset, perTarget) in primitiveMorphTargets)
                    perTarget[t].CopyTo(deltas, vertexOffset);
                var targetName = targetNames is not null && t < targetNames.Length ? targetNames[t] : $"Target {t}";
                targetArray[t] = MorphTarget.CreateFromOwnedArray(targetName, deltas);
            }
            morphTargets = MorphTargetSet.CreateFromOwnedArrays(vertices.Count, targetArray, defaultMorphWeights);
        }

        return new ImportedMesh(name, vertices.ToArray(), indices.ToArray(), primitives.ToArray(), skinWeights.ToArray(), maximumJoint, morphTargets);
    }

    private static MorphTargetDelta[][] ReadPrimitiveMorphTargets(JsonElement targetsElement, string meshName, int vertexCount,
        JsonElement[] accessors, JsonElement[] views, ReadOnlySpan<byte> buffer)
    {
        var targetCount = targetsElement.GetArrayLength();
        var result = new MorphTargetDelta[targetCount][];
        var targetIndex = 0;
        foreach (var targetElement in targetsElement.EnumerateArray())
        {
            if (targetElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Mesh '{meshName}' morph target {targetIndex} must be an object.");

            AccessorData positionDeltas = default;
            var hasPos = targetElement.TryGetProperty("POSITION", out var posElement);
            if (hasPos)
            {
                positionDeltas = GetAccessor(accessors, views, ReadInt32(posElement, "POSITION"), "VEC3", 5126, buffer);
                if (positionDeltas.Count != vertexCount)
                    throw new InvalidDataException($"Mesh '{meshName}' morph target {targetIndex} POSITION count ({positionDeltas.Count}) must match primitive vertex count ({vertexCount}).");
            }

            AccessorData normalDeltas = default;
            var hasNorm = targetElement.TryGetProperty("NORMAL", out var normElement);
            if (hasNorm)
            {
                normalDeltas = GetAccessor(accessors, views, ReadInt32(normElement, "NORMAL"), "VEC3", 5126, buffer);
                if (normalDeltas.Count != vertexCount)
                    throw new InvalidDataException($"Mesh '{meshName}' morph target {targetIndex} NORMAL count ({normalDeltas.Count}) must match primitive vertex count ({vertexCount}).");
            }

            AccessorData tangentDeltas = default;
            var hasTan = targetElement.TryGetProperty("TANGENT", out var tanElement);
            if (hasTan)
            {
                tangentDeltas = GetAccessor(accessors, views, ReadInt32(tanElement, "TANGENT"), "VEC3", 5126, buffer);
                if (tangentDeltas.Count != vertexCount)
                    throw new InvalidDataException($"Mesh '{meshName}' morph target {targetIndex} TANGENT count ({tangentDeltas.Count}) must match primitive vertex count ({vertexCount}).");
            }

            var deltas = new MorphTargetDelta[vertexCount];
            if (hasPos || hasNorm || hasTan)
            {
                for (var v = 0; v < vertexCount; v++)
                {
                    var dp = hasPos ? ReadFloatVector3(buffer, positionDeltas.Offset + v * positionDeltas.Stride) : Vector3.Zero;
                    var dn = hasNorm ? ReadFloatVector3(buffer, normalDeltas.Offset + v * normalDeltas.Stride) : Vector3.Zero;
                    var dt = hasTan ? ReadFloatVector3(buffer, tangentDeltas.Offset + v * tangentDeltas.Stride) : Vector3.Zero;
                    deltas[v] = new MorphTargetDelta(dp, dn, dt);
                }
            }
            result[targetIndex++] = deltas;
        }
        return result;
    }

    /// <summary>Multiplies the tangent handedness by the <see cref="LimbSway"/> code.</summary>
    private static void ApplyLimbSway(Span<MeshVertex> vertices, ReadOnlySpan<byte> buffer, AccessorData sway)
    {
        for (var index = 0; index < vertices.Length; index++)
        {
            var code = ReadFloat(buffer, sway.Offset + index * sway.Stride);
            if (!LimbSway.IsValidCode(code))
                throw new InvalidDataException($"_SMOKE_SWAY must hold whole numbers from {LimbSway.MinimumCode} to {LimbSway.MaximumCode}.");
            var v = vertices[index];
            vertices[index] = new MeshVertex(v.X, v.Y, v.Z, v.R, v.G, v.B, v.NX, v.NY, v.NZ, v.U, v.V,
                v.TX, v.TY, v.TZ, v.TW < 0f ? -code : code);
        }
    }

    private static void GenerateLengyelTangents(List<MeshVertex> vertices, List<uint> indices,
        int baseVertex, int vertexCount, int firstIndex, int endIndex)
    {
        var tan1 = new Vector3[vertexCount];
        var tan2 = new Vector3[vertexCount];
        for (var i = firstIndex; i + 2 < endIndex; i += 3)
        {
            var i0 = (int)(indices[i] - (uint)baseVertex);
            var i1 = (int)(indices[i + 1] - (uint)baseVertex);
            var i2 = (int)(indices[i + 2] - (uint)baseVertex);
            var v0 = vertices[baseVertex + i0];
            var v1 = vertices[baseVertex + i1];
            var v2 = vertices[baseVertex + i2];
            var e1 = new Vector3(v1.X - v0.X, v1.Y - v0.Y, v1.Z - v0.Z);
            var e2 = new Vector3(v2.X - v0.X, v2.Y - v0.Y, v2.Z - v0.Z);
            var du1 = v1.U - v0.U;
            var dv1 = v1.V - v0.V;
            var du2 = v2.U - v0.U;
            var dv2 = v2.V - v0.V;
            var det = du1 * dv2 - du2 * dv1;
            if (MathF.Abs(det) <= 1e-12f)
                continue;
            var invDet = 1f / det;
            var sdir = (e1 * dv2 - e2 * dv1) * invDet;
            var tdir = (e2 * du1 - e1 * du2) * invDet;
            tan1[i0] += sdir; tan1[i1] += sdir; tan1[i2] += sdir;
            tan2[i0] += tdir; tan2[i1] += tdir; tan2[i2] += tdir;
        }
        for (var i = 0; i < vertexCount; i++)
        {
            var v = vertices[baseVertex + i];
            var n = new Vector3(v.NX, v.NY, v.NZ);
            var nLenSq = n.LengthSquared();
            if (nLenSq < 1e-12f)
                continue;
            n /= MathF.Sqrt(nLenSq);
            var t = tan1[i];
            var ortho = t - n * Vector3.Dot(n, t);
            var lenSq = ortho.LengthSquared();
            if (lenSq < 1e-12f)
                continue;
            ortho /= MathF.Sqrt(lenSq);
            // Match OpenGL-convention glTF normal maps (+Y = -dP/dv) with top-left UV origin.
            var w = Vector3.Dot(Vector3.Cross(n, t), tan2[i]) < 0f ? 1f : -1f;
            vertices[baseVertex + i] = new MeshVertex(v.X, v.Y, v.Z, v.R, v.G, v.B, v.NX, v.NY, v.NZ, v.U, v.V,
                ortho.X, ortho.Y, ortho.Z, w);
        }
    }

    private static void CheckIndexBudget(ref long total, int count)
    {
        total += count;
        if (total > ImportedScene.MaximumIndices)
            throw new InvalidDataException("The scene exceeds the imported index limit.");
    }

    private static MeshMaterial ReadMaterial(JsonElement element, int index, TextureReader textureReader)
    {
        var name = ReadName(element, $"Material {index}");
        var alphaMode = MaterialAlphaMode.Opaque;
        var alphaCutoff = 0.5f;
        if (element.TryGetProperty("alphaMode", out var alphaModeElement))
        {
            switch (alphaModeElement.GetString())
            {
                case "OPAQUE":
                    alphaMode = MaterialAlphaMode.Opaque;
                    break;
                case "MASK":
                    alphaMode = MaterialAlphaMode.Mask;
                    break;
                case "BLEND":
                    alphaMode = MaterialAlphaMode.Blend;
                    break;
                default:
                    throw new InvalidDataException($"Material '{name}' uses an invalid alpha mode '{alphaModeElement}'.");
            }
        }
        if (element.TryGetProperty("alphaCutoff", out var alphaCutoffElement))
        {
            alphaCutoff = ReadFiniteFloat(alphaCutoffElement);
            if (alphaCutoff < 0f)
                throw new InvalidDataException("'alphaCutoff' must be non-negative.");
        }
        var doubleSided = false;
        if (element.TryGetProperty("doubleSided", out var doubleSidedElement))
        {
            doubleSided = doubleSidedElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new InvalidDataException("'doubleSided' must be a boolean.")
            };
        }
        var red = 1f;
        var green = 1f;
        var blue = 1f;
        var alpha = 1f;
        var metallic = 1f;
        var roughness = 1f;
        int? baseColorTexture = null;
        int? metallicRoughnessTexture = null;
        if (element.TryGetProperty("pbrMetallicRoughness", out var pbr))
        {
            if (pbr.TryGetProperty("baseColorTexture", out var textureInfo))
                baseColorTexture = textureReader.ReadTexture(textureInfo, TextureColorSpace.Srgb, "Base-color");
            if (pbr.TryGetProperty("metallicRoughnessTexture", out var mrTextureInfo))
                metallicRoughnessTexture = textureReader.ReadTexture(mrTextureInfo, TextureColorSpace.Linear, "Metallic-roughness");
            if (pbr.TryGetProperty("baseColorFactor", out var color))
            {
                if (color.ValueKind != JsonValueKind.Array || color.GetArrayLength() != 4)
                    throw new InvalidDataException("baseColorFactor must contain four values.");
                red = ReadFactor(color[0], "baseColorFactor");
                green = ReadFactor(color[1], "baseColorFactor");
                blue = ReadFactor(color[2], "baseColorFactor");
                alpha = ReadFactor(color[3], "baseColorFactor");
            }
            if (pbr.TryGetProperty("metallicFactor", out var metallicElement))
                metallic = ReadFactor(metallicElement, "metallicFactor");
            if (pbr.TryGetProperty("roughnessFactor", out var roughnessElement))
                roughness = ReadFactor(roughnessElement, "roughnessFactor");
        }
        int? normalTexture = null;
        var normalScale = 1f;
        if (element.TryGetProperty("normalTexture", out var normalInfo))
        {
            normalTexture = textureReader.ReadTexture(normalInfo, TextureColorSpace.Linear, "Normal");
            if (normalInfo.TryGetProperty("scale", out var scaleElement))
            {
                normalScale = ReadFiniteFloat(scaleElement);
                if (normalScale < 0f)
                    throw new InvalidDataException("'normalTexture.scale' must be non-negative.");
            }
        }
        int? occlusionTexture = null;
        var occlusionStrength = 1f;
        if (element.TryGetProperty("occlusionTexture", out var occlusionInfo))
        {
            occlusionTexture = textureReader.ReadTexture(occlusionInfo, TextureColorSpace.Linear, "Occlusion");
            if (occlusionInfo.TryGetProperty("strength", out var strengthElement))
                occlusionStrength = ReadFactor(strengthElement, "occlusionTexture.strength");
        }
        var emissiveRed = 0f;
        var emissiveGreen = 0f;
        var emissiveBlue = 0f;
        int? emissiveTexture = null;
        if (element.TryGetProperty("emissiveFactor", out var emissive))
        {
            if (emissive.ValueKind != JsonValueKind.Array || emissive.GetArrayLength() != 3)
                throw new InvalidDataException("emissiveFactor must contain three values.");
            emissiveRed = ReadFactor(emissive[0], "emissiveFactor");
            emissiveGreen = ReadFactor(emissive[1], "emissiveFactor");
            emissiveBlue = ReadFactor(emissive[2], "emissiveFactor");
        }
        if (element.TryGetProperty("emissiveTexture", out var emissiveInfo))
            emissiveTexture = textureReader.ReadTexture(emissiveInfo, TextureColorSpace.Srgb, "Emissive");
        var hasExtras = element.TryGetProperty("extras", out var extras) && extras.ValueKind == JsonValueKind.Object;
        var hasSmokeShader = false;
        var shaderPreset = MaterialShaderPreset.StandardPbr;
        if (hasExtras && extras.TryGetProperty("smokeShader", out var shader) && shader.ValueKind == JsonValueKind.String)
        {
            hasSmokeShader = true;
            shaderPreset = shader.GetString() switch
            {
                "water" => MaterialShaderPreset.Water,
                "foliageWind" => MaterialShaderPreset.FoliageWind,
                "unlit" => MaterialShaderPreset.UnlitEmissive,
                _ => MaterialShaderPreset.StandardPbr
            };
        }
        var anisotropy = 0f;
        var subsurface = new SubsurfaceProfile();
        if (element.TryGetProperty("extensions", out var matExtensions) && matExtensions.ValueKind == JsonValueKind.Object)
        {
            if (matExtensions.TryGetProperty("KHR_materials_anisotropy", out var anisotropyExt) && anisotropyExt.ValueKind == JsonValueKind.Object)
                anisotropy = ReadAnisotropy(anisotropyExt);
            if (matExtensions.TryGetProperty("KHR_materials_diffuse_transmission", out var diffuseExt) && diffuseExt.ValueKind == JsonValueKind.Object)
                subsurface = ReadSubsurface(diffuseExt, "diffuseTransmissionFactor", "diffuseTransmissionColorFactor");
            if (!hasSmokeShader && matExtensions.TryGetProperty("KHR_materials_unlit", out var unlitExt) && unlitExt.ValueKind == JsonValueKind.Object)
                shaderPreset = MaterialShaderPreset.UnlitEmissive;
            if (matExtensions.TryGetProperty("KHR_materials_emissive_strength", out var emStrExt) && emStrExt.ValueKind == JsonValueKind.Object)
            {
                var emissiveStrength = 1f;
                if (emStrExt.TryGetProperty("emissiveStrength", out var strengthProp))
                {
                    emissiveStrength = ReadFiniteFloat(strengthProp);
                    if (emissiveStrength < 0f)
                        throw new InvalidDataException("'KHR_materials_emissive_strength.emissiveStrength' must be non-negative.");
                }
                emissiveRed *= emissiveStrength;
                emissiveGreen *= emissiveStrength;
                emissiveBlue *= emissiveStrength;
            }
        }
        if (hasExtras && extras.TryGetProperty("smokeSubsurface", out var subsurfaceExtra))
        {
            if (subsurfaceExtra.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("'smokeSubsurface' must be an object with 'strength' and optional 'color' and 'wrap'.");
            subsurface = ReadSubsurface(subsurfaceExtra, "strength", "color");
            if (subsurfaceExtra.TryGetProperty("wrap", out var wrap))
                subsurface = subsurface with { Wrap = ReadFactor(wrap, "smokeSubsurface.wrap") };
        }
        var foliageCard = hasExtras && extras.TryGetProperty("smokeFoliageCard", out var foliage) && foliage.ValueKind == JsonValueKind.True;
        FoliagePalette? foliagePalette = null;
        if (hasExtras && extras.TryGetProperty("smokeFoliagePalette", out var palette))
        {
            if (!foliageCard || palette.ValueKind != JsonValueKind.Array || palette.GetArrayLength() != 4)
                throw new InvalidDataException("A foliage palette needs a foliage card material and four RGB colors.");
            foliagePalette = new FoliagePalette(ReadVector3(palette[0]), ReadVector3(palette[1]), ReadVector3(palette[2]), ReadVector3(palette[3]))
            {
                VertexShading = extras.TryGetProperty("smokeFoliageVertexShading", out var vertexShading) &&
                    vertexShading.ValueKind == JsonValueKind.True
            };
        }
        var breaksUpTiling = hasExtras && extras.TryGetProperty("smokeBreaksUpTiling", out var breakup) &&
            breakup.ValueKind == JsonValueKind.True;
        return new MeshMaterial(name, red, green, blue, alpha, metallic, roughness)
        {
            BaseColorTextureIndex = baseColorTexture,
            NormalTextureIndex = normalTexture,
            NormalScale = normalScale,
            MetallicRoughnessTextureIndex = metallicRoughnessTexture,
            OcclusionTextureIndex = occlusionTexture,
            OcclusionStrength = occlusionStrength,
            EmissiveTextureIndex = emissiveTexture,
            EmissiveRed = emissiveRed,
            EmissiveGreen = emissiveGreen,
            EmissiveBlue = emissiveBlue,
            AlphaMode = alphaMode,
            AlphaCutoff = alphaCutoff,
            DoubleSided = doubleSided,
            ShaderPreset = shaderPreset,
            FoliageCard = foliageCard,
            FoliageColors = foliagePalette,
            BreaksUpTiling = breaksUpTiling,
            AnisotropyStrength = anisotropy,
            SubsurfaceStrength = subsurface.Strength,
            SubsurfaceColor = subsurface.Color,
            SubsurfaceWrap = subsurface.Wrap
        };
    }

    /// <summary>
    /// The shader stretches highlights along the tangent, or across it for a negative strength. Any other rotation keeps the share
    /// along the closer of the two axes. Anisotropy textures are not read.
    /// </summary>
    private static float ReadAnisotropy(JsonElement extension)
    {
        var strength = extension.TryGetProperty("anisotropyStrength", out var strengthElement)
            ? ReadFactor(strengthElement, "KHR_materials_anisotropy.anisotropyStrength")
            : 0f;
        var rotation = extension.TryGetProperty("anisotropyRotation", out var rotationElement) ? ReadFiniteFloat(rotationElement) : 0f;
        return strength * MathF.Cos(2f * rotation);
    }

    private static SubsurfaceProfile ReadSubsurface(JsonElement source, string strengthName, string colorName)
    {
        var profile = new SubsurfaceProfile();
        if (source.TryGetProperty(strengthName, out var strength))
            profile = profile with { Strength = ReadFactor(strength, strengthName) };
        if (source.TryGetProperty(colorName, out var color))
        {
            if (color.ValueKind != JsonValueKind.Array || color.GetArrayLength() != 3)
                throw new InvalidDataException($"'{colorName}' must contain three values.");
            profile = profile with
            {
                Color = new Vector3(ReadFactor(color[0], colorName), ReadFactor(color[1], colorName), ReadFactor(color[2], colorName))
            };
        }
        return profile;
    }

    private static float ReadFactor(JsonElement element, string property)
    {
        var value = ReadFiniteFloat(element);
        if (value is < 0f or > 1f)
            throw new InvalidDataException($"'{property}' must be in the range [0, 1].");
        return value;
    }

    private static List<ImportedSceneNode> ReadSceneNodes(JsonElement root, JsonElement[] meshes,
        List<int> sourceMeshIndices, Dictionary<int, int> sourceNodeIndices, string name,
        int? requestedSceneIndex, bool allowEmptyMeshes, out string sceneName)
    {
        var sceneNodes = new List<ImportedSceneNode>();
        sceneName = name;
        if (!root.TryGetProperty("scenes", out var scenes))
        {
            if (meshes.Length == 0 && allowEmptyMeshes)
                return sceneNodes;
            // Preserve the first-mesh fallback for GLBs without a scene.
            sourceMeshIndices.Add(0);
            sceneNodes.Add(new ImportedSceneNode(ReadName(meshes[0], name), null, 0, Matrix4x4.Identity));
            return sceneNodes;
        }
        if (scenes.ValueKind != JsonValueKind.Array || scenes.GetArrayLength() == 0)
            throw new InvalidDataException("The GLB scenes property must be a non-empty array when present.");
        if (!root.TryGetProperty("nodes", out var nodesElement) || nodesElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The GLB scenes reference nodes, but the nodes array is missing or invalid.");
        var nodes = ToElementArray(nodesElement);

        var sceneIndex = requestedSceneIndex ?? OptionalInt32(root, "scene", 0);
        if ((uint)sceneIndex >= (uint)scenes.GetArrayLength())
            throw new InvalidDataException("The default scene index is out of range.");
        var scene = scenes[sceneIndex];
        sceneName = ReadName(scene, name);
        var visited = new HashSet<int>();
        var meshIndices = new Dictionary<int, int>();
        if (scene.TryGetProperty("nodes", out var sceneRootNodes))
        {
            if (sceneRootNodes.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The GLB property 'scene.nodes' must be an array.");
            foreach (var rootNode in sceneRootNodes.EnumerateArray())
                VisitNode(ReadInt32(rootNode, "scene.nodes"), null, 1);
        }
        else if (!allowEmptyMeshes)
        {
            throw new InvalidDataException("The GLB is missing the 'nodes' array.");
        }
        return sceneNodes;

        void VisitNode(int nodeIndex, int? parentIndex, int depth)
        {
            if ((uint)nodeIndex >= (uint)nodes.Length)
                throw new InvalidDataException($"Node index {nodeIndex} is out of range.");
            if (!visited.Add(nodeIndex))
                throw new InvalidDataException($"Node {nodeIndex} occurs multiple times in the selected glTF scene.");
            if (depth > 1024)
                throw new InvalidDataException("The glTF node hierarchy exceeds the 1024-level preview limit.");

            var node = nodes[nodeIndex];
            int? meshIndex = null;
            if (node.TryGetProperty("mesh", out var meshElement))
            {
                var sourceIndex = ReadInt32(meshElement, "mesh");
                if ((uint)sourceIndex >= (uint)meshes.Length)
                    throw new InvalidDataException($"Mesh index {sourceIndex} referenced by node {nodeIndex} is out of range.");
                if (!meshIndices.TryGetValue(sourceIndex, out var importedIndex))
                {
                    importedIndex = sourceMeshIndices.Count;
                    meshIndices.Add(sourceIndex, importedIndex);
                    sourceMeshIndices.Add(sourceIndex);
                }
                meshIndex = importedIndex;
            }

            int? sourceSkin = null;
            if (node.TryGetProperty("skin", out var skinElement))
            {
                if (!skinElement.TryGetInt32(out var skinIndex) || skinIndex < 0)
                    throw new InvalidDataException($"Node {nodeIndex} has an invalid skin index.");
                if (meshIndex is null)
                    throw new InvalidDataException($"Node {nodeIndex} references a skin but no mesh.");
                sourceSkin = skinIndex;
            }

            var currentIndex = sceneNodes.Count;
            sourceNodeIndices.Add(nodeIndex, currentIndex);
            var extras = ReadBoundedExtras(node);
            // The source skin index is replaced by the imported skin index once skins are read.
            sceneNodes.Add(new ImportedSceneNode(ReadName(node, $"Node {nodeIndex}"), parentIndex, meshIndex, ReadNodeTransform(node))
            {
                SkinIndex = sourceSkin,
                SourceNodeIndex = nodeIndex,
                Extras = extras
            });
            if (node.TryGetProperty("children", out _))
                foreach (var child in RequiredArray(node, "children").EnumerateArray())
                    VisitNode(ReadInt32(child, "children"), currentIndex, depth + 1);
        }
    }

    internal const int MaximumExtrasProperties = 64;
    internal const int MaximumExtrasStringLength = 512;
    internal const int MaximumExtrasDepth = 2;

    internal static ImportedExtraProperty[] ReadBoundedExtras(JsonElement element)
    {
        if (!element.TryGetProperty("extras", out var extras) || extras.ValueKind != JsonValueKind.Object)
            return [];

        var list = new List<ImportedExtraProperty>();
        CollectExtras(extras, prefix: null, depth: 0, list);
        if (list.Count > 1)
            list.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        return list.Count == 0 ? [] : [.. list];
    }

    private static void CollectExtras(JsonElement obj, string? prefix, int depth, List<ImportedExtraProperty> target)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (target.Count >= MaximumExtrasProperties)
                break;
            if (string.IsNullOrWhiteSpace(property.Name) || property.Name.Length > 128)
                continue;
            var key = prefix is null ? property.Name : $"{prefix}.{property.Name}";
            var value = property.Value;
            switch (value.ValueKind)
            {
                case JsonValueKind.String:
                    if (value.GetString() is { } text && text.Length <= MaximumExtrasStringLength)
                        target.Add(ImportedExtraProperty.FromString(key, text));
                    break;
                case JsonValueKind.Number:
                    if (value.TryGetDouble(out var number) && double.IsFinite(number))
                        target.Add(ImportedExtraProperty.FromNumber(key, number));
                    break;
                case JsonValueKind.True:
                    target.Add(ImportedExtraProperty.FromBoolean(key, true));
                    break;
                case JsonValueKind.False:
                    target.Add(ImportedExtraProperty.FromBoolean(key, false));
                    break;
                case JsonValueKind.Array:
                    if (value.GetArrayLength() == 3 &&
                        value[0].ValueKind == JsonValueKind.Number && value[0].TryGetSingle(out var vx) && float.IsFinite(vx) &&
                        value[1].ValueKind == JsonValueKind.Number && value[1].TryGetSingle(out var vy) && float.IsFinite(vy) &&
                        value[2].ValueKind == JsonValueKind.Number && value[2].TryGetSingle(out var vz) && float.IsFinite(vz))
                    {
                        target.Add(ImportedExtraProperty.FromVector3(key, new Vector3(vx, vy, vz)));
                    }
                    break;
                case JsonValueKind.Object:
                    if (depth + 1 < MaximumExtrasDepth)
                        CollectExtras(value, key, depth + 1, target);
                    break;
            }
        }
    }

    private static string ReadName(JsonElement element, string fallback) =>
        element.TryGetProperty("name", out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } name && !string.IsNullOrWhiteSpace(name) ? name : fallback;

    private static Matrix4x4 ReadNodeTransform(JsonElement node)
    {
        if (node.TryGetProperty("matrix", out var matrixElement))
        {
            if (node.TryGetProperty("translation", out _) || node.TryGetProperty("rotation", out _) || node.TryGetProperty("scale", out _))
                throw new InvalidDataException("A glTF node cannot define both matrix and TRS transforms.");
            if (matrixElement.ValueKind != JsonValueKind.Array || matrixElement.GetArrayLength() != 16)
                throw new InvalidDataException("A glTF node matrix must contain 16 values.");
            Span<float> values = stackalloc float[16];
            var index = 0;
            foreach (var entry in matrixElement.EnumerateArray())
                values[index++] = ReadFiniteFloat(entry);
            return new Matrix4x4(values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7],
                values[8], values[9], values[10], values[11], values[12], values[13], values[14], values[15]);
        }

        var translation = node.TryGetProperty("translation", out var translationElement)
            ? ReadVector3(translationElement)
            : Vector3.Zero;
        var scale = node.TryGetProperty("scale", out var scaleElement)
            ? ReadVector3(scaleElement)
            : Vector3.One;
        var rotation = Quaternion.Identity;
        if (node.TryGetProperty("rotation", out var rotationElement))
        {
            if (rotationElement.ValueKind != JsonValueKind.Array || rotationElement.GetArrayLength() != 4)
                throw new InvalidDataException("A glTF node rotation must contain four values.");
            rotation = new Quaternion(ReadFiniteFloat(rotationElement[0]), ReadFiniteFloat(rotationElement[1]),
                ReadFiniteFloat(rotationElement[2]), ReadFiniteFloat(rotationElement[3]));
            if (rotation.LengthSquared() < 1e-12f)
                throw new InvalidDataException("A glTF node rotation quaternion must have non-zero length.");
            rotation = Quaternion.Normalize(rotation);
        }
        return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(translation);
    }

    private static Vector3 ReadVector3(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 3)
            throw new InvalidDataException("A glTF node translation or scale must contain three values.");
        return new Vector3(ReadFiniteFloat(element[0]), ReadFiniteFloat(element[1]), ReadFiniteFloat(element[2]));
    }

    private static float ReadFiniteFloat(JsonElement element)
    {
        if (!element.TryGetSingle(out var value) || !float.IsFinite(value))
            throw new InvalidDataException("glTF transform values must be finite 32-bit floats.");
        return value;
    }

    private static AccessorData GetAccessor(JsonElement[] accessors, JsonElement[] views, int index, string? expectedType,
        int? expectedComponentType, ReadOnlySpan<byte> buffer, AccessorUse use = AccessorUse.Default)
    {
        if ((uint)index >= (uint)accessors.Length)
            throw new InvalidDataException($"Accessor index {index} is out of range.");
        var accessor = accessors[index];
        if (accessor.TryGetProperty("sparse", out _))
            throw new NotSupportedException("Sparse glTF accessors are not supported by the preview importer.");
        var type = accessor.GetProperty("type").GetString();
        if (expectedType is not null && type != expectedType)
            throw new InvalidDataException($"Accessor {index} must have type {expectedType}.");
        var components = type switch { "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, "MAT4" => 16, _ => 0 };
        if (components == 0)
            throw new NotSupportedException($"Accessor type '{type}' is not supported by the static mesh preview.");
        var componentType = RequiredInt32(accessor, "componentType");
        if (expectedComponentType is not null && componentType != expectedComponentType)
            throw new InvalidDataException($"Accessor {index} has an unsupported component type.");
        var componentSize = componentType switch { 5121 => 1, 5123 => 2, 5125 or 5126 => 4, _ => 0 };
        if (componentSize == 0)
            throw new NotSupportedException($"Accessor component type {componentType} is not supported.");
        var normalized = accessor.TryGetProperty("normalized", out var normalizedElement) && normalizedElement.GetBoolean();
        switch (use)
        {
            case AccessorUse.TextureCoordinate:
                if (!(componentType == 5126 && !normalized || componentType is (5121 or 5123) && normalized))
                    throw new NotSupportedException("TEXCOORD_0 must use float or normalized unsigned byte/short components.");
                break;
            case AccessorUse.Color:
                if (!(componentType == 5126 && !normalized || componentType is (5121 or 5123) && normalized))
                    throw new NotSupportedException("COLOR_0 must use float or normalized unsigned byte/short components.");
                break;
            case AccessorUse.Joints:
                if (componentType is not (5121 or 5123) || normalized)
                    throw new NotSupportedException("JOINTS_0 must use unnormalized unsigned byte or short components.");
                break;
            case AccessorUse.Weights:
                if (!(componentType == 5126 && !normalized || componentType is (5121 or 5123) && normalized))
                    throw new NotSupportedException("WEIGHTS_0 must use float or normalized unsigned byte/short components.");
                break;
            default:
                if (normalized)
                    throw new NotSupportedException("Normalized mesh attributes are not supported by the static preview importer.");
                break;
        }
        if (!accessor.TryGetProperty("bufferView", out var viewElement))
            throw new NotSupportedException("Accessors without a bufferView are not supported.");
        var viewIndex = ReadInt32(viewElement, "bufferView");
        if ((uint)viewIndex >= (uint)views.Length)
            throw new InvalidDataException($"Buffer view index {viewIndex} is out of range.");
        var view = views[viewIndex];
        if (RequiredInt32(view, "buffer") != 0)
            throw new NotSupportedException("Only buffer zero in the GLB BIN chunk is supported.");
        var viewOffset = OptionalInt32(view, "byteOffset", 0);
        var viewLength = RequiredInt32(view, "byteLength");
        var accessorOffset = OptionalInt32(accessor, "byteOffset", 0);
        var elementSize = checked(componentSize * components);
        var stride = OptionalInt32(view, "byteStride", elementSize);
        var count = RequiredInt32(accessor, "count");
        if (count <= 0 || stride < elementSize || stride > 252 || stride % componentSize != 0 ||
            accessorOffset < 0 || viewOffset < 0 || viewLength < 0 ||
            accessorOffset % componentSize != 0 || (viewOffset + (long)accessorOffset) % componentSize != 0)
            throw new InvalidDataException($"Accessor {index} has invalid count, stride, or offsets.");
        if (components == 1 && view.TryGetProperty("byteStride", out _))
            throw new NotSupportedException("Interleaved index accessors are not supported by the preview importer.");
        var start = checked((long)viewOffset + accessorOffset);
        var end = checked(start + (long)(count - 1) * stride + elementSize);
        var viewEnd = (long)viewOffset + viewLength;
        if (viewEnd > buffer.Length || end > viewEnd)
            throw new InvalidDataException($"Accessor {index} exceeds its buffer view.");
        return new AccessorData(count, checked((int)start), stride, components, componentType);
    }

    private static uint ReadIndex(ReadOnlySpan<byte> data, int offset, int componentType) => componentType switch
    {
        5121 => data[offset],
        5123 => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]),
        5125 => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]),
        _ => throw new NotSupportedException("Mesh indices must use unsigned byte, short, or int components.")
    };

    private static float ReadFloat(ReadOnlySpan<byte> data, int offset)
    {
        var value = BinaryPrimitives.ReadSingleLittleEndian(data[offset..]);
        if (!float.IsFinite(value))
            throw new InvalidDataException("Mesh attributes must contain finite floating-point values.");
        return value;
    }

    private static Vector3 ReadFloatVector3(ReadOnlySpan<byte> data, int offset) =>
        new(ReadFloat(data, offset), ReadFloat(data, offset + sizeof(float)), ReadFloat(data, offset + 2 * sizeof(float)));

    // glTF COLOR_0 is linear RGB(A); normalized integers decode as value / max. Vertices have no alpha channel, so VEC4 alpha is ignored.
    private static (float R, float G, float B) ReadColor(ReadOnlySpan<byte> buffer, AccessorData accessor, int vertex)
    {
        var offset = accessor.Offset + vertex * accessor.Stride;
        return accessor.ComponentType switch
        {
            5121 => (buffer[offset] / 255f, buffer[offset + 1] / 255f, buffer[offset + 2] / 255f),
            5123 => (BinaryPrimitives.ReadUInt16LittleEndian(buffer[offset..]) / 65535f,
                BinaryPrimitives.ReadUInt16LittleEndian(buffer[(offset + sizeof(ushort))..]) / 65535f,
                BinaryPrimitives.ReadUInt16LittleEndian(buffer[(offset + 2 * sizeof(ushort))..]) / 65535f),
            _ => (ReadFloat(buffer, offset), ReadFloat(buffer, offset + sizeof(float)), ReadFloat(buffer, offset + 2 * sizeof(float)))
        };
    }

    private static Vector2 ReadTextureCoordinate(ReadOnlySpan<byte> buffer, AccessorData accessor, int vertex)
    {
        var offset = accessor.Offset + vertex * accessor.Stride;
        return accessor.ComponentType switch
        {
            5121 => new Vector2(buffer[offset] / 255f, buffer[offset + 1] / 255f),
            5123 => new Vector2(BinaryPrimitives.ReadUInt16LittleEndian(buffer[offset..]) / 65535f,
                BinaryPrimitives.ReadUInt16LittleEndian(buffer[(offset + sizeof(ushort))..]) / 65535f),
            _ => new Vector2(ReadFloat(buffer, offset), ReadFloat(buffer, offset + sizeof(float)))
        };
    }

    private static JsonElement RequiredArray(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"The GLB is missing the '{property}' array.");
        return value;
    }

    private static int RequiredInt32(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var value) && value.TryGetInt32(out var result)
            ? result
            : throw new InvalidDataException($"The GLB property '{property}' must be a 32-bit integer.");

    private static int OptionalInt32(JsonElement parent, string property, int defaultValue) =>
        parent.TryGetProperty(property, out var value) ? ReadInt32(value, property) : defaultValue;

    private static int ReadInt32(JsonElement element, string property) =>
        element.TryGetInt32(out var result)
            ? result
            : throw new InvalidDataException($"The GLB property '{property}' must be a 32-bit integer.");

    private static JsonElement[] ToElementArray(JsonElement array)
    {
        var items = new JsonElement[array.GetArrayLength()];
        var index = 0;
        foreach (var item in array.EnumerateArray())
            items[index++] = item;
        return items;
    }
}
