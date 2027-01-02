using Smoke.Graphics.Abstractions;
using System.Text.Json;

namespace Smoke.Assets.Gltf;

public static partial class GlbMeshImporter
{
    private sealed class TextureReader(JsonElement root, JsonElement[] views, ReadOnlyMemory<byte> buffer, string? directory = null)
    {
        private const int MaximumTextures = 256;
        private const int MaximumImageBytes = 32 * 1024 * 1024;

        private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
        private static readonly byte[] JpegSignature = [255, 216, 255];
        private readonly Dictionary<(int SourceIndex, TextureColorSpace ColorSpace), int> _imageIndices = [];
        private readonly Dictionary<(int SourceIndex, TextureColorSpace ColorSpace), int> _textureIndices = [];
        private JsonElement[]? _textures;
        private JsonElement[]? _samplers;
        private JsonElement[]? _images;
        private readonly Dictionary<int, byte[]> _viewBytes = [];
        private readonly Dictionary<string, byte[]> _fileBytes = [];
        private long _totalImageBytes;
        private long _totalFileBytes;

        public List<ImportedImage> Images { get; } = [];
        public List<MeshTexture> Textures { get; } = [];

        public ImportedImage ReadNamedImage(int sourceIndex) =>
            Images[ReadImage(sourceIndex, TextureColorSpace.Srgb)];

        public int ReadTexture(JsonElement textureInfo, TextureColorSpace colorSpace, string slotName)
        {
            if (OptionalInt32(textureInfo, "texCoord", 0) != 0)
                throw new NotSupportedException($"{slotName} textures must use TEXCOORD_0 in the preview.");
            var sourceIndex = RequiredInt32(textureInfo, "index");
            if (_textureIndices.TryGetValue((sourceIndex, colorSpace), out var textureIndex))
                return textureIndex;
            if (Textures.Count >= MaximumTextures)
                throw new NotSupportedException($"The preview supports up to {MaximumTextures} textures.");

            var texture = GetElement(ref _textures, "textures", sourceIndex);
            if (!texture.TryGetProperty("source", out _))
                throw new NotSupportedException($"Texture {sourceIndex} must have a core glTF image source.");
            var imageIndex = ReadImage(RequiredInt32(texture, "source"), colorSpace);
            var sampler = texture.TryGetProperty("sampler", out _)
                ? ReadSampler(GetElement(ref _samplers, "samplers", RequiredInt32(texture, "sampler")))
                : default;
            textureIndex = Textures.Count;
            Textures.Add(new MeshTexture(imageIndex, sampler));
            _textureIndices.Add((sourceIndex, colorSpace), textureIndex);
            return textureIndex;
        }

        private int ReadImage(int sourceIndex, TextureColorSpace colorSpace)
        {
            if (_imageIndices.TryGetValue((sourceIndex, colorSpace), out var imageIndex))
                return imageIndex;

            var image = GetElement(ref _images, "images", sourceIndex);
            if (image.TryGetProperty("uri", out var uri))
                return AddFile(image, uri, sourceIndex, colorSpace);
            var format = image.TryGetProperty("mimeType", out var mime) && mime.ValueKind == JsonValueKind.String
                ? mime.GetString() switch
                {
                    "image/png" => ImportedImageFormat.Png,
                    "image/jpeg" => ImportedImageFormat.Jpeg,
                    var type => throw new NotSupportedException($"Image {sourceIndex} uses unsupported media type '{type}'. Use PNG or JPEG.")
                }
                : throw new InvalidDataException($"Image {sourceIndex} must declare its MIME type.");
            var viewIndex = RequiredInt32(image, "bufferView");
            if ((uint)viewIndex >= (uint)views.Length)
                throw new InvalidDataException($"Image {sourceIndex} references invalid buffer view {viewIndex}.");
            var view = views[viewIndex];
            if (RequiredInt32(view, "buffer") != 0 || view.TryGetProperty("byteStride", out _))
                throw new InvalidDataException($"Image {sourceIndex} must use a contiguous view in the embedded GLB buffer.");
            var offset = OptionalInt32(view, "byteOffset", 0);
            var length = RequiredInt32(view, "byteLength");
            if (offset < 0 || length <= 0 || (long)offset + length > buffer.Length)
                throw new InvalidDataException($"Image {sourceIndex} lies outside the embedded GLB buffer.");
            if (length > MaximumImageBytes)
                throw new NotSupportedException(
                    $"Image '{ReadName(image, $"Image {sourceIndex}")}' has {length:N0} bytes. Embedded images can have up to {MaximumImageBytes / (1024 * 1024)} MiB each.");
            var source = buffer.Span.Slice(offset, length);
            if (!source.StartsWith(format == ImportedImageFormat.Png ? PngSignature : JpegSignature))
                throw new InvalidDataException($"Image {sourceIndex} does not match its declared MIME type.");
            if (!_viewBytes.TryGetValue(viewIndex, out var bytes))
            {
                // The file size limits the total, unless views overlap to multiply what a small file makes the importer copy.
                _totalImageBytes += length;
                if (_totalImageBytes > buffer.Length)
                    throw new InvalidDataException("The embedded images overlap. Together they are larger than the GLB buffer.");
                bytes = source.ToArray();
                _viewBytes.Add(viewIndex, bytes);
            }

            imageIndex = Images.Count;
            Images.Add(new ImportedImage(ReadName(image, $"Image {sourceIndex}"), format, bytes)
            {
                ColorSpace = colorSpace
            });
            _imageIndices.Add((sourceIndex, colorSpace), imageIndex);
            return imageIndex;
        }

