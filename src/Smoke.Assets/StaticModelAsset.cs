using Smoke.Core;
using Smoke.Graphics.Abstractions;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Assets;

/// <summary>A static model projection and its material texture bindings.</summary>
public sealed record StaticModelAsset(MeshData Mesh, RgbaTextureImage[] Images, MeshTexture[] Textures)
{
    public const string CookedExtension = ".smasset";
    public const int LegacyCookedVersion = 1;
    public const int CookedVersion = 2;

    /// <summary>Cooked file-name tag; bumped whenever a cook adds data so older cooked copies are not reused.</summary>
    public const string CookedLayoutTag = "c5";
    private const float DefaultLod1ScreenSize = 0.25f;
    private const float DefaultLod2ScreenSize = 0.08f;
    private const string ColliderEntryName = "colliders.bin";
    private const int MaximumColliders = 4096;
    internal const int MaximumMetadataBytes = 16 * 1024 * 1024;
    private const int MaximumTextureBytes = 256 * 1024 * 1024;

    // Zip entries default to the current time, which would make identical cooks differ. 1980 is the zip minimum, and
    // the format stores these clock fields as given, without a time zone conversion.
    private static readonly DateTimeOffset CookedEntryTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Optional mid-distance LOD1 mesh when authored with explicit <c>_LOD1</c> suffixes.</summary>
    public MeshData? Lod1Mesh { get; init; }

    /// <summary>Optional far-distance LOD2 mesh when authored with explicit <c>_LOD2</c> suffixes.</summary>
    public MeshData? Lod2Mesh { get; init; }

    /// <summary>The level is drawn below this size, in (0, 1]: the diameter of the mesh as a fraction of the view height.</summary>
    public float Lod1ScreenSize { get; init; } = DefaultLod1ScreenSize;

    /// <inheritdoc cref="Lod1ScreenSize"/>
    public float Lod2ScreenSize { get; init; } = DefaultLod2ScreenSize;

    /// <summary>
    /// Authored <c>COL_*</c> boxes in model space (walls, floors, stairs, doorway jambs). Empty for models cooked
    /// before colliders were stored or authored without any.
    /// </summary>
    public ReadOnlyMemory<StaticModelCollider> Colliders { get; init; } = ReadOnlyMemory<StaticModelCollider>.Empty;

    /// <summary>
    /// Authored <c>Socket_*</c> attachment and emitter transforms in model space (e.g. optical centers, belt emitter).
    /// </summary>
    public ReadOnlyMemory<StaticModelSocket> Sockets { get; init; } = ReadOnlyMemory<StaticModelSocket>.Empty;

    /// <summary>Finds an authored socket by exact name (case-sensitive).</summary>
    public bool TryFindSocket(string name, out StaticModelSocket socket)
    {
        var span = Sockets.Span;
        for (var i = 0; i < span.Length; i++)
        {
            if (string.Equals(span[i].Name, name, StringComparison.Ordinal))
            {
                socket = span[i];
                return true;
            }
        }
        socket = default;
        return false;
    }