        private int AddFile(JsonElement image, JsonElement uri, int sourceIndex, TextureColorSpace colorSpace)
        {
            if (directory is null)
                throw new NotSupportedException($"Image {sourceIndex} must be embedded in a GLB buffer view. Image files are only read for a GLB loaded by path.");
            var path = ResolveImageFile(directory, uri, sourceIndex);
            if (!_fileBytes.TryGetValue(path, out var bytes))
            {
                var file = new FileInfo(path);
                if (!file.Exists)
                    throw new FileNotFoundException($"Image {sourceIndex} names '{path}', which does not exist.", path);
                if (file.Length > MaximumImageBytes || (_totalFileBytes += file.Length) > MaximumFileBytes)
                    throw new NotSupportedException(
                        $"Image '{path}' has {file.Length:N0} bytes. Images can have up to {MaximumImageBytes / (1024 * 1024)} MiB each and {MaximumFileBytes / (1024 * 1024)} MiB together.");
                _fileBytes.Add(path, bytes = File.ReadAllBytes(path));
            }
            var format = bytes.AsSpan().StartsWith(PngSignature) ? ImportedImageFormat.Png
                : bytes.AsSpan().StartsWith(JpegSignature) ? ImportedImageFormat.Jpeg
                : throw new NotSupportedException($"Image '{path}' is neither PNG nor JPEG.");
            var index = Images.Count;
            Images.Add(new ImportedImage(ReadName(image, Path.GetFileNameWithoutExtension(path)), format, bytes) { ColorSpace = colorSpace });
            _imageIndices.Add((sourceIndex, colorSpace), index);
            return index;
        }

        private JsonElement GetElement(ref JsonElement[]? cache, string arrayName, int index)
        {
            cache ??= ToElementArray(RequiredArray(root, arrayName));
            if ((uint)index >= (uint)cache.Length)
                throw new InvalidDataException($"glTF '{arrayName}' index {index} is out of range.");
            return cache[index];
        }

        private static MeshSampler ReadSampler(JsonElement sampler) => new(
            ReadWrapMode(sampler, "wrapS"), ReadWrapMode(sampler, "wrapT"),
            OptionalInt32(sampler, "minFilter", 9729) switch
            {
                9728 or 9984 or 9986 => TextureFilter.Nearest,
                9729 or 9985 or 9987 => TextureFilter.Linear,
                var filter => throw new InvalidDataException($"Invalid glTF minification filter {filter}.")
            },
            OptionalInt32(sampler, "magFilter", 9729) switch
            {
                9728 => TextureFilter.Nearest,
                9729 => TextureFilter.Linear,
                var filter => throw new InvalidDataException($"Invalid glTF magnification filter {filter}.")
            });

        private static TextureAddressMode ReadWrapMode(JsonElement sampler, string property) =>
            OptionalInt32(sampler, property, 10497) switch
            {
                10497 => TextureAddressMode.Repeat,
                33071 => TextureAddressMode.ClampToEdge,
                33648 => TextureAddressMode.MirroredRepeat,
                var mode => throw new InvalidDataException($"Invalid glTF texture wrap mode {mode}.")
            };
    }
}