    public static StaticModelAsset Load(string path)
    {
        if (Path.GetExtension(path).Equals(CookedExtension, StringComparison.OrdinalIgnoreCase))
            return LoadCooked(path);
        if (Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Loading .glb files requires Smoke.Assets.Authoring (StaticModelAuthoring.LoadGlb).");
        throw new NotSupportedException($"Unsupported static model '{path}'.");
    }

    /// <summary>Loads a cooked <c>.smasset</c> model without referencing GLB or PNG importers.</summary>
    public static StaticModelAsset LoadCooked(string path) => ReadCooked(path, null);

    /// <summary>
    /// Loads a cooked model of a world, reusing the textures that earlier calls with the same dictionary read. The keys are
    /// content hashes. Drop a texture by removing it, and do not share the dictionary between threads.
    /// </summary>
    public static StaticModelAsset LoadCooked(string path, IDictionary<string, RgbaTextureImage> sharedTextures)
    {
        ArgumentNullException.ThrowIfNull(sharedTextures);
        return ReadCooked(path, sharedTextures);
    }

    internal static StaticModelAsset FromImportedScene(ImportedScene scene, IImageDecoder decoder)
    {
        var staticScene = new StaticScene(scene);
        var colliders = ExtractColliders(scene);
        var sockets = ExtractSockets(scene);
        return new StaticModelAsset(
            staticScene.CreatePreviewMesh(),
            decoder.DecodeAll(scene.Images.Span),
            scene.Textures.ToArray())
        {
            Lod1Mesh = staticScene.CreateLodMesh(AssetLodLevel.Lod1),
            Lod2Mesh = staticScene.CreateLodMesh(AssetLodLevel.Lod2),
            Colliders = colliders,
            Sockets = sockets
        };
    }

    /// <summary>Extracts authored <c>Socket_*</c> nodes in model space without decoding textures.</summary>
    public static StaticModelSocket[] ExtractSockets(ImportedScene scene)
    {
        var nodes = scene.Nodes.Span;
        var worldMatrices = AssetExtractionHelpers.ComputeWorldMatrices(nodes);
        List<StaticModelSocket>? sockets = null;
        for (var nodeIndex = 0; nodeIndex < nodes.Length; nodeIndex++)
        {
            var name = nodes[nodeIndex].Name;
            if (string.IsNullOrEmpty(name) || !name.StartsWith("Socket_", StringComparison.Ordinal))
                continue;
            var matrix = worldMatrices[nodeIndex];
            var position = matrix.Translation;
            var rotation = Quaternion.Identity;
            if (Matrix4x4.Decompose(matrix, out _, out var decomposedRot, out var decomposedPos) &&
                float.IsFinite(decomposedRot.X) && float.IsFinite(decomposedRot.Y) &&
                float.IsFinite(decomposedRot.Z) && float.IsFinite(decomposedRot.W) &&
                decomposedRot.LengthSquared() > 1e-8f)
            {
                position = decomposedPos;
                rotation = Quaternion.Normalize(decomposedRot);
            }
            sockets ??= [];
            sockets.Add(new StaticModelSocket(name, position, rotation));
        }
        return sockets is null ? [] : [.. sockets];
    }

    /// <summary>Projects the authored collider meshes without decoding the asset's textures.</summary>
    public static StaticModelCollider[] ExtractColliders(ImportedScene scene)
    {
        var nodes = scene.Nodes.Span;
        var meshes = scene.Meshes.Span;
        var worldMatrices = AssetExtractionHelpers.ComputeWorldMatrices(nodes);
        var colliders = new List<StaticModelCollider>();
        for (var nodeIndex = 0; nodeIndex < nodes.Length; nodeIndex++)
        {
            if (nodes[nodeIndex].MeshIndex is not int meshIndex)
                continue;
            var mesh = meshes[meshIndex];
            if (!AssetExtractionHelpers.IsColliderName(nodes[nodeIndex].Name, mesh.Name) || mesh.Vertices.Length == 0)
                continue;
            var box = AssetExtractionHelpers.ExtractColliderBox(nodes[nodeIndex].Name, nodeIndex, meshIndex, mesh, worldMatrices[nodeIndex]);
            colliders.Add(new StaticModelCollider(box.LocalCenter, box.Size, box.LocalOrientation));
        }

        return [.. colliders];
    }

    /// <summary>Selects a GPU block-compressed format appropriate for the material slots referencing <paramref name="imageIndex"/>.</summary>
    public static TexturePixelFormat SelectGpuTextureFormat(
        int imageIndex,
        ReadOnlySpan<MeshMaterial> materials,
        ReadOnlySpan<MeshTexture> textures,
        RgbaTextureImage image)
    {
        if (image.PixelFormat != TexturePixelFormat.Rgba8)
            return image.PixelFormat;
        if (image.Width < 4 || image.Height < 4)
            return TexturePixelFormat.Rgba8;

        var usedAlphaMask = false;
        var usedColor = false;
        var usedNormal = false;
        var usedMetallicRoughness = false;
        var usedOcclusion = false;

        foreach (ref readonly var material in materials)
        {
            if (ReferencesImage(material.BaseColorTextureIndex, imageIndex, textures))
            {
                usedColor = true;
                // Alpha-tested colour keeps its alpha channel.
                if (material.AlphaMode != MaterialAlphaMode.Opaque)
                    usedAlphaMask = true;
            }
            // The control map holds layer indices that block compression would corrupt: keep it RGBA8. (The layer arrays are
            // cooked to BC3 before this is asked, by CompressLayeredArray.)
            if (ReferencesImage(material.SplatAlbedoTextureIndex, imageIndex, textures) ||
                ReferencesImage(material.SplatNormalTextureIndex, imageIndex, textures) ||
                ReferencesImage(material.SplatControlTextureIndex, imageIndex, textures))
                usedAlphaMask = true;
            if (ReferencesImage(material.EmissiveTextureIndex, imageIndex, textures))
                usedColor = true;
            if (ReferencesImage(material.NormalTextureIndex, imageIndex, textures))
                usedNormal = true;
            if (ReferencesImage(material.MetallicRoughnessTextureIndex, imageIndex, textures))
                usedMetallicRoughness = true;
            if (ReferencesImage(material.OcclusionTextureIndex, imageIndex, textures))
                usedOcclusion = true;
        }

        if (usedAlphaMask)
            return TexturePixelFormat.Rgba8;
        if (usedNormal && !usedColor && !usedMetallicRoughness && !usedOcclusion)
            return TexturePixelFormat.Bc5Rg;
        if (usedOcclusion && !usedColor && !usedMetallicRoughness && !usedNormal)
            return TexturePixelFormat.Bc4R;
        return TexturePixelFormat.Bc1Rgba;

        static bool ReferencesImage(int? textureIndex, int targetImageIndex, ReadOnlySpan<MeshTexture> texList) =>
            textureIndex is int idx && (uint)idx < (uint)texList.Length && texList[idx].ImageIndex == targetImageIndex;
    }

    private static bool IsSplatArrayData(int imageIndex, ReadOnlySpan<MeshMaterial> materials, ReadOnlySpan<MeshTexture> textures)
    {
        foreach (ref readonly var material in materials)
        {
            if (Matches(material.SplatAlbedoTextureIndex, imageIndex, textures) ||
                Matches(material.SplatNormalTextureIndex, imageIndex, textures) ||
                Matches(material.SplatControlTextureIndex, imageIndex, textures))
                return true;
        }
        return false;

        static bool Matches(int? textureIndex, int targetImageIndex, ReadOnlySpan<MeshTexture> texList) =>
            textureIndex is int idx && (uint)idx < (uint)texList.Length && texList[idx].ImageIndex == targetImageIndex;
    }

    /// <summary>Cutoff of the first alpha-tested material whose base color samples the image, or null.</summary>
    private static float? AlphaTestCutoff(int imageIndex, ReadOnlySpan<MeshMaterial> materials, ReadOnlySpan<MeshTexture> textures)
    {
        foreach (ref readonly var material in materials)
        {
            if (material.AlphaMode == MaterialAlphaMode.Mask && material.BaseColorTextureIndex is int index &&
                (uint)index < (uint)textures.Length && textures[index].ImageIndex == imageIndex)
                return material.AlphaCutoff;
        }
        return null;
    }

    /// <summary>Returns a copy of this model with RGBA8 textures cooked into BC1/BC4/BC5 mip-chains for GPU upload.</summary>
    public StaticModelAsset CompressTexturesForGpu(bool generateMipmaps = true)
    {
        if (Images.Length == 0)
            return this;

        var compressed = new RgbaTextureImage[Images.Length];
        var images = Images;
        var materials = Mesh.Materials;
        var textures = Textures;
        // Images cook independently, so a model's textures are cooked on the thread pool.
        Parallel.For(0, images.Length, i =>
        {
            var source = images[i];
            if (source.PixelFormat != TexturePixelFormat.Rgba8)
            {
                compressed[i] = source;
                return;
            }
            if (source.LayerCount > 1)
            {
                // Layered images (the terrain's layer arrays) are cooked layer by layer into BC3, mip-major like the source.
                compressed[i] = CompressLayeredArray(source, generateMipmaps);
                return;
            }
            if (IsSplatArrayData(i, materials.Span, textures))
            {
                // The control map must stay byte-exact at level 0.
                compressed[i] = source;
                return;
            }
            var format = SelectGpuTextureFormat(i, materials.Span, textures, source);
            compressed[i] = CookedTexture.CookFromRgba(source, generateMipmaps, format,
                AlphaTestCutoff(i, materials.Span, textures)).ToGpuImage();
        });

        return this with { Images = compressed };
    }

    /// <summary>
    /// Cooks an RGBA8 array into BC3 with a mip chain per layer, keeping the mip-major layer layout the renderer uploads. The
    /// terrain's albedo array carries colour with the layer height in alpha, and its normal array is packed for BC3
    /// (roughness in R, normal Y in G, normal X in A, the DXT5nm layout), so alpha keeps eight levels where it matters.
    /// </summary>
    public static RgbaTextureImage CompressLayeredArray(in RgbaTextureImage source, bool generateMipmaps = true)
    {
        var width = source.Width;
        var height = source.Height;
        var layers = source.LayerCount;
        var layerBytes = checked(width * height * 4);
        if (source.PixelFormat != TexturePixelFormat.Rgba8 || width < 4 || height < 4 || source.MipCount != 1 ||
            source.Pixels.Length != checked(layerBytes * layers))
            return source;

        var pixels = source.Pixels;
        var colorSpace = source.ColorSpace;
        var cooked = new RgbaTextureImage[layers];
        Parallel.For(0, layers, layer =>
        {
            var slice = new RgbaTextureImage(width, height, pixels.Slice(layer * layerBytes, layerBytes), colorSpace);
            cooked[layer] = CookedTexture.CookFromRgba(slice, generateMipmaps, TexturePixelFormat.Bc3Rgba).ToGpuImage();
        });

        var mipCount = cooked[0].MipCount;
        var data = new byte[checked(RgbaTextureImage.GetMipChainByteSize(width, height, mipCount, TexturePixelFormat.Bc3Rgba) * layers)];
        var written = 0;
        var read = 0;
        var mipWidth = width;
        var mipHeight = height;
        for (var level = 0; level < mipCount; level++)
        {
            var size = RgbaTextureImage.GetMipByteSize(mipWidth, mipHeight, TexturePixelFormat.Bc3Rgba);
            for (var layer = 0; layer < layers; layer++)
            {
                cooked[layer].Pixels.Span.Slice(read, size).CopyTo(data.AsSpan(written, size));
                written += size;
            }
            read += size;
            mipWidth = Math.Max(1, mipWidth >> 1);
            mipHeight = Math.Max(1, mipHeight >> 1);
        }
        return new RgbaTextureImage(width, height, data, colorSpace)
        {
            PixelFormat = TexturePixelFormat.Bc3Rgba,
            MipCount = mipCount,
            LayerCount = layers
        };
    }

    /// <summary>Writes a cooked <c>.smasset</c>. Images that are already cooked, such as those of a loaded model, are stored as they are.</summary>
    public Task WriteCookedAsync(string path, CancellationToken cancellationToken, bool compressTextures = false)
    {
        return AtomicFile.ReplaceAsync(path, (stream, token) =>
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            WriteEntries(archive, compressTextures, token);
            return Task.CompletedTask;
        }, cancellationToken: cancellationToken);
    }

    /// <summary>Writes the entries of a cooked model, which a cooked character also contains.</summary>
    internal void WriteEntries(ZipArchive archive, bool compressTextures, CancellationToken cancellationToken) =>
        WriteEntries(archive, index =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return CookImage(in Images[index], GetCookedFormat(index, compressTextures));
        });

    /// <summary>Writes a model of a cooked world, with its textures in <paramref name="store"/>, and returns their hashes.</summary>
    internal async Task<string[]> WriteCookedAsync(string path, bool compressTextures, CookedTextureStore store,
        CancellationToken cancellationToken)
    {
        var hashes = new string[Images.Length];
        for (var i = 0; i < hashes.Length; i++)
            hashes[i] = await store.AddAsync(Images[i], GetCookedFormat(i, compressTextures), cancellationToken).ConfigureAwait(false);
        await AtomicFile.ReplaceAsync(path, (stream, _) =>
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            WriteEntries(archive, null, hashes);
            return Task.CompletedTask;
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        return hashes;
    }

    private TexturePixelFormat GetCookedFormat(int index, bool compressTextures)
    {
        ref readonly var image = ref Images[index];
        return image.PixelFormat == TexturePixelFormat.Rgba8 && image.MipCount == 1 && compressTextures
            ? SelectGpuTextureFormat(index, Mesh.Materials.Span, Textures, image)
            : image.PixelFormat;
    }

    /// <summary>Keeps an image that is already cooked as it is.</summary>
    internal static CookedTexture CookImage(in RgbaTextureImage image, TexturePixelFormat format) =>
        image.PixelFormat != TexturePixelFormat.Rgba8 || image.MipCount > 1
            ? CookedTexture.FromGpuImage(in image)
            : CookedTexture.CookFromRgba(image, generateMipmaps: true, format: format);

    /// <summary>Stores the textures in the archive, or only their hashes when <paramref name="textureHashes"/> is set.</summary>
    private void WriteEntries(ZipArchive archive, Func<int, CookedTexture>? cookImage, string[]? textureHashes = null)
    {
        using (var metadata = CreateEntry(archive, "model.json", CompressionLevel.Fastest))
            JsonSerializer.Serialize(metadata, CreateCookedMetadata(Mesh.Name, textureHashes), AssetJsonContext.Default.CookedModelMetadata);
        WriteArray(archive, "vertices.bin", Mesh.Vertices.Span);
        WriteArray(archive, "indices.bin", Mesh.Indices.Span);
        if (!Colliders.IsEmpty)
            WriteArray(archive, ColliderEntryName, Colliders.Span);
        if (Lod1Mesh is { } lod1)
        {
            WriteArray(archive, "lod1.vertices.bin", lod1.Vertices.Span);
            WriteArray(archive, "lod1.indices.bin", lod1.Indices.Span);
        }
        if (Lod2Mesh is { } lod2)
        {
            WriteArray(archive, "lod2.vertices.bin", lod2.Vertices.Span);
            WriteArray(archive, "lod2.indices.bin", lod2.Indices.Span);
        }
        for (var index = 0; cookImage is not null && index < Images.Length; index++)
        {
            var cooked = cookImage(index);
            using var texture = CreateEntry(archive, $"textures/{index}.smkt", CompressionLevel.NoCompression);
            cooked.Write(texture);
        }
    }

    /// <summary>
    /// Synchronously writes a cooked <c>.smasset</c> using the model's already-compressed GPU images without re-cooking them.
    /// Intended for local disk caching after <see cref="CompressTexturesForGpu"/>.
    /// </summary>
    public void WriteCookedPrecompressed(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
                WriteEntries(archive, index => CookedTexture.FromGpuImage(in Images[index]));
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { }
            throw;
        }
    }

    /// <summary>Hashes everything of a decoded image that reaches its cooked texture.</summary>
    internal static string ComputeImageHash(in RgbaTextureImage image)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[6 * sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, image.Width);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], image.Height);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], (int)image.ColorSpace);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], (int)image.PixelFormat);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], image.MipCount);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], image.LayerCount);
        hasher.AppendData(header);
        hasher.AppendData(image.Pixels.Span);
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Name of the cooked file for this model under <paramref name="recipe"/>. It hashes the same metadata the file
    /// stores, so a new field cannot be forgotten. The mesh name is excluded so that renames keep deduplication.
    /// </summary>
    internal string ComputeCookedContentHash(string recipe, ReadOnlySpan<string> imageHashes)
    {
        if (imageHashes.Length != Images.Length)
            throw new ArgumentException("One hash per image is required.", nameof(imageHashes));

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendSection(hasher, Encoding.UTF8.GetBytes(recipe));
        AppendSection(hasher, JsonSerializer.SerializeToUtf8Bytes(CreateCookedMetadata(string.Empty),
            AssetJsonContext.Default.CookedModelMetadata));
        AppendSection(hasher, MemoryMarshal.AsBytes(Mesh.Vertices.Span));
        AppendSection(hasher, MemoryMarshal.AsBytes(Mesh.Indices.Span));
        AppendSection(hasher, MemoryMarshal.AsBytes(Colliders.Span));
        AppendMesh(hasher, Lod1Mesh);
        AppendMesh(hasher, Lod2Mesh);
        foreach (var imageHash in imageHashes)
            AppendSection(hasher, Encoding.UTF8.GetBytes(imageHash));

        Span<byte> hash = stackalloc byte[32];
        hasher.GetHashAndReset(hash);
        return Convert.ToHexString(hash[..8]).ToLowerInvariant();

        static void AppendMesh(IncrementalHash hasher, MeshData? mesh)
        {
            if (mesh is null)
            {
                // A length no real section has, so an absent LOD differs from an empty one.
                AppendLength(hasher, -1);
                AppendLength(hasher, -1);
                return;
            }
            AppendSection(hasher, MemoryMarshal.AsBytes(mesh.Vertices.Span));
            AppendSection(hasher, MemoryMarshal.AsBytes(mesh.Indices.Span));
        }

        static void AppendSection(IncrementalHash hasher, ReadOnlySpan<byte> data)
        {
            AppendLength(hasher, data.Length);
            hasher.AppendData(data);
        }

        static void AppendLength(IncrementalHash hasher, int length)
        {
            Span<byte> bytes = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, length);
            hasher.AppendData(bytes);
        }
    }

    private CookedModelMetadata CreateCookedMetadata(string name, string[]? textureHashes = null) => new(CookedVersion, name,
        Mesh.Primitives.ToArray(), Mesh.Materials.ToArray(), Textures, Images.Length,
        Lod1Mesh?.Primitives.ToArray(), Lod2Mesh?.Primitives.ToArray(),
        Sockets.IsEmpty ? null : CookedSocketEntry.FromSockets(Sockets.Span), textureHashes,
        Lod1Mesh is null ? null : Lod1ScreenSize, Lod2Mesh is null ? null : Lod2ScreenSize);

    internal static Stream CreateEntry(ZipArchive archive, string name, CompressionLevel compressionLevel)
    {
        var entry = archive.CreateEntry(name, compressionLevel);
        entry.LastWriteTime = CookedEntryTime;
        return entry.Open();
    }

    private static StaticModelAsset ReadCooked(string path, IDictionary<string, RgbaTextureImage>? sharedTextures)
    {
        using var archive = ZipFile.OpenRead(path);
        return ReadEntries(archive, path, sharedTextures);
    }

    private static RgbaTextureImage ReadSharedTexture(string path, string hash)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException($"Cooked texture '{path}' was not found.", path);
        if (info.Length > MaximumTextureBytes)
            throw new InvalidDataException($"Cooked texture '{path}' is too large.");
        var bytes = File.ReadAllBytes(path);
        if (CookedTextureStore.ComputeHash(bytes) != hash)
            throw new InvalidDataException($"Cooked texture '{path}' is damaged.");
        return CookedTexture.Read(bytes).ToGpuImage() with { IsShared = true };
    }

    /// <summary>Reads what <see cref="WriteEntries(ZipArchive, bool, CancellationToken)"/> wrote.</summary>
    internal static StaticModelAsset ReadEntries(ZipArchive archive, string? path = null,
        IDictionary<string, RgbaTextureImage>? sharedTextures = null)
    {
        using var metadata = GetEntry(archive, "model.json", MaximumMetadataBytes).Open();
        var model = JsonSerializer.Deserialize(metadata, AssetJsonContext.Default.CookedModelMetadata);
        if (model is not { Version: LegacyCookedVersion or CookedVersion, Primitives: not null, Materials: not null, Textures: not null, ImageCount: >= 0 and <= 4096 })
            throw new InvalidDataException("The cooked model has missing or unsupported metadata.");
        if (model.TextureHashes is { } stored && (path is null || stored.Length != model.ImageCount))
            throw new InvalidDataException("The cooked model has invalid texture references.");

        var vertices = ReadArray<MeshVertex>(archive, "vertices.bin", ImportedScene.MaximumVertices, model.Version);
        var indices = ReadArray<uint>(archive, "indices.bin", ImportedScene.MaximumIndices, model.Version);
        var mesh = MeshData.CreateFromOwnedArrays(model.Name, vertices, indices, model.Primitives, model.Materials);
        var images = new RgbaTextureImage[model.ImageCount];
        var remainingBytes = MaximumTextureBytes;
        for (var index = 0; index < images.Length; index++)
        {
            if (model.TextureHashes is { } hashes)
            {
                var hash = hashes[index];
                var texturePath = CookedTextureStore.GetPath(path!, hash);
                if (sharedTextures is null || !sharedTextures.TryGetValue(hash, out images[index]))
                {
                    images[index] = ReadSharedTexture(texturePath, hash);
                    sharedTextures?.Add(hash, images[index]);
                }
                continue;
            }
            var entry = GetEntry(archive, $"textures/{index}.smkt", remainingBytes);
            var bytes = new byte[(int)entry.Length];
            using var source = entry.Open();
            source.ReadExactly(bytes);
            images[index] = CookedTexture.Read(bytes).ToGpuImage();
            remainingBytes -= bytes.Length;
        }
        foreach (var texture in model.Textures)
            if ((uint)texture.ImageIndex >= (uint)images.Length)
                throw new InvalidDataException("A cooked texture references an unknown image.");
        foreach (var material in mesh.Materials.Span)
        {
            ValidateTexture(material.BaseColorTextureIndex);
            ValidateTexture(material.NormalTextureIndex);
            ValidateTexture(material.MetallicRoughnessTextureIndex);
            ValidateTexture(material.OcclusionTextureIndex);
            ValidateTexture(material.EmissiveTextureIndex);
        }
        MeshData? lod1Mesh = null;
        if (model.Lod1Primitives is { Length: > 0 } lod1Prims && archive.GetEntry("lod1.vertices.bin") is not null)
        {
            var lod1Verts = ReadArray<MeshVertex>(archive, "lod1.vertices.bin", ImportedScene.MaximumVertices, model.Version);
            var lod1Indices = ReadArray<uint>(archive, "lod1.indices.bin", ImportedScene.MaximumIndices, model.Version);
            lod1Mesh = MeshData.CreateFromOwnedArrays($"{model.Name}_LOD1", lod1Verts, lod1Indices, lod1Prims, model.Materials);
        }

        MeshData? lod2Mesh = null;
        if (model.Lod2Primitives is { Length: > 0 } lod2Prims && archive.GetEntry("lod2.vertices.bin") is not null)
        {
            var lod2Verts = ReadArray<MeshVertex>(archive, "lod2.vertices.bin", ImportedScene.MaximumVertices, model.Version);
            var lod2Indices = ReadArray<uint>(archive, "lod2.indices.bin", ImportedScene.MaximumIndices, model.Version);
            lod2Mesh = MeshData.CreateFromOwnedArrays($"{model.Name}_LOD2", lod2Verts, lod2Indices, lod2Prims, model.Materials);
        }

        var colliders = archive.GetEntry(ColliderEntryName) is null
            ? []
            : ReadArray<StaticModelCollider>(archive, ColliderEntryName, MaximumColliders, model.Version);

        // Files from before the sizes were stored have none.
        var (lod1Size, lod2Size) = (model.Lod1ScreenSize ?? DefaultLod1ScreenSize, model.Lod2ScreenSize ?? DefaultLod2ScreenSize);
        if (lod1Size is not (> 0f and <= 1f) || lod2Size is not (> 0f and <= 1f) || (lod1Mesh is not null && lod2Mesh is not null && lod2Size >= lod1Size))
            throw new InvalidDataException("The cooked model has invalid level of detail sizes.");

        return new StaticModelAsset(mesh, images, model.Textures)
        {
            Lod1Mesh = lod1Mesh,
            Lod2Mesh = lod2Mesh,
            Lod1ScreenSize = lod1Size,
            Lod2ScreenSize = lod2Size,
            Colliders = colliders,
            Sockets = model.Sockets is { Length: > 0 } ? CookedSocketEntry.ToSockets(model.Sockets) : ReadOnlyMemory<StaticModelSocket>.Empty
        };

        void ValidateTexture(int? index)
        {
            if (index is int value && (uint)value >= (uint)model.Textures.Length)
                throw new InvalidDataException("A cooked material references an unknown texture.");
        }
    }

    internal static ZipArchiveEntry GetEntry(ZipArchive archive, string name, int maximumBytes)
    {
        var entry = archive.GetEntry(name);
        if (entry is null || entry.Length > maximumBytes)
            throw new InvalidDataException($"Cooked model entry '{name}' is missing or too large.");
        return entry;
    }

    private const int ArrayFrameHeaderSize = 5;

    internal static void WriteArray<T>(ZipArchive archive, string name, ReadOnlySpan<T> values) where T : unmanaged
    {
        var rawBytes = MemoryMarshal.AsBytes(values);
        Span<byte> header = stackalloc byte[ArrayFrameHeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(header[1..], rawBytes.Length);

        using var stream = CreateEntry(archive, name, CompressionLevel.NoCompression);
        if (rawBytes.Length > 0)
        {
            var maxLength = checked((int)ZstandardEncoder.GetMaxCompressedLength(rawBytes.Length));
            var rented = ArrayPool<byte>.Shared.Rent(maxLength);
            try
            {
                if (ZstandardEncoder.TryCompress(rawBytes, rented, out var bytesWritten) && bytesWritten < rawBytes.Length)
                {
                    header[0] = 1; // Zstandard compressed
                    stream.Write(header);
                    stream.Write(rented.AsSpan(0, bytesWritten));
                    return;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        header[0] = 0; // Uncompressed fallback
        stream.Write(header);
        stream.Write(rawBytes);
    }

    internal static T[] ReadArray<T>(ZipArchive archive, string name, int maximumCount, int version) where T : unmanaged
    {
        var size = Unsafe.SizeOf<T>();
        var maximumBytes = checked(maximumCount * size);

        if (version == LegacyCookedVersion)
        {
            var legacyEntry = GetEntry(archive, name, maximumBytes);
            if (legacyEntry.Length % size != 0)
                throw new InvalidDataException($"Cooked model entry '{name}' has a partial element.");
            var legacyValues = new T[legacyEntry.Length / size];
            using var legacyStream = legacyEntry.Open();
            legacyStream.ReadExactly(MemoryMarshal.AsBytes(legacyValues.AsSpan()));
            return legacyValues;
        }

        var maxEncodedBytes = checked(ArrayFrameHeaderSize + (int)ZstandardEncoder.GetMaxCompressedLength(maximumBytes));
        var entry = GetEntry(archive, name, maxEncodedBytes);
        if (entry.Length < ArrayFrameHeaderSize)
            throw new InvalidDataException($"Cooked model entry '{name}' is truncated.");

        using var stream = entry.Open();
        Span<byte> header = stackalloc byte[ArrayFrameHeaderSize];
        stream.ReadExactly(header);
        var compressionFlag = header[0];
        var uncompressedBytes = BinaryPrimitives.ReadInt32LittleEndian(header[1..]);
        if (uncompressedBytes < 0 || uncompressedBytes > maximumBytes || uncompressedBytes % size != 0)
            throw new InvalidDataException($"Cooked model entry '{name}' has an invalid element byte length.");

        var values = new T[uncompressedBytes / size];
        var payloadBytes = checked((int)entry.Length - ArrayFrameHeaderSize);

        if (compressionFlag == 0)
        {
            if (payloadBytes != uncompressedBytes)
                throw new InvalidDataException($"Cooked model entry '{name}' uncompressed length mismatch.");
            stream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
            return values;
        }

        if (compressionFlag != 1)
            throw new InvalidDataException($"Cooked model entry '{name}' has unsupported compression flag {compressionFlag}.");

        var rented = ArrayPool<byte>.Shared.Rent(payloadBytes);
        try
        {
            var compressed = rented.AsSpan(0, payloadBytes);
            stream.ReadExactly(compressed);
            if (!ZstandardDecoder.TryDecompress(compressed, MemoryMarshal.AsBytes(values.AsSpan()), out var written) || written != uncompressedBytes)
                throw new InvalidDataException($"Cooked model entry '{name}' Zstandard payload is corrupt.");
            return values;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}

/// <summary>Oriented <c>COL_*</c> box in the model's own space.</summary>
public readonly record struct StaticModelCollider(Vector3 Center, Vector3 Size, Quaternion Orientation);

/// <summary>Authored <c>Socket_*</c> attachment or emitter transform in the model's own space.</summary>
public readonly record struct StaticModelSocket(string Name, Vector3 Position, Quaternion Orientation);

/// <summary>JSON-safe representation of <see cref="StaticModelSocket"/> (System.Numerics vectors are fields, not properties).</summary>
internal sealed record CookedSocketEntry(string Name, float Px, float Py, float Pz, float Qx, float Qy, float Qz, float Qw)
{
    public static CookedSocketEntry[] FromSockets(ReadOnlySpan<StaticModelSocket> sockets)
    {
        var result = new CookedSocketEntry[sockets.Length];
        for (var i = 0; i < sockets.Length; i++)
        {
            ref readonly var s = ref sockets[i];
            result[i] = new CookedSocketEntry(s.Name, s.Position.X, s.Position.Y, s.Position.Z,
                s.Orientation.X, s.Orientation.Y, s.Orientation.Z, s.Orientation.W);
        }
        return result;
    }

    public static StaticModelSocket[] ToSockets(CookedSocketEntry[] entries)
    {
        var result = new StaticModelSocket[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            result[i] = new StaticModelSocket(e.Name, new Vector3(e.Px, e.Py, e.Pz), new Quaternion(e.Qx, e.Qy, e.Qz, e.Qw));
        }
        return result;
    }
}

internal sealed record CookedModelMetadata(int Version, string Name, MeshPrimitive[] Primitives, MeshMaterial[] Materials,
    MeshTexture[] Textures, int ImageCount, MeshPrimitive[]? Lod1Primitives = null, MeshPrimitive[]? Lod2Primitives = null,
    CookedSocketEntry[]? Sockets = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? TextureHashes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float? Lod1ScreenSize = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float? Lod2ScreenSize = null);
